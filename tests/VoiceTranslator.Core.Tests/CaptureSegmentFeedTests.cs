using System.Buffers.Binary;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Tests;

/// <summary>
/// 采集侧装配（环冲 → 20ms 帧 → VAD → 有界段通道）的离线用例：不依赖音频设备与网络（NFR-09）。
/// </summary>
public sealed class CaptureSegmentFeedTests
{
    private static readonly int BytesPerMillisecond = PcmFormat.Speech16kMono.BytesPerSecond / 1000;

    private static VadOptions Options(
        int endSilenceMs = 500,
        int firstEndSilenceMs = 300,
        int minSpeechMs = 300,
        int preRollMs = 200)
        => new()
        {
            EndSilence = TimeSpan.FromMilliseconds(endSilenceMs),
            FirstSegmentEndSilence = TimeSpan.FromMilliseconds(firstEndSilenceMs),
            MinSpeech = TimeSpan.FromMilliseconds(minSpeechMs),
            PreRoll = TimeSpan.FromMilliseconds(preRollMs),
        };

    private static byte[] Silence(int milliseconds) => new byte[milliseconds * BytesPerMillisecond];

    private static byte[] Tone(int milliseconds, double amplitude = 0.25, double frequency = 440)
    {
        var samples = milliseconds * PcmFormat.Speech16kMono.SampleRate / 1000;
        var buffer = new byte[samples * 2];
        for (var index = 0; index < samples; index++)
        {
            var value = Math.Sin(2 * Math.PI * frequency * index / PcmFormat.Speech16kMono.SampleRate) * amplitude;
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(index * 2), (short)(value * short.MaxValue));
        }

        return buffer;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var buffer = new byte[parts.Sum(part => part.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(buffer, offset);
            offset += part.Length;
        }

        return buffer;
    }

    private static PcmRingBuffer BufferWith(byte[] pcm)
    {
        var buffer = new PcmRingBuffer(Math.Max(pcm.Length * 2, PcmFormat.Speech16kMono.BytesPerSecond));
        buffer.Write(pcm);
        return buffer;
    }

    [Fact]
    public void Pump_Emits_Segment_Into_Channel_With_Session_Timeline()
    {
        var buffer = BufferWith(Concat(Silence(200), Tone(500), Silence(400)));
        var feed = new CaptureSegmentFeed(buffer, Options(), clock: () => TimeSpan.Zero);

        var enqueued = feed.Pump();

        Assert.Equal(1, enqueued);
        Assert.Equal(1, feed.ChannelPending);
        Assert.Equal(1, feed.SegmentsIngested);
        Assert.Equal(0, feed.EvictedSegments);
        Assert.True(feed.TryTake(out var segment, out var pcm));
        Assert.NotNull(segment);
        Assert.Equal("s-000001", segment!.Id);
        Assert.Equal(TimeSpan.Zero, segment.PcmStart);
        Assert.Equal(TimeSpan.FromMilliseconds(700), segment.PcmEnd);
        Assert.False(pcm.IsEmpty);
        Assert.True(pcm.Length > PcmFormat.Speech16kMono.BytesPerSecond / 2);
        Assert.False(feed.TryTake(out _, out _));
    }

    [Fact]
    public void Pump_Evicts_Oldest_Segment_And_Marks_ChannelBacklog()
    {
        var buffer = BufferWith(Concat(Silence(100), Tone(400), Silence(400), Tone(400), Silence(600)));
        var feed = new CaptureSegmentFeed(buffer, Options(), clock: () => TimeSpan.Zero, channelCapacity: 1);

        feed.Pump();

        Assert.Equal(2, feed.SegmentsIngested);
        Assert.Equal(1, feed.EvictedSegments);
        Assert.Equal(1, feed.ChannelPending);
        var evicted = Assert.Single(feed.RecentEvicted);
        Assert.Equal("s-000001", evicted.Id);
        Assert.Equal(SegmentState.Dropped, evicted.State);
        Assert.Equal(SegmentDropReason.ChannelBacklog, evicted.DropReason);
        Assert.True(feed.TryTake(out var remaining, out _));
        Assert.Equal("s-000002", remaining!.Id);
    }

