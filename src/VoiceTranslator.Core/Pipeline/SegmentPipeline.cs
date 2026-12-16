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
/// </summary>
public sealed class SegmentPipeline
{
    private readonly ISpeechRecognizer _recognizer;
    private readonly ITranslator _translator;
    private readonly ISpeechSynthesizer _synthesizer;
    private readonly Func<TimeSpan> _clock;
    private readonly SegmentTimeouts _timeouts;

    /// <param name="clock">会话单调时钟；默认从构造时开始计时（禁止使用本地时间，见 FR-702）。</param>
    public SegmentPipeline(
        ISpeechRecognizer recognizer,
        ITranslator translator,
        ISpeechSynthesizer synthesizer,
        SegmentTimeouts? timeouts = null,
        Func<TimeSpan>? clock = null)
    {
        _recognizer = recognizer;
        _translator = translator;
        _synthesizer = synthesizer;
        _timeouts = timeouts ?? SegmentTimeouts.Default;

        if (clock is null)
        {
            var stopwatch = Stopwatch.StartNew();
            _clock = () => stopwatch.Elapsed;
        }
        else
        {
            _clock = clock;
        }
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

        var sourceText = await RecognizeAsync(segment, audio, cancellationToken);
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

        var translatedText = await TranslateAsync(segment, sourceText, cancellationToken);
        if (segment.State == SegmentState.Dropped)
        {
            return segment;
        }

        segment.Advance(SegmentState.Translated, _clock());
        segment.SetTranslatedText(translatedText);

        await SynthesizeAsync(segment, translatedText, onAudioFrame, cancellationToken);
        if (segment.State == SegmentState.Dropped)
        {
            return segment;
        }

        segment.Advance(SegmentState.Completed, _clock());
        return segment;
    }

    private async Task<string> RecognizeAsync(
        Segment segment,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken)
    {
        segment.Advance(SegmentState.Recognizing, _clock());

        try
        {
            await using var session = await _recognizer.StartSessionAsync(cancellationToken);
            await foreach (var frame in audio.WithCancellation(cancellationToken))
            {
                await session.SendAsync(frame, cancellationToken);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeouts.RecognitionFinalize);
            return await session.FinishAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            segment.Drop(SegmentDropReason.RecognitionFailed, _clock(), $"识别终结超时（{_timeouts.RecognitionFinalize.TotalMilliseconds:F0}ms，FR-205）。");
            return string.Empty;
        }
        catch (OperationCanceledException)
        {
            segment.Drop(SegmentDropReason.SessionStopped, _clock(), "会话已取消。");
            throw;
        }
        catch (ProviderException ex)
        {
            segment.Drop(SegmentDropReason.RecognitionFailed, _clock(), ex.Message);
            return string.Empty;
        }
    }

    private async Task<string> TranslateAsync(Segment segment, string sourceText, CancellationToken cancellationToken)
    {
        segment.Advance(SegmentState.Translating, _clock());

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeouts.Translation);
            return await _translator.TranslateAsync(
                sourceText,
                segment.SourceLanguage,
                segment.TargetLanguage,
                timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            segment.Drop(SegmentDropReason.TranslationFailed, _clock(), $"翻译超时（{_timeouts.Translation.TotalMilliseconds:F0}ms，FR-304）。");
            return string.Empty;
        }
        catch (OperationCanceledException)
        {
            segment.Drop(SegmentDropReason.SessionStopped, _clock(), "会话已取消。");
            throw;
        }
        catch (ProviderException ex)
        {
            segment.Drop(SegmentDropReason.TranslationFailed, _clock(), ex.Message);
            return string.Empty;
        }
    }

    private async Task SynthesizeAsync(
        Segment segment,
        string translatedText,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onAudioFrame,
        CancellationToken cancellationToken)
    {
        segment.Advance(SegmentState.Synthesizing, _clock());

        try
        {
            // 首包超时只约束「第一帧」；拿到首帧后不再计时，避免长句被整段超时切断。
            using var firstFrameTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            firstFrameTimeout.CancelAfter(_timeouts.SynthesisFirstFrame);

            var playing = false;
            await foreach (var frame in _synthesizer.SynthesizeAsync(translatedText, firstFrameTimeout.Token))
            {
                if (!playing)
                {
                    firstFrameTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    segment.MarkSynthesisFirstFrame(_clock());
                    // SL 终点是「首帧送入输出设备」：先交给播放回调（入队/重采样），再打点。
                    await onAudioFrame(frame, cancellationToken);
                    segment.Advance(SegmentState.Playing, _clock());
                    playing = true;
                    continue;
                }

                await onAudioFrame(frame, cancellationToken);
            }

            if (!playing)
            {
                segment.Drop(SegmentDropReason.SynthesisFailed, _clock(), "合成未返回任何音频帧（FR-401）。");
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            segment.Drop(SegmentDropReason.SynthesisFailed, _clock(), $"合成首包超时（{_timeouts.SynthesisFirstFrame.TotalMilliseconds:F0}ms，FR-507）。");
        }
        catch (OperationCanceledException)
        {
            segment.Drop(SegmentDropReason.SessionStopped, _clock(), "会话已取消。");
            throw;
        }
        catch (ProviderException ex)
        {
            segment.Drop(SegmentDropReason.SynthesisFailed, _clock(), ex.Message);
        }
    }
}
