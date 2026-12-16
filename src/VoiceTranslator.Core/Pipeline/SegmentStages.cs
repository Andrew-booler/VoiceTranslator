using VoiceTranslator.Core.Providers;

namespace VoiceTranslator.Core.Pipeline;

/// <summary>
/// 识别阶段：送入整段音频并等待服务端终结（docs/翻译流水线设计.md §1.2 的 Recognizing → Recognized）。
/// 失败只把段标为 <see cref="SegmentState.Dropped"/> 并返回空串，不抛给调用方（FR-205、NFR-12）；调用方取消除外。
/// 识别客户端同一时刻只允许一个任务（D-16），并发控制在调用方（<see cref="SegmentScheduler"/>）。
/// </summary>
public sealed class RecognitionStage
{
    private readonly ISpeechRecognizer _recognizer;
    private readonly SegmentTimeouts _timeouts;
    private readonly Func<TimeSpan> _clock;

    public RecognitionStage(ISpeechRecognizer recognizer, SegmentTimeouts timeouts, Func<TimeSpan> clock)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(timeouts);
        ArgumentNullException.ThrowIfNull(clock);

        _recognizer = recognizer;
        _timeouts = timeouts;
        _clock = clock;
    }

    public async Task<string> RunAsync(
        Segment segment,
        IAsyncEnumerable<ReadOnlyMemory<byte>> audio,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        ArgumentNullException.ThrowIfNull(audio);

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
            DropIfRunning(segment, SegmentDropReason.SessionStopped, "会话已取消。");
            throw;
        }
        catch (ProviderException ex)
        {
            segment.Drop(SegmentDropReason.RecognitionFailed, _clock(), ex.Message);
            return string.Empty;
        }
    }

    /// <summary>取消时若段已被其他路径（如积压丢弃）置为终态，不得覆盖其原因。</summary>
    private void DropIfRunning(Segment segment, SegmentDropReason reason, string detail)
    {
        if (!Segment.IsTerminal(segment.State))
        {
            segment.Drop(reason, _clock(), detail);
        }
    }
}

/// <summary>
/// 翻译阶段：整段翻译，译文即首包（D-11）。并发上限 2 由调用方控制（docs/翻译流水线设计.md §2.2）。
/// 失败只把段标为 Dropped（FR-304）。
/// </summary>
public sealed class TranslationStage
{
    private readonly ITranslator _translator;
    private readonly SegmentTimeouts _timeouts;
    private readonly Func<TimeSpan> _clock;

    public TranslationStage(ITranslator translator, SegmentTimeouts timeouts, Func<TimeSpan> clock)
    {
        ArgumentNullException.ThrowIfNull(translator);
        ArgumentNullException.ThrowIfNull(timeouts);
        ArgumentNullException.ThrowIfNull(clock);

        _translator = translator;
        _timeouts = timeouts;
        _clock = clock;
    }

    public async Task<string> RunAsync(Segment segment, string sourceText, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceText);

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
            DropIfRunning(segment, SegmentDropReason.SessionStopped, "会话已取消。");
            throw;
        }
        catch (ProviderException ex)
        {
            segment.Drop(SegmentDropReason.TranslationFailed, _clock(), ex.Message);
            return string.Empty;
        }
    }

    private void DropIfRunning(Segment segment, SegmentDropReason reason, string detail)
    {
        if (!Segment.IsTerminal(segment.State))
        {
            segment.Drop(reason, _clock(), detail);
        }
    }
}

/// <summary>
/// 合成阶段：流式返回译文音频，首帧到达即记录打点并停止首包计时（FR-401、FR-507）。
/// Play（首帧送入输出设备）由调用方在 <paramref name="onAudioFrame"/> 完成后推进，保证打点与真实出队口径一致。
/// </summary>
public sealed class SynthesisStage
{
    private readonly ISpeechSynthesizer _synthesizer;
    private readonly SegmentTimeouts _timeouts;
    private readonly Func<TimeSpan> _clock;

    public SynthesisStage(ISpeechSynthesizer synthesizer, SegmentTimeouts timeouts, Func<TimeSpan> clock)
    {
        ArgumentNullException.ThrowIfNull(synthesizer);
        ArgumentNullException.ThrowIfNull(timeouts);
        ArgumentNullException.ThrowIfNull(clock);

        _synthesizer = synthesizer;
        _timeouts = timeouts;
        _clock = clock;
    }

    public async Task RunAsync(
        Segment segment,
        string translatedText,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onAudioFrame,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        ArgumentException.ThrowIfNullOrWhiteSpace(translatedText);
        ArgumentNullException.ThrowIfNull(onAudioFrame);

        segment.Advance(SegmentState.Synthesizing, _clock());

        try
        {
            // 首包超时只约束「第一帧」；拿到首帧后不再计时，避免长句被整段超时切断。
            using var firstFrameTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            firstFrameTimeout.CancelAfter(_timeouts.SynthesisFirstFrame);

            var received = false;
            await foreach (var frame in _synthesizer.SynthesizeAsync(translatedText, firstFrameTimeout.Token))
            {
                if (!received)
                {
                    firstFrameTimeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    segment.MarkSynthesisFirstFrame(_clock());
                    received = true;
                }

                await onAudioFrame(frame, cancellationToken);
            }

            if (!received)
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
            DropIfRunning(segment, SegmentDropReason.SessionStopped, "会话已取消。");
            throw;
        }
        catch (ProviderException ex)
        {
            DropIfRunning(segment, SegmentDropReason.SynthesisFailed, ex.Message);
        }
    }

    private void DropIfRunning(Segment segment, SegmentDropReason reason, string detail)
    {
        if (!Segment.IsTerminal(segment.State))
        {
            segment.Drop(reason, _clock(), detail);
        }
    }
}
