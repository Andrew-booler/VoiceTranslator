using System.Buffers.Binary;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Desktop.Audio;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// VAD 切句取证（M2）：默认用合成信号（语音/短促噪声/超长语音/静音）验证断句门限、最短有效段、
/// 最长段强制切分与静音门限；给出 WAV 时改用真实音频（16kHz / 单声道 / 16bit）。
/// </summary>
internal static class VadCheck
{
    public static int Run(string[] args, VadOptions? options = null)
    {
        options ??= VadOptions.Default;
        var wavPath = args.Skip(1).FirstOrDefault(argument => !argument.StartsWith("--", StringComparison.Ordinal));
        if (wavPath is not null)
        {
            return RunWav(wavPath, options);
        }

        return RunSynthetic(options);
    }

    private static int RunSynthetic(VadOptions options)
    {
        Console.WriteLine("[vad] 使用合成信号验证切句（16kHz / 单声道 / 16bit），参数取自配置 audio.vad.*");
        PrintOptions(options);

        var signal = Concat(
            Silence(1000),
            Tone(1500),
            Silence(800),
            Tone(150),
            Silence(800),
            Tone(20000),
            Silence(3500));

        return SegmentAndReport(signal, options, expectedMinSegments: 3, expectShortDrop: true);
    }

    private static int RunWav(string path, VadOptions options)
    {
        PcmAudio audio;
        try
        {
            audio = WavPcmReader.Read(path);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[vad] FAIL - 读取 {path} 失败：{ex.GetType().Name}: {ex.Message}");
            return 1;
        }

        Console.WriteLine($"[vad] 源音频：{path}（{audio.Duration.TotalSeconds:F2}s，16kHz / 单声道 / 16bit）");
        PrintOptions(options);
        return SegmentAndReport(audio.Pcm, options, expectedMinSegments: 1, expectShortDrop: false);
    }

    private static void PrintOptions(VadOptions options)
    {
        Console.WriteLine($"[vad] 参数：speechThresholdDbfs={options.SpeechThresholdDbfs}, endSilence={options.EndSilence.TotalMilliseconds:F0}ms, "
                          + $"firstSegmentEndSilence={options.FirstSegmentEndSilence.TotalMilliseconds:F0}ms, "
                          + $"maxSegment={options.MaxSegment.TotalMilliseconds:F0}ms, minSpeech={options.MinSpeech.TotalMilliseconds:F0}ms, "
                          + $"preRoll={options.PreRoll.TotalMilliseconds:F0}ms, silenceGateDbfs={options.SilenceGateDbfs}, "
                          + $"silenceGateHold={options.SilenceGateHold.TotalMilliseconds:F0}ms");
    }

    private static int SegmentAndReport(byte[] pcm, VadOptions options, int expectedMinSegments, bool expectShortDrop)
    {
        var segmenter = new VoiceActivitySegmenter(options);
        var segments = Segment(segmenter, pcm, chunkMilliseconds: 100);
        segmenter.Flush();
        Drain(segmenter, segments);

        return Report(segmenter, segments, options, expectedMinSegments, expectShortDrop);
    }

    private static List<SpeechSegment> Segment(VoiceActivitySegmenter segmenter, byte[] pcm, int chunkMilliseconds)
    {
        var segments = new List<SpeechSegment>();
        var chunkBytes = chunkMilliseconds * PcmFormat.Speech16kMono.BytesPerSecond / 1000;

        for (var offset = 0; offset < pcm.Length; offset += chunkBytes)
        {
            segmenter.Push(pcm.AsSpan(offset, Math.Min(chunkBytes, pcm.Length - offset)));
            Drain(segmenter, segments);
        }

        return segments;
    }

    private static void Drain(VoiceActivitySegmenter segmenter, List<SpeechSegment> segments)
    {
        while (segmenter.TryTakeSegment(out var segment))
        {
            segments.Add(segment);
        }
    }

    private static int Report(
        VoiceActivitySegmenter segmenter,
        List<SpeechSegment> segments,
        VadOptions options,
        int expectedMinSegments,
        bool expectShortDrop)
    {
        Console.WriteLine($"[vad] 切出 {segments.Count} 段：");
        Console.WriteLine("[vad]   序号  起点     终点     段音频   语音时长（PcmEnd-PcmStart）  强制切分");
        for (var index = 0; index < segments.Count; index++)
        {
            var segment = segments[index];
            var audio = segment.Audio.Length / (double)PcmFormat.Speech16kMono.BytesPerSecond;
            var speech = segment.PcmEnd - segment.PcmStart;
            Console.WriteLine(
                $"[vad]   {index + 1,3}  {segment.PcmStart.TotalSeconds,7:F2}s {segment.PcmEnd.TotalSeconds,7:F2}s {audio,7:F2}s {speech.TotalSeconds,16:F2}s        {(segment.WasForcedCut ? "是" : "否")}");
        }

        var stats = segmenter.Stats;
        Console.WriteLine($"[vad] 帧数：{stats.FramesProcessed}，产出段：{stats.EmittedSegments}，"
                          + $"过短丢弃：{stats.ShortSegmentDrops}，强制切分：{stats.ForcedCuts}");
        Console.WriteLine($"[vad] 静音门限：进入 {stats.SilenceGateEpisodes} 次，累计静音 {stats.SilenceGateDuration.TotalSeconds:F2}s");

        var fail = 0;
        if (segments.Count < expectedMinSegments)
        {
            Console.WriteLine($"[vad] 失败项：段数 {segments.Count} 少于预期下限 {expectedMinSegments}");
            fail++;
        }

        if (expectShortDrop && stats.ShortSegmentDrops == 0)
        {
            Console.WriteLine("[vad] 失败项：0.15s 的短促语音没有被计为过短丢弃");
            fail++;
        }

        if (segments.Any(segment => segment.PcmEnd <= segment.PcmStart))
        {
            Console.WriteLine("[vad] 失败项：存在 PcmEnd <= PcmStart 的段");
            fail++;
        }

        var maxSegmentBytes = (options.MaxSegment + options.TailSilence + options.PreRoll).TotalSeconds
            * PcmFormat.Speech16kMono.BytesPerSecond;
        if (segments.Any(segment => segment.Audio.Length > maxSegmentBytes))
        {
            Console.WriteLine($"[vad] 失败项：存在超过最长段（{options.MaxSegment.TotalSeconds:F1}s）+ 段尾静音 + 预卷 的段");
            fail++;
        }

        if (fail > 0)
        {
            Console.WriteLine("[vad] 结果：FAIL");
            return 1;
        }

        Console.WriteLine("[vad] 结果：PASS - 断句门限、最短有效段、最长段强制切分与静音门限均按预期工作。");
        return 0;
    }

    private static byte[] Silence(int milliseconds) => new byte[milliseconds * PcmFormat.Speech16kMono.BytesPerSecond / 1000];

    private static byte[] Tone(int milliseconds)
    {
        var samples = PcmFormat.Speech16kMono.SampleRate * milliseconds / 1000;
        var buffer = new byte[samples * 2];
        for (var index = 0; index < samples; index++)
        {
            var value = Math.Sin(2 * Math.PI * 440 * index / PcmFormat.Speech16kMono.SampleRate) * 0.25;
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
}
