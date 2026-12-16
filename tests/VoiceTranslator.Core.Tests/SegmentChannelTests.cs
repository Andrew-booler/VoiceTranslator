using VoiceTranslator.Core.Pipeline;

namespace VoiceTranslator.Core.Tests;

/// <summary>docs/翻译流水线设计.md §4.1 的段通道口径：容量 4、FIFO、满时挤最旧并计数。</summary>
public sealed class SegmentChannelTests
{
    private static Segment NewSegment(int index) =>
        new($"s-{index:D6}", Language.Zh, TimeSpan.Zero, TimeSpan.FromMilliseconds(10));

    private static byte[] Audio(int index)
    {
        var pcm = new byte[4];
        pcm[0] = (byte)index;
        return pcm;
    }

    [Fact]
    public void Default_Capacity_Is_Four_Segments()
    {
        Assert.Equal(4, SegmentChannel.DefaultCapacity);
        Assert.Equal(4, new SegmentChannel().Capacity);
    }

    [Fact]
    public void Reads_Segments_In_Submission_Order()
    {
        var channel = new SegmentChannel();
        for (var index = 1; index <= 4; index++)
        {
            Assert.Null(channel.Write(NewSegment(index), Audio(index)));
        }

        Assert.Equal(4, channel.Count);
        Assert.Equal(0, channel.Dropped);

        for (var index = 1; index <= 4; index++)
        {
            Assert.True(channel.TryRead(out var segment, out var pcm));
            Assert.NotNull(segment);
            Assert.Equal($"s-{index:D6}", segment!.Id);
            Assert.Equal((byte)index, pcm.Span[0]);
        }

        Assert.Equal(0, channel.Count);
        Assert.False(channel.TryRead(out _, out _));
    }

    [Fact]
    public void Overflow_Evicts_Oldest_Segment_And_Counts_It()
    {
        var channel = new SegmentChannel();
        for (var index = 1; index <= 4; index++)
        {
            channel.Write(NewSegment(index), Audio(index));
        }

        var evicted = channel.Write(NewSegment(5), Audio(5));

        Assert.NotNull(evicted);
        Assert.Equal("s-000001", evicted!.Id);
        Assert.Equal(4, channel.Count);
        Assert.Equal(1, channel.Dropped);

        Assert.True(channel.TryRead(out var first, out _));
        Assert.Equal("s-000002", first!.Id);
    }

    [Fact]
    public void Eviction_Keeps_Newest_Segment_So_Audio_Is_Never_Lost_When_Full()
    {
        var channel = new SegmentChannel(capacity: 1);
        channel.Write(NewSegment(1), Audio(1));

        var evicted = channel.Write(NewSegment(2), Audio(2));

        Assert.Equal("s-000001", evicted!.Id);
        Assert.True(channel.TryRead(out var segment, out var pcm));
        Assert.Equal("s-000002", segment!.Id);
        Assert.Equal(2, pcm.Span[0]);
        Assert.Equal(1, channel.Dropped);
    }

    [Fact]
    public void Audio_Is_Copied_So_Caller_Can_Reuse_Its_Buffer()
    {
        var channel = new SegmentChannel();
        var buffer = Audio(7);
        channel.Write(NewSegment(7), buffer);

        buffer[0] = 99;

        Assert.True(channel.TryRead(out _, out var pcm));
        Assert.Equal(7, pcm.Span[0]);
    }

    [Fact]
    public void Empty_Channel_Returns_False()
    {
        var channel = new SegmentChannel();

        Assert.False(channel.TryRead(out var segment, out var pcm));
        Assert.Null(segment);
        Assert.True(pcm.IsEmpty);
    }

    [Fact]
    public void Invalid_Arguments_Are_Rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SegmentChannel(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SegmentChannel(-1));

        var channel = new SegmentChannel();
        Assert.Throws<ArgumentNullException>(() => channel.Write(null!, Audio(1)));
        Assert.Throws<ArgumentException>(() => channel.Write(NewSegment(1), ReadOnlyMemory<byte>.Empty));
    }
}
