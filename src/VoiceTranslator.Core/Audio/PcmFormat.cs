namespace VoiceTranslator.Core.Audio;

/// <summary>
/// 统一的 PCM 音频格式描述。Core 只处理已统一的格式；设备原生格式的下混与重采样由 Desktop 音频后端完成（D-09）。
/// </summary>
public sealed record PcmFormat(int SampleRate, int Channels, int BitsPerSample)
{
    /// <summary>管线内部统一格式：16kHz / 单声道 / 16bit。</summary>
    public static PcmFormat Speech16kMono { get; } = new(16000, 1, 16);

    public int BytesPerSecond => SampleRate * Channels * (BitsPerSample / 8);

    public void Validate()
    {
        if (SampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(SampleRate), SampleRate, "采样率必须大于 0。");
        }

        if (Channels is < 1 or > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(Channels), Channels, "声道数必须在 1～8 之间。");
        }

        if (BitsPerSample is not (8 or 16 or 24 or 32))
        {
            throw new ArgumentOutOfRangeException(nameof(BitsPerSample), BitsPerSample, "位深只支持 8/16/24/32。");
        }
    }
}
