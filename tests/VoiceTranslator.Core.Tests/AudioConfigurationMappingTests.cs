using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Tests;

/// <summary>audio.* 配置到运行期参数的映射（docs/音频链路设计.md §8）。</summary>
public sealed class AudioConfigurationMappingTests
{
    [Fact]
    public void Vad_Configuration_Maps_To_Vad_Options()
    {
        var options = new AudioVadConfiguration
        {
            SpeechThresholdDbfs = -40,
            EndSilenceMs = 700,
            FirstSegmentEndSilenceMs = 200,
            MaxSegmentMs = 12_000,
            MinSpeechMs = 250,
            PreRollMs = 120,
            SilenceGateDbfs = -55,
            SilenceGateHoldMs = 2500,
        }.ToVadOptions();

        Assert.Equal(-40, options.SpeechThresholdDbfs);
        Assert.Equal(TimeSpan.FromMilliseconds(700), options.EndSilence);
        Assert.Equal(TimeSpan.FromMilliseconds(200), options.FirstSegmentEndSilence);
        Assert.Equal(TimeSpan.FromMilliseconds(12_000), options.MaxSegment);
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.MinSpeech);
        Assert.Equal(TimeSpan.FromMilliseconds(120), options.PreRoll);
        Assert.Equal(-55, options.SilenceGateDbfs);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), options.SilenceGateHold);

        // §8 参数表未列出的两项保持代码默认值（段尾静音、静音恢复）。
        Assert.Equal(VadOptions.Default.TailSilence, options.TailSilence);
        Assert.Equal(VadOptions.Default.SilenceGateResume, options.SilenceGateResume);
    }

    [Fact]
    public void Capture_Configuration_Maps_To_Ring_Buffer_Capacity()
    {
        var capacity = new AudioCaptureConfiguration { BufferSeconds = 30 }.ToRingBufferCapacityBytes();

        Assert.Equal(PcmFormat.Speech16kMono.BytesPerSecond * 30, capacity);
    }

    [Fact]
    public void Output_Configuration_Creates_Playback_Queue_With_Configured_Limits()
    {
        var queue = new AudioOutputConfiguration { BacklogMaxAudioMs = 1000, BacklogMaxSegments = 1 }
            .CreatePlaybackQueue();

        var frame = new byte[PlaybackQueue.DefaultFrameBytes];
        Assert.Empty(queue.Append("s-1", frame));
        Assert.Equal(new[] { "s-1" }, queue.Append("s-2", frame).ToArray());
        Assert.Equal(1, queue.PendingSegments);
    }

    [Fact]
    public void Echo_Configuration_Creates_Chain_Only_When_Enabled()
    {
        Assert.Null(new AudioEchoConfiguration { Enabled = false }.CreateEchoSuppressor());

        var chain = new AudioEchoConfiguration { Enabled = true }.CreateEchoSuppressor();
        Assert.NotNull(chain);

        // 链内策略顺序：播放时间窗优先，未命中再问文本相似度（D-17）。
        chain!.RegisterPlayback(new PlaybackRecord("原文", "译文", TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        Assert.Equal(EchoSuppressionStrategy.PlaybackWindow, chain.Evaluate("完全不同的内容", TimeSpan.FromMilliseconds(500)).Strategy);
    }

    [Fact]
    public void Echo_Configuration_Threshold_Reaches_Chain()
    {
        var chain = new AudioEchoConfiguration { TextSimilarityThreshold = 1.0 }.CreateEchoSuppressor();

        chain!.RegisterPlayback(new PlaybackRecord("今天天气很好", "the weather is nice", TimeSpan.Zero, TimeSpan.FromSeconds(1)));

        // 阈值 1.0 要求完全一致：接近但不相同的文本不再命中。
        Assert.False(chain.Evaluate("今天天气真好", TimeSpan.FromSeconds(2)).IsEcho);
        Assert.True(chain.Evaluate("今天天气很好今天", TimeSpan.FromSeconds(2)).IsEcho);
    }
}