    [Fact]
    public void Pump_Consumes_Whole_Frames_Only_And_Keeps_Remainder()
    {
        var buffer = BufferWith(new byte[1000]);
        var feed = new CaptureSegmentFeed(buffer, Options(), clock: () => TimeSpan.Zero);

        var enqueued = feed.Pump();

        Assert.Equal(0, enqueued);
        Assert.Equal(1, feed.FramesPumped);
        Assert.Equal(1000 - CaptureSegmentFeed.FrameBytes, buffer.AvailableBytes);
    }

    [Fact]
    public void Short_Burst_Does_Not_Produce_Segment_And_Is_Counted_By_Vad()
    {
        var buffer = BufferWith(Concat(Silence(200), Tone(150), Silence(400)));
        var feed = new CaptureSegmentFeed(buffer, Options(), clock: () => TimeSpan.Zero);

        feed.Pump();

        Assert.Equal(0, feed.SegmentsIngested);
        Assert.Equal(0, feed.ChannelPending);
        Assert.Equal(1, feed.VadStats.ShortSegmentDrops);
    }

    [Fact]
    public void Flush_Emits_Open_Segment_With_Open_Duration()
    {
        // Q-14：说完最后一句立刻停止——Flush 把开口段补成段，并回传开口段的语音时长。
        var buffer = BufferWith(Concat(Silence(200), Tone(600)));
        var feed = new CaptureSegmentFeed(
            buffer,
            Options(endSilenceMs: 1000, firstEndSilenceMs: 1000),
            clock: () => TimeSpan.Zero);

        feed.Pump();
        Assert.Equal(0, feed.SegmentsIngested);

        var flush = feed.Flush();

        Assert.Equal(TimeSpan.FromMilliseconds(600), flush.OpenSegment);
        Assert.Equal(1, flush.EmittedSegments);
        Assert.Equal(1, feed.SegmentsIngested);
        Assert.True(feed.TryTake(out var segment, out var pcm));
        Assert.Equal(TimeSpan.FromMilliseconds(800), segment!.PcmEnd);
        Assert.False(pcm.IsEmpty);
    }

    [Fact]
    public void Flush_Reports_Length_Of_Too_Short_Open_Segment_Without_Emitting()
    {
        var buffer = BufferWith(Concat(Silence(200), Tone(120)));
        var feed = new CaptureSegmentFeed(
            buffer,
            Options(endSilenceMs: 1000, firstEndSilenceMs: 1000, minSpeechMs: 300),
            clock: () => TimeSpan.Zero);

        feed.Pump();
        var flush = feed.Flush();

        Assert.Equal(TimeSpan.FromMilliseconds(120), flush.OpenSegment);
        Assert.Equal(0, flush.EmittedSegments);
        Assert.Equal(0, feed.SegmentsIngested);
        Assert.False(feed.TryTake(out _, out _));
        Assert.Equal(1, feed.VadStats.ShortSegmentDrops);
    }

    [Fact]
    public void Segment_Ids_Are_Sequential_And_Use_Clock_Origin()
    {
        var buffer = BufferWith(Concat(
            Silence(100), Tone(400), Silence(400),
            Tone(400), Silence(600)));
        var feed = new CaptureSegmentFeed(
            buffer,
            Options(),
            clock: () => TimeSpan.FromSeconds(10),
            channelCapacity: 4);

        feed.Pump();

        Assert.True(feed.TryTake(out var first, out _));
        Assert.True(feed.TryTake(out var second, out _));
        Assert.Equal("s-000001", first!.Id);
        Assert.Equal("s-000002", second!.Id);
        Assert.Equal(TimeSpan.FromSeconds(10), first.PcmStart);
        Assert.True(second.PcmStart > first.PcmStart);
    }
}
