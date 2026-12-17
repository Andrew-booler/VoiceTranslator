using System.Diagnostics;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Core.Tests;

public sealed class PlaybackPumpTests
{
    private const int FrameBytes = PlaybackQueue.DefaultFrameBytes;

    [Fact]
    public async Task Pump_Writes_Frames_In_Order_And_Reports_Segment_Boundaries()
    {
        var queue = new PlaybackQueue();
        queue.Append("s-1", new byte[3 * FrameBytes]);
        queue.Complete("s-1");
        queue.Append("s-2", new byte[2 * FrameBytes]);
        queue.Complete("s-2");

        var sink = new RecordingSink();
        var firstFrames = new List<string>();
        var endFrames = new List<string>();
        var pump = new PlaybackPump(
            queue,
            sink,
            (id, _) => { lock (firstFrames) { firstFrames.Add(id); } },
            (id, _) => { lock (endFrames) { endFrames.Add(id); } },
            deviceBuffer: TimeSpan.FromMilliseconds(20),
            tickMilliseconds: 5);

        using var stop = new CancellationTokenSource();
        var pumpTask = pump.RunAsync(stop.Token);
        await WaitUntilAsync(() => sink.Count >= 5 && Ends(endFrames) >= 2);
        stop.Cancel();
        await pumpTask;

        Assert.Equal(5, sink.Count);
        Assert.Equal(new[] { "s-1", "s-2" }, Snapshot(firstFrames));
        Assert.Equal(new[] { "s-1", "s-2" }, Snapshot(endFrames));
        Assert.Equal(5, pump.FramesWritten);
        Assert.True(queue.IsEmpty);
    }

    [Fact]
    public async Task Pump_Writes_Silence_On_Underrun_Without_Notifying()
    {
        var queue = new PlaybackQueue();
        var data = new byte[FrameBytes];
        data[0] = 1;
        queue.Append("s-1", data); // 未 Complete：首帧之后可取数据不足一帧

        var sink = new RecordingSink();
        var firstFrames = new List<string>();
        var endFrames = new List<string>();
        var pump = new PlaybackPump(
            queue,
            sink,
            (id, _) => { lock (firstFrames) { firstFrames.Add(id); } },
            (id, _) => { lock (endFrames) { endFrames.Add(id); } },
            deviceBuffer: TimeSpan.FromMilliseconds(20),
            tickMilliseconds: 5);

        using var stop = new CancellationTokenSource();
        var pumpTask = pump.RunAsync(stop.Token);
        await WaitUntilAsync(() => sink.Count >= 3);
        stop.Cancel();
        await pumpTask;

        // 欠载静音帧只写设备，不算段首/段末，也不推进段状态。
        Assert.Single(Snapshot(firstFrames));
        Assert.Empty(Snapshot(endFrames));
        Assert.True(queue.Underruns > 0, "应出现欠载补静音（FR-405）。");

        var frames = sink.Snapshot();
        Assert.Contains(frames, frame => frame.Any(sample => sample != 0));
        Assert.Contains(frames.Skip(1), frame => frame.All(sample => sample == 0));
    }

    private static int Ends(List<string> ends)
    {
        lock (ends)
        {
            return ends.Count;
        }
    }

    private static string[] Snapshot(List<string> items)
    {
        lock (items)
        {
            return items.ToArray();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5))
            {
                throw new TimeoutException("等待播放泵写入超时。");
            }

            await Task.Delay(5);
        }
    }

    /// <summary>输出设备替身：记录写出的每一帧（按帧拷贝，避免共享缓冲被复用）。</summary>
    private sealed class RecordingSink : IPlaybackSink
    {
        private readonly object _gate = new();
        private readonly List<byte[]> _frames = new();

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _frames.Count;
                }
            }
        }

        public void Write(ReadOnlySpan<byte> pcm)
        {
            lock (_gate)
            {
                _frames.Add(pcm.ToArray());
            }
        }

        public IReadOnlyList<byte[]> Snapshot()
        {
            lock (_gate)
            {
                return _frames.ToArray();
            }
        }
    }
}
