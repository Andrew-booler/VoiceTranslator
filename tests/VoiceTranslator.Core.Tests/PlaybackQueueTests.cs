using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Core.Tests;

public sealed class PlaybackQueueTests
{
    private const int FrameBytes = PlaybackQueue.DefaultFrameBytes;

    private static byte[] Pcm(int frames, byte fill = 1) => Enumerable.Repeat(fill, frames * FrameBytes).ToArray();

    private static PlaybackFrame Read(PlaybackQueue queue, byte[] buffer)
    {
        Assert.True(queue.TryReadFrame(buffer, out var frame));
        return frame;
    }

    [Fact]
    public void Frames_Are_Read_In_Segment_Order_And_Keep_Segment_Boundaries()
    {
        var queue = new PlaybackQueue();
        queue.Append("s1", Pcm(2, 1));
        queue.Append("s2", Pcm(1, 2));
        queue.Complete("s1");
        queue.Complete("s2");

        Assert.Equal(2, queue.PendingSegments);
        Assert.Equal(TimeSpan.FromMilliseconds(60), queue.PendingAudio);

        var buffer = new byte[FrameBytes];

        var first = Read(queue, buffer);
        Assert.Equal("s1", first.SegmentId);
        Assert.True(first.IsSegmentFirst);
        Assert.False(first.IsSegmentEnd);
        Assert.Equal(1, buffer[0]);

        var second = Read(queue, buffer);
        Assert.Equal("s1", second.SegmentId);
        Assert.False(second.IsSegmentFirst);
        Assert.True(second.IsSegmentEnd);

        var third = Read(queue, buffer);
        Assert.Equal("s2", third.SegmentId);
        Assert.True(third.IsSegmentFirst);
        Assert.True(third.IsSegmentEnd);
        Assert.Equal(2, buffer[0]);

        Assert.False(queue.TryReadFrame(buffer, out _));
        Assert.True(queue.IsEmpty);
        Assert.Equal(0, queue.Underruns);
    }

    [Fact]
    public void Underrun_Writes_Silence_And_Counts_Without_Blocking()
    {
        var queue = new PlaybackQueue();
        queue.Append("s1", Pcm(1));
        var buffer = Enumerable.Repeat((byte)9, FrameBytes).ToArray();

        var data = Read(queue, buffer);
        Assert.False(data.IsUnderrun);

        var silence = Read(queue, buffer);
        Assert.True(silence.IsUnderrun);
        Assert.Equal("s1", silence.SegmentId);
        Assert.False(silence.IsSegmentFirst);
        Assert.False(silence.IsSegmentEnd);
        Assert.All(buffer, value => Assert.Equal(0, value));
        Assert.Equal(1, queue.Underruns);

        // 欠载后继续追加：数据帧照常取出，不影响段内连续性。
        queue.Append("s1", Pcm(1));
        queue.Complete("s1");
        var tail = Read(queue, buffer);
        Assert.False(tail.IsSegmentFirst);
        Assert.True(tail.IsSegmentEnd);
        Assert.Equal(1, queue.Underruns);
    }

    [Fact]
    public void Empty_Queue_Returns_False_Without_Counting_Underrun()
    {
        var queue = new PlaybackQueue();

        Assert.False(queue.TryReadFrame(new byte[FrameBytes], out _));
        Assert.Equal(0, queue.Underruns);
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public void Backlog_Drops_Oldest_Unstarted_Segment_By_Count()
    {
        var queue = new PlaybackQueue(maxPendingSegments: 3);
        for (var index = 1; index <= 3; index++)
        {
            queue.Append($"s{index}", Pcm(1));
            queue.Complete($"s{index}");
        }

        var dropped = queue.Append("s4", Pcm(1));
        queue.Complete("s4");

        Assert.Equal(new[] { "s1" }, dropped.ToArray());
        Assert.Equal(3, queue.PendingSegments);

        // 已丢弃段的后续入队不再进入队列，避免取消竞态把音频塞回来。
        Assert.Empty(queue.Append("s1", Pcm(1)));
        Assert.Equal(3, queue.PendingSegments);

        var buffer = new byte[FrameBytes];
        Assert.Equal("s2", Read(queue, buffer).SegmentId);
    }

    [Fact]
    public void Backlog_Drops_By_Pending_Audio_Length_But_Keeps_Single_Long_Segment()
    {
        var queue = new PlaybackQueue(maxPendingAudioMs: 5000, maxPendingSegments: 10);

        // 单段长于上限（6s）时没有可丢的旧段，不能把唯一一段丢掉。
        Assert.Empty(queue.Append("s1", Pcm(300)));
        queue.Complete("s1");
        Assert.Equal(1, queue.PendingSegments);
        Assert.Equal(TimeSpan.FromSeconds(6), queue.PendingAudio);

        var dropped = queue.Append("s2", Pcm(100));
        queue.Complete("s2");

        Assert.Equal(new[] { "s1" }, dropped.ToArray());
        Assert.Equal(1, queue.PendingSegments);
        Assert.Equal(TimeSpan.FromSeconds(2), queue.PendingAudio);
    }

    [Fact]
    public void Playing_Segment_Is_Never_Dropped()
    {
        var queue = new PlaybackQueue(maxPendingSegments: 2);
        queue.Append("s1", Pcm(2));
        queue.Complete("s1");

        var buffer = new byte[FrameBytes];
        Assert.Equal("s1", Read(queue, buffer).SegmentId); // s1 开播

        queue.Append("s2", Pcm(1));
        queue.Complete("s2");
        var dropped = queue.Append("s3", Pcm(1));
        queue.Complete("s3");

        Assert.Equal(new[] { "s2" }, dropped.ToArray());

        var tail = Read(queue, buffer);
        Assert.Equal("s1", tail.SegmentId);
        Assert.True(tail.IsSegmentEnd);

        var next = Read(queue, buffer);
        Assert.Equal("s3", next.SegmentId);
        Assert.True(next.IsSegmentFirst);
        Assert.True(next.IsSegmentEnd);
    }

    [Fact]
    public void Short_Tail_Is_Padded_To_A_Full_Frame_Without_Underrun()
    {
        var queue = new PlaybackQueue();
        var pcm = new byte[FrameBytes + 100];
        Array.Fill(pcm, (byte)7);
        queue.Append("s1", pcm);
        queue.Complete("s1");

        var buffer = new byte[FrameBytes];
        Assert.False(Read(queue, buffer).IsSegmentEnd);

        var tail = Read(queue, buffer);
        Assert.True(tail.IsSegmentEnd);
        Assert.Equal(7, buffer[0]);
        Assert.Equal(7, buffer[99]);
        Assert.Equal(0, buffer[100]);
        Assert.Equal(0, queue.Underruns);
    }

    [Fact]
    public void Clear_Returns_Pending_Segment_Ids()
    {
        var queue = new PlaybackQueue();
        queue.Append("s1", Pcm(1));
        queue.Append("s2", Pcm(1));

        Assert.Equal(new[] { "s1", "s2" }, queue.Clear().ToArray());
        Assert.True(queue.IsEmpty);
        Assert.False(queue.TryReadFrame(new byte[FrameBytes], out _));
    }
}
