using System.Diagnostics;
using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Core.Pipeline;

/// <summary>单段各阶段的超时（docs/模型与供应商.md §6）。</summary>
public sealed record SegmentTimeouts(TimeSpan RecognitionFinalize, TimeSpan Translation, TimeSpan SynthesisFirstFrame)
{
    public static SegmentTimeouts Default { get; } = new(
        TimeSpan.FromMilliseconds(1500),
        TimeSpan.FromMilliseconds(1200),
        TimeSpan.FromMilliseconds(1500));
}

/// <summary>
/// 单段闭环：ASR → 翻译 → TTS（D-03），按 docs/翻译流水线设计.md §1 推进段状态并记录打点。
/// 采集、切句与播放都在调用方：Core 只接收已统一的 16kHz / 单声道 / 16bit PCM（D-09）。
/// 单段失败只把该段标为 Dropped 并返回，不抛异常给调用方（FR-205、NFR-12）；调用方取消除外。
/// 跨段并行与播放队列见 <see cref="SegmentScheduler"/>。
/// </summary>
public sealed class SegmentPipeline
{
    private readonly RecognitionStage _recognition;
    private readonly TranslationStage _translation;
    private readonly SynthesisStage _synthesis;
    private readonly Func<TimeSpan> _clock;

    /// <param name="clock">会话单调时钟；默认从构造时开始计时（禁止使用本地时间，见 FR-702）。</param>
    public SegmentPipeline(
        ISpeechRecognizer recognizer,
        ITranslator translator,
        ISpeechSynthesizer synthesizer,
        SegmentTimeouts? timeouts = null,
        Func<TimeSpan>? clock = null)
    {
        var resolvedTimeouts = timeouts ?? SegmentTimeouts.Default;

        if (clock is null)
        {
            var stopwatch = Stopwatch.StartNew();
            _clock = () => stopwatch.Elapsed;
        }
        else
        {
            _clock = clock;
        }

        _recognition = new RecognitionStage(recognizer, resolvedTimeouts, _clock);
        _translation = new TranslationStage(translator, resolvedTimeouts, _clock);
        _synthesis = new SynthesisStage(synthesizer, resolvedTimeouts, _clock);
    }

    /// <summary>当前会话时间（单调时钟）。</summary>
    public TimeSpan Now => _clock();

    /// <summary>
    /// 处理一段：送达识别 → 整段翻译 → 流式合成，音频帧逐帧交给 <paramref name="onAudioFrame"/>（首帧即可播）。
    /// <paramref name="segment"/> 的 <see cref="Segment.PcmEnd"/> 由调用方在切句时确定，是 SL 的起算点。
    /// </summary>
    public async Task<Segment> ProcessAsync(
        Segment segment,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onAudioFrame,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(onAudioFrame);

        var sourceText = await _recognition.RunAsync(segment, audio, cancellationToken);
        if (segment.State == SegmentState.Dropped)
        {
            return segment;
        }

        segment.Advance(SegmentState.Recognized, _clock());
        if (!Segment.HasTranslatableText(sourceText))
        {
            segment.Drop(SegmentDropReason.EmptyText, _clock(), "识别文本为空或仅标点（FR-206）。");
            return segment;
        }

        segment.SetSourceText(sourceText);

        var translatedText = await _translation.RunAsync(segment, sourceText, cancellationToken);
        if (segment.State == SegmentState.Dropped)
        {
            return segment;
        }

        segment.Advance(SegmentState.Translated, _clock());
        segment.SetTranslatedText(translatedText);

        var playing = false;
        await _synthesis.RunAsync(
            segment,
            translatedText,
            async (frame, token) =>
            {
                // SL 终点是「首帧送入输出设备」：先交给播放回调（入队/重采样），再打点。
                await onAudioFrame(frame, token);
                if (!playing)
                {
                    playing = true;
                    segment.Advance(SegmentState.Playing, _clock());
                }
            },
            cancellationToken);

        if (segment.State == SegmentState.Dropped)
        {
            return segment;
        }

        segment.Advance(SegmentState.Completed, _clock());
        return segment;
    }
}
