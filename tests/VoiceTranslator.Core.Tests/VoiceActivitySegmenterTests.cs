using System.Buffers.Binary;
using VoiceTranslator.Core.Audio;

namespace VoiceTranslator.Core.Tests;

public sealed class VoiceActivitySegmenterTests
{
    private static readonly int BytesPerMillisecond = PcmFormat.Speech16kMono.BytesPerSecond / 1000;

    private static VadOptions Options(
        int endSilenceMs = 100,
        int minSpeechMs = 100,
        int preRollMs = 100,
        int tailMs = 300,
        int maxSegmentMs = 5000,
        int firstEndSilenceMs = 100,
        int gateHoldMs = 3000,
        int gateResumeMs = 200)
        => new()
        {
            EndSilence = TimeSpan.FromMilliseconds(endSilenceMs),
            FirstSegmentEndSilence = TimeSpan.FromMilliseconds(firstEndSilenceMs),
            MinSpeech = TimeSpan.FromMilliseconds(minSpeechMs),
            PreRoll = TimeSpan.FromMilliseconds(preRollMs),
            TailSilence = TimeSpan.FromMilliseconds(tailMs),
            MaxSegment = TimeSpan.FromMilliseconds(maxSegmentMs),
            SilenceGateHold = TimeSpan.FromMilliseconds(gateHoldMs),
            SilenceGateResume = TimeSpan.FromMilliseconds(gateResumeMs),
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
        var buffer = new byte[parts.Sum(p => p.Length)];
        var offset = 0;
        foreach (var part in parts)
        {
            part.CopyTo(buffer, offset);
            offset += part.Length;
        }

        return buffer;
    }

    private static List<SpeechSegment> TakeAll(VoiceActivitySegmenter segmenter)
    {
        var segments = new List<SpeechSegment>();
        while (segmenter.TryTakeSegment(out var segment))
        {
            segments.Add(segment);
        }

        return segments;
    }

    [Fact]
    public void Burst_Produces_One_Segment_With_PreRoll_And_PcmEnd_At_Speech_End()
    {
        var segmenter = new VoiceActivitySegmenter(Options());
        segmenter.Push(Concat(Silence(200), Tone(500), Silence(300)));

        var segments = TakeAll(segmenter);

        var segment = Assert.Single(segments);
        Assert.Equal(TimeSpan.FromMilliseconds(100), segment.PcmStart);
        Assert.Equal(TimeSpan.FromMilliseconds(700), segment.PcmEnd);
        Assert.Equal(700 * BytesPerMillisecond, segment.Audio.Length);
        Assert.False(segment.WasForcedCut);
        Assert.Equal(1, segmenter.Stats.EmittedSegments);
        Assert.Equal(0, segmenter.Stats.ShortSegmentDrops);
    }

    [Fact]
    public void Short_Burst_Is_Dropped_And_Counted_Without_Producing_Segment()
    {
        var options = Options(minSpeechMs: 150);
        var segmenter = new VoiceActivitySegmenter(options);

        segmenter.Push(Concat(Silence(300), Tone(100), Silence(300)));

        Assert.Empty(TakeAll(segmenter));
        Assert.Equal(1, segmenter.Stats.ShortSegmentDrops);
        Assert.Equal(0, segmenter.Stats.EmittedSegments);
    }

    [Fact]
    public void Long_Speech_Is_Force_Cut_At_Max_Segment()
    {
        var options = Options(endSilenceMs: 200, firstEndSilenceMs: 200, minSpeechMs: 100, maxSegmentMs: 1000);
        var segmenter = new VoiceActivitySegmenter(options);

        segmenter.Push(Tone(2500));
        segmenter.Flush();

        var segments = TakeAll(segmenter);
        Assert.Equal(3, segments.Count);
        Assert.Equal(2, segments.Count(s => s.WasForcedCut));
        Assert.Equal(1000 * BytesPerMillisecond, segments[0].Audio.Length);
        Assert.Equal(TimeSpan.FromSeconds(1), segments[0].PcmEnd);
        Assert.Equal(2, segmenter.Stats.ForcedCuts);
    }

