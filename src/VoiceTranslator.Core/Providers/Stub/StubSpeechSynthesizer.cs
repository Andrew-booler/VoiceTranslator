using System.Runtime.CompilerServices;

namespace VoiceTranslator.Core.Providers.Stub;

/// <summary>合成替身（NFR-09）：按帧数返回静音 PCM，可注入帧间延迟，用于无设备、无网络的管线单测。</summary>
public sealed class StubSpeechSynthesizer : ISpeechSynthesizer
{
    private readonly int _frameCount;
    private readonly int _frameBytes;

    public StubSpeechSynthesizer(int frameCount = 3, int frameBytes = 3200)
    {
        _frameCount = frameCount;
        _frameBytes = frameBytes;
    }

    public TimeSpan FrameDelay { get; init; } = TimeSpan.Zero;

    public string? LastText { get; private set; }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
        string text,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        LastText = text;

        for (var index = 0; index < _frameCount; index++)
        {
            if (FrameDelay > TimeSpan.Zero)
            {
                await Task.Delay(FrameDelay, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            yield return new byte[_frameBytes];
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
