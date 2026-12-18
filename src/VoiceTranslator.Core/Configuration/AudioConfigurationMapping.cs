using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Configuration;

/// <summary>
/// 把 audio.* 配置映射成运行期参数（docs/音频链路设计.md §8）：取值校验在加载器完成，
/// 这里只做单位与类型转换，任何映射方法都不再回退（拿到的已是合法快照）。
/// 未列入 §8 参数表的量（段尾静音 <see cref="VadOptions.TailSilence"/>、静音恢复时长
/// <see cref="VadOptions.SilenceGateResume"/>）仍取代码默认值。
/// </summary>
public static class AudioConfigurationMapping
{
    /// <summary>VAD 切句参数。</summary>
    public static VadOptions ToVadOptions(this AudioVadConfiguration vad)
    {
        ArgumentNullException.ThrowIfNull(vad);

        return new VadOptions
        {
            SpeechThresholdDbfs = vad.SpeechThresholdDbfs,
            EndSilence = TimeSpan.FromMilliseconds(vad.EndSilenceMs),
            FirstSegmentEndSilence = TimeSpan.FromMilliseconds(vad.FirstSegmentEndSilenceMs),
            MaxSegment = TimeSpan.FromMilliseconds(vad.MaxSegmentMs),
            MinSpeech = TimeSpan.FromMilliseconds(vad.MinSpeechMs),
            PreRoll = TimeSpan.FromMilliseconds(vad.PreRollMs),
            SilenceGateDbfs = vad.SilenceGateDbfs,
            SilenceGateHold = TimeSpan.FromMilliseconds(vad.SilenceGateHoldMs),
        };
    }

    /// <summary>采集环形缓冲容量（字节）：16kHz / 单声道 / 16bit × 缓冲秒数。</summary>
    public static int ToRingBufferCapacityBytes(this AudioCaptureConfiguration capture)
    {
        ArgumentNullException.ThrowIfNull(capture);
        return PcmFormat.Speech16kMono.BytesPerSecond * capture.BufferSeconds;
    }

    /// <summary>播放队列（FR-404 的待播上限来自配置）。</summary>
    public static PlaybackQueue CreatePlaybackQueue(this AudioOutputConfiguration output)
    {
        ArgumentNullException.ThrowIfNull(output);
        return new PlaybackQueue(output.BacklogMaxAudioMs, output.BacklogMaxSegments);
    }

    /// <summary>
    /// 该音源的采集音频里是否可能包含本应用自己播出的译文（即是否存在自播回声）。
    /// 系统混音与麦克风会；指定应用音源是进程级环回，只采目标进程树的输出，本应用播报不可能进入
    /// （2026-12-18 实测：指定应用 + 播报开，环回采集到本应用音频的峰值为 0）。
    /// </summary>
    public static bool CanCaptureOwnPlayback(string? inputSource)
        => !string.Equals(inputSource?.Trim(), "app", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 回声抑制链（FR-107）：关闭时返回 null，调度器即不做判定。
    /// 策略顺序固定为「播放时间窗」优先、「文本相似度」兜底（D-17）。
    /// **指定应用音源返回 null**：进程环回采不到本应用输出，两条策略只会把「与译文播报同时被采集到的
    /// 真实原声」误判为回声丢弃（真实取证见 docs/问题复盘与预防.md P-03），因此该音源下不启用。
    /// </summary>
    /// <param name="inputSource">采集音源（<c>audio.input.source</c>：system / microphone / app）。</param>
    public static IEchoSuppressor? CreateEchoSuppressor(this AudioEchoConfiguration echo, string? inputSource)
    {
        ArgumentNullException.ThrowIfNull(echo);
        if (!echo.Enabled || !CanCaptureOwnPlayback(inputSource))
        {
            return null;
        }

        return new EchoSuppressorChain(new IEchoSuppressor[]
        {
            new PlaybackWindowEchoSuppressor(
                leadGuard: TimeSpan.FromMilliseconds(echo.WindowLeadGuardMs),
                tailGuard: TimeSpan.FromMilliseconds(echo.WindowTailGuardMs)),
            new TextSimilarityEchoSuppressor(
                threshold: echo.TextSimilarityThreshold,
                lookback: TimeSpan.FromMilliseconds(echo.TextLookbackMs)),
        });
    }
}