    [Fact]
    public void Tail_Silence_Is_Capped_And_Does_Not_Move_PcmEnd()
    {
        var options = Options(endSilenceMs: 500, firstEndSilenceMs: 500, tailMs: 200, preRollMs: 0);
        var segmenter = new VoiceActivitySegmenter(options);

        segmenter.Push(Concat(Silence(100), Tone(200), Silence(1000)));

        var segment = Assert.Single(TakeAll(segmenter));
        Assert.Equal(TimeSpan.FromMilliseconds(100), segment.PcmStart);
        Assert.Equal(TimeSpan.FromMilliseconds(300), segment.PcmEnd);
        Assert.Equal(400 * BytesPerMillisecond, segment.Audio.Length);
    }

    [Fact]
    public void Silence_Gate_Activates_After_Hold_And_Releases_On_Speech()
    {
        var options = Options(gateHoldMs: 1000, gateResumeMs: 200);
        var segmenter = new VoiceActivitySegmenter(options);

        segmenter.Push(Silence(2000));
        Assert.True(segmenter.SilenceGateActive);
        Assert.Equal(1, segmenter.Stats.SilenceGateEpisodes);

        segmenter.Push(Concat(Tone(300), Silence(200)));
        Assert.False(segmenter.SilenceGateActive);
        Assert.Single(TakeAll(segmenter));
        Assert.True(segmenter.Stats.SilenceGateDuration >= TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Pushes_Of_Arbitrary_Chunk_Sizes_Produce_Identical_Segments()
    {
        var signal = Concat(Silence(200), Tone(500), Silence(300));
        var whole = new VoiceActivitySegmenter(Options());
        whole.Push(signal);
        var expected = Assert.Single(TakeAll(whole));

        var chunked = new VoiceActivitySegmenter(Options());
        var offset = 0;
        var sizes = new[] { 7, 13, 641, 3, 127, 999 };
        var index = 0;
        while (offset < signal.Length)
        {
            var length = Math.Min(sizes[index++ % sizes.Length], signal.Length - offset);
            chunked.Push(signal.AsSpan(offset, length));
            offset += length;
        }

        var actual = Assert.Single(TakeAll(chunked));
        Assert.Equal(expected.PcmStart, actual.PcmStart);
        Assert.Equal(expected.PcmEnd, actual.PcmEnd);
        Assert.Equal(expected.Audio, actual.Audio);
    }

    [Fact]
    public void Silent_Stream_Produces_No_Segments()
    {
        var segmenter = new VoiceActivitySegmenter(Options(gateHoldMs: 1000));

        segmenter.Push(Silence(5000));
        segmenter.Flush();

        Assert.Empty(TakeAll(segmenter));
        Assert.Equal(0, segmenter.Stats.ShortSegmentDrops);
        Assert.Equal(1, segmenter.Stats.SilenceGateEpisodes);
    }

    [Fact]
    public void Flush_Emits_Open_Segment()
    {
        var segmenter = new VoiceActivitySegmenter(Options(endSilenceMs: 1000, firstEndSilenceMs: 1000));

        segmenter.Push(Concat(Silence(100), Tone(400)));
        Assert.Empty(TakeAll(segmenter));

        var open = segmenter.Flush();

        Assert.Equal(TimeSpan.FromMilliseconds(400), open);
        var segment = Assert.Single(TakeAll(segmenter));
        Assert.Equal(TimeSpan.FromMilliseconds(500), segment.PcmEnd);
    }

    [Fact]
    public void Invalid_Options_Are_Rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoiceActivitySegmenter(Options(maxSegmentMs: 100, endSilenceMs: 100)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoiceActivitySegmenter(Options(minSpeechMs: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoiceActivitySegmenter(Options(gateHoldMs: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VoiceActivitySegmenter(new VadOptions { SpeechThresholdDbfs = 0 }));
    }
}
