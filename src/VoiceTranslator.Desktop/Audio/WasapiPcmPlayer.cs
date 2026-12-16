using NAudio.CoreAudioApi;
using NAudio.Wave;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Desktop.Audio;

/// <summary>
/// 把 Core 统一格式的 PCM 播到 WASAPI 默认输出设备（设备选择留给 M3 的 FR-403）。
/// 首帧写入设备即视为「送入输出设备」，作为 SL 的终点（需求 §2）。
/// 既可由 <see cref="PlaybackPump"/> 按帧调用 <see cref="Write"/>（M2-5 起的正式播放路径），
/// 也可由诊断入口整段 <see cref="Enqueue"/>（合成音、计时探针）。
/// </summary>
internal sealed class WasapiPcmPlayer : IDisposable, IPlaybackSink
{
    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDevice _device;
    private readonly WasapiPlayer _player;
    private readonly BufferedWaveProvider _buffer;
    private bool _started;

    public WasapiPcmPlayer()
    {
        _enumerator = new MMDeviceEnumerator();
        _device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

        using var client = _device.CreateAudioClient();
        MixFormat = client.MixFormat;

        _buffer = new BufferedWaveProvider(MixFormat) { DiscardOnBufferOverflow = true };
        _player = new WasapiPlayerBuilder().WithDevice(_device).WithSharedMode().WithLatency(100).Build();
        _player.Init(_buffer);
        DeviceName = _device.FriendlyName;
    }

    public string DeviceName { get; }

    public WaveFormat MixFormat { get; }

    public void Enqueue(ReadOnlyMemory<byte> pcm) => Write(pcm.Span);

    /// <inheritdoc />
    public void Write(ReadOnlySpan<byte> pcm)
    {
        var converted = PcmConverter.ToDeviceFormat(pcm, MixFormat);
        _buffer.AddSamples(converted, 0, converted.Length);

        if (!_started)
        {
            _player.Play();
            _started = true;
        }
    }

    public bool IsDrained => _buffer.BufferedBytes == 0;

    public void Dispose()
    {
        if (_started)
        {
            _player.Stop();
        }

        _player.Dispose();
        _device.Dispose();
        _enumerator.Dispose();
    }
}
