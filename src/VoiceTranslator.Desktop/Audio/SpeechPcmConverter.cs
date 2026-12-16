using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>
/// 把设备混音格式的采集数据转成 Core 统一格式（16kHz / 单声道 / 16bit，D-09）：
/// 统一按 IEEE float 解读 → 各声道平均下混 → WDL 抗混叠重采样 → 16bit PCM。
/// 只在 Desktop 音频后端出现；转换只做 CPU 计算，使用预分配缓冲，不做 I/O 与日志（NFR-07）。
/// </summary>
internal sealed class SpeechPcmConverter
{
    private readonly BufferedWaveProvider _device;
    private readonly AverageDownmixSampleProvider _downmix;
    private readonly WdlResamplingSampleProvider _resample;
    private readonly SampleToWaveProvider16 _pcm16;

    /// <summary>每次从转换链抽取的最大字节数（100ms），避免一次回调内长时间占用。</summary>
    private readonly byte[] _output = new byte[PcmFormat.Speech16kMono.BytesPerSecond / 10];

    public SpeechPcmConverter(WaveFormat deviceFormat)
    {
        DeviceFormat = deviceFormat;
        _device = new BufferedWaveProvider(ToCanonicalFormat(deviceFormat), TimeSpan.FromSeconds(1))
        {
            DiscardOnBufferOverflow = true,
            // 没有输入时必须返回 0，否则转换链会无限填充静音。
            ReadFully = false,
        };
        _downmix = new AverageDownmixSampleProvider(_device.ToSampleProvider());
        _resample = new WdlResamplingSampleProvider(_downmix, PcmFormat.Speech16kMono.SampleRate);
        _pcm16 = new SampleToWaveProvider16(_resample);
    }

    /// <summary>设备原始采集格式，仅用于诊断输出。</summary>
    public WaveFormat DeviceFormat { get; }

    /// <summary>送入一段设备格式数据，并把转换出的统一格式 PCM 写进环形缓冲。</summary>
    public void Push(ReadOnlySpan<byte> deviceBytes, PcmRingBuffer target)
    {
        _device.AddSamples(deviceBytes);

        while (true)
        {
            var read = _pcm16.Read(_output);
            if (read <= 0)
            {
                break;
            }

            target.Write(_output.AsSpan(0, read));
        }
    }

    /// <summary>
    /// 把设备格式归一为「PCM16」或「IEEE float」两种 NAudio 能直接解出的规范格式：
    /// WAVE_FORMAT_EXTENSIBLE 的 32bit float 与 16bit PCM 数据布局与普通格式一致，只换描述不换字节。
    /// </summary>
    private static WaveFormat ToCanonicalFormat(WaveFormat format)
    {
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
                      || (format.Encoding == WaveFormatEncoding.Extensible && format.BitsPerSample == 32);

        if (isFloat)
        {
            return WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels);
        }

        if (format.BitsPerSample == 16)
        {
            return new WaveFormat(format.SampleRate, 16, format.Channels);
        }

        throw new NotSupportedException($"不支持的采集格式：{format}（只支持 16bit PCM 与 32bit float）。");
    }
}

/// <summary>
/// 任意声道数下混为单声道：逐帧对所有声道取平均。
/// NAudio 自带的 StereoToMonoSampleProvider 只处理双声道，这里统一覆盖 1～8 声道。
/// </summary>
internal sealed class AverageDownmixSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly float[] _scratch;

    public AverageDownmixSampleProvider(ISampleProvider source)
    {
        _source = source;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
        // 预分配 1 秒的中间缓冲，避免在采集回调里分配（NFR-07）。
        _scratch = new float[source.WaveFormat.SampleRate * source.WaveFormat.Channels];
    }

    public WaveFormat WaveFormat { get; }

    public int Read(Span<float> buffer)
    {
        var channels = _source.WaveFormat.Channels;
        if (channels == 1)
        {
            return _source.Read(buffer);
        }

        var needed = Math.Min(buffer.Length * channels, _scratch.Length);
        buffer = buffer[..(needed / channels)];
        var read = _source.Read(_scratch.AsSpan(0, buffer.Length * channels));
        var frames = read / channels;

        for (var frame = 0; frame < frames; frame++)
        {
            var sum = 0f;
            for (var channel = 0; channel < channels; channel++)
            {
                sum += _scratch[frame * channels + channel];
            }

            buffer[frame] = sum / channels;
        }

        return frames;
    }
}
