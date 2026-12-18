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
        Assert.Null(new AudioEchoConfiguration { Enabled = false }.CreateEchoSuppressor("system"));

        var chain = new AudioEchoConfiguration { Enabled = true }.CreateEchoSuppressor("system");
        Assert.NotNull(chain);

        // 链内策略顺序：播放时间窗优先，未命中再问文本相似度（D-17）。
        chain!.RegisterPlayback(new PlaybackRecord("原文", "译文", TimeSpan.Zero, TimeSpan.FromSeconds(1)));
        Assert.Equal(EchoSuppressionStrategy.PlaybackWindow, chain.Evaluate("完全不同的内容", TimeSpan.FromMilliseconds(500)).Strategy);
    }

    [Fact]
    public void Echo_Configuration_Threshold_Reaches_Chain()
    {
        var chain = new AudioEchoConfiguration { TextSimilarityThreshold = 1.0 }.CreateEchoSuppressor("system");

        chain!.RegisterPlayback(new PlaybackRecord("今天天气很好", "the weather is nice", TimeSpan.Zero, TimeSpan.FromSeconds(1)));

        // 阈值 1.0 要求完全一致：接近但不相同的文本不再命中。
        Assert.False(chain.Evaluate("今天天气真好", TimeSpan.FromSeconds(2)).IsEcho);
        Assert.True(chain.Evaluate("今天天气很好今天", TimeSpan.FromSeconds(2)).IsEcho);
    }

    /// <summary>
    /// 指定应用音源是进程环回，采不到本应用输出（P-03 实测：指定应用 + 播报开时环回采集到本应用音频峰值为 0），
    /// 因此即使 audio.echo.enabled=true 也不建抑制链——否则只会把与译文同时被采到的真实原声误抑。
    /// </summary>
    [Theory]
    [InlineData("app")]
    [InlineData("APP")]
    [InlineData(" app ")]
    public void Echo_Suppressor_Is_Not_Created_For_Application_Capture(string inputSource)
    {
        Assert.False(AudioConfigurationMapping.CanCaptureOwnPlayback(inputSource));
        Assert.Null(new AudioEchoConfiguration { Enabled = true }.CreateEchoSuppressor(inputSource));
    }

    [Theory]
    [InlineData("system")]
    [InlineData("microphone")]
    [InlineData(null)]
    public void Echo_Suppressor_Is_Created_For_Sources_That_Can_Capture_Own_Playback(string? inputSource)
    {
        Assert.True(AudioConfigurationMapping.CanCaptureOwnPlayback(inputSource));
        Assert.NotNull(new AudioEchoConfiguration { Enabled = true }.CreateEchoSuppressor(inputSource));
    }

    [Theory]
    [InlineData("system", true, "off", AudioDuckTarget.None)]
    [InlineData("system", true, null, AudioDuckTarget.None)]
    [InlineData("system", true, "duck", AudioDuckTarget.OtherApplications)]
    [InlineData("system", true, "mute", AudioDuckTarget.OtherApplications)]
    [InlineData("system", false, "mute", AudioDuckTarget.None)]
    [InlineData("app", true, "mute", AudioDuckTarget.TargetApplication)]
    [InlineData("app", true, "duck", AudioDuckTarget.TargetApplication)]
    [InlineData("APP", true, "mute", AudioDuckTarget.TargetApplication)]
    [InlineData("app", false, "mute", AudioDuckTarget.None)]
    [InlineData("microphone", true, "mute", AudioDuckTarget.None)]
    public void Ducking_Resolves_To_Audio_Scope(string inputSource, bool speak, string? ducking, AudioDuckTarget expected)
    {
        // 端点级压低/静音已废弃（会把本应用译文一起静音，且对指定应用音源无效，P-03）：
        // 作用对象只能是「其它应用会话 / 目标应用会话 / 不处理」。
        Assert.Equal(expected, AudioOutputConfiguration.ResolveDuckTarget(inputSource, speak, ducking));
    }

    [Fact]
    public void Ducking_Defaults_Off()
    {
        Assert.Equal("off", new AudioOutputConfiguration().Ducking);
    }
}
