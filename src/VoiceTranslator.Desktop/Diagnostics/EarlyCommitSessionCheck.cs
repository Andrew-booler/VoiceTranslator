using System.Diagnostics;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Core.Providers.Aliyun;
using VoiceTranslator.Desktop.Audio;
using VoiceTranslator.Desktop.Session;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 提前送翻的真实会话取证（docs/翻译流水线设计.md「提前送翻」）：
/// 真实设备采集（WASAPI 系统混音环回）+ 语料播放（默认用 TTS 合成的无标点长句，也可传 WAV），
/// 用真实 ASR / 翻译客户端跑完整 <see cref="VoiceSession"/>，三件事一次说清：
/// 1) 同一连接上连续 run-task / finish-task（10s 截断重开任务）不报错、单元不重复送翻、送帧不丢；
/// 2) 连续不停顿语音超过 10s 时，音频级强制截断用服务端终结文本送翻，后续音频在同一连接的新任务继续；
/// 3) 未成句时停止会话（<c>--stop-at</c>），尾段取服务端终结文本送翻（或 1.5s 宽限超时计 FinishTimeouts），
///    不产生半截字幕。
/// 默认参数与生产一致（<c>providers.asr.maxSentenceSilence=400</c>、<c>maxUtteranceSeconds=10</c>），
/// 单元清单同时用于观察真实语流是否被 400ms 断句切得过碎（单元数、字数分布、碎片样例）。
/// 不播报（<c>audio.output.speak=false</c>）：跳过 TTS 合成与播放，避免本应用播出的译文被环回采集再识别。
/// </summary>
internal static class EarlyCommitSessionCheck
{
    /// <summary>
    /// 无标点长句（默认语料，约 15s）：不给服务端任何句末标点线索，尽量构造连续不停顿的语流，
    /// 让「10s 音频级强制截断」这条路径真的被走到。
    /// </summary>
    private const string LongSpeechText =
        "今天天气很好我们下午去公园散步顺便去看看附近新开的那家书店听说里面还有咖啡区"
        + "可以坐下来慢慢看如果时间来得及我们再去吃碗面然后沿着河边走一走看看傍晚的灯光"
        + "最后再坐地铁回家顺便在路上买点水果明天早上当早餐";

    /// <summary>播放帧：100ms = 3200 字节（16kHz / 单声道 / 16bit）。</summary>
    private const int PlaybackFrameBytes = 3200;

    /// <summary>播放预写 300ms：吸收 Task.Delay 的定时抖动，避免开播即欠载。</summary>
    private const int PlaybackPrefillBytes = 9600;

    public static async Task<int> RunAsync(AppConfiguration configuration, string[] args)
    {
        var options = ParseArguments(args);

        var asr = configuration.Providers.Asr;
        var tts = configuration.Providers.Tts;
        Console.WriteLine("[early-session] 提前送翻真实会话取证：真实设备采集（系统混音环回）+ 语料播放 + 真实供应商");

        if (!asr.HasApiKey || !configuration.Providers.Mt.HasApiKey)
        {
            Console.WriteLine("[early-session] 结果：FAIL - 需要 providers.asr 与 providers.mt 的密钥；先执行 --verify-config 查看来源。");
            return 1;
        }

        if (!string.Equals(asr.Type, "aliyun", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[early-session] 结果：FAIL - providers.asr.type={asr.Type}，当前只实现 aliyun。");
            return 1;
        }

        if (options.WavPath is null && !tts.HasApiKey)
        {
            Console.WriteLine("[early-session] 结果：FAIL - 默认语料由 TTS 合成，需要 providers.tts 的密钥；或用位置参数给一个 16k/1ch/16bit WAV。");
            return 1;
        }

        if (!string.Equals(configuration.Audio.Input.Source, "system", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[early-session] 注意：audio.input.source={configuration.Audio.Input.Source}，取证强制改为 system（系统混音环回），"
                              + "因为语料是播到默认输出设备的。");
        }

        // 取证配置：固定系统混音环回、不播报（避免译文回采污染输入），断句阈值/10s 上限按参数或生产默认。
        var checkConfiguration = configuration with
        {
            Audio = configuration.Audio with
            {
                Input = configuration.Audio.Input with { Source = "system" },
                Output = configuration.Audio.Output with { Speak = false },
            },
            Providers = configuration.Providers with
            {
                Asr = configuration.Providers.Asr with
                {
                    MaxSentenceSilence = options.SilenceMs ?? asr.MaxSentenceSilence,
                    MaxUtteranceSeconds = options.MaxUtteranceSeconds ?? asr.MaxUtteranceSeconds,
                },
            },
        };

        var silence = checkConfiguration.Providers.Asr.MaxSentenceSilence;
        var maxUtterance = checkConfiguration.Providers.Asr.MaxUtteranceSeconds;

        Console.WriteLine($"[early-session] 参数：max_sentence_silence={silence}ms，maxUtterance={maxUtterance}s，"
                          + $"停止宽限={VoiceSession.StopGraceDuration.TotalSeconds:F1}s，"
                          + $"源语言={(options.Language ?? configuration.Ui.SourceLanguage)}，不播报（跳过 TTS 与播放）");
        Console.WriteLine($"[early-session] 驱动方式：语料播到默认输出设备 + WASAPI 系统混音环回采集"
                          + (options.StopAtMs is { } stop ? $"；在播放 {stop}ms 时停止会话（未成句场景）" : $"；完整播放后收尾"));

        PcmAudio audio;
        string source;
        AliyunSpeechSynthesizer? synthesizer = null;
        try
        {
            if (options.WavPath is { } path)
            {
                audio = WavPcmReader.Read(path);
                source = $"WAV {Path.GetFileName(path)}（{audio.Duration.TotalSeconds:F2}s）";
                Console.WriteLine($"[early-session] 语料：{source}");
            }
            else
            {
                synthesizer = new AliyunSpeechSynthesizer(tts.ApiKey, tts.Type, tts.Voice, tts.Speed);
                var pcm = await SynthesizeAsync(synthesizer, LongSpeechText);
                audio = new PcmAudio(pcm, TimeSpan.FromSeconds(pcm.Length / 32000.0));
                source = $"TTS 合成无标点长句（{audio.Duration.TotalSeconds:F2}s，「{Truncate(LongSpeechText, 24)}」）";
                Console.WriteLine($"[early-session] 语料：{source}");

                if (audio.Duration <= TimeSpan.FromSeconds(maxUtterance + 1))
                {
                    Console.WriteLine($"[early-session] 注意：语料只有 {audio.Duration.TotalSeconds:F2}s，不足以构造「超过 {maxUtterance}s 不停顿」的场景。");
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[early-session] 结果：FAIL - 语料准备失败 {ex.GetType().Name}: {ex.Message}");
            return 1;
        }

        var endpoint = string.IsNullOrWhiteSpace(asr.Endpoint) ? AliyunSpeechRecognizer.DefaultEndpoint : new Uri(asr.Endpoint);
        await using var recognizer = new AliyunSpeechRecognizer(
            asr.ApiKey,
            AliyunSpeechRecognizer.DefaultModel,
            endpoint,
            silence);
        var translator = new AliyunTranslator(checkConfiguration.Providers.Mt.ApiKey, checkConfiguration.Providers.Mt.Type);

        var session = new VoiceSession(
            checkConfiguration,
            recognizer,
            translator,
            Array.Empty<ISpeechSynthesizer>(),
            options.Language ?? checkConfiguration.Ui.SourceLanguage);
        var clock = Stopwatch.StartNew();
        var progress = new ProgressPrinter(clock);

        try
        {
            session.Start();
            Console.WriteLine($"[early-session] 采集设备：{session.CaptureDevice}；音源={checkConfiguration.Audio.Input.Source}；"
                              + $"采集缓冲 {checkConfiguration.Audio.Capture.BufferSeconds}s");

            using var playbackCts = new CancellationTokenSource();
            using var player = new WasapiPcmPlayer();
            Console.WriteLine($"[early-session] 播放设备：{player.DeviceName}（{player.MixFormat.SampleRate}Hz/{player.MixFormat.Channels}ch）");
            var playback = Task.Run(() => PlayAsync(audio.Pcm, player, clock, playbackCts.Token));

            if (options.StopAtMs is { } stopAt)
            {
                while (clock.Elapsed.TotalMilliseconds < stopAt)
                {
                    await Task.Delay(200);
                    progress.Print(session);
                }

                playbackCts.Cancel();
                try
                {
                    await playback;
                }
                catch (OperationCanceledException)
                {
                    // 到点停止播放：后面不再出声，停止时的尾段取自已经送出的音频。
                }

                Console.WriteLine($"[early-session] 到 {clock.Elapsed.TotalMilliseconds:F0}ms 停止会话（播放停在 "
                                  + $"{Math.Min(clock.Elapsed.TotalMilliseconds, audio.Duration.TotalMilliseconds):F0}ms 语料处，未成句）");
                await session.StopAsync();
            }
            else
            {
                while (!playback.IsCompleted)
                {
                    await Task.Delay(200);
                    progress.Print(session);
                }

                await playback; // 播放异常在此暴露（设备被独占等）
                Console.WriteLine($"[early-session] 语料播放结束（{clock.Elapsed.TotalSeconds:F2}s），等待服务端断句与译文…");

                var settleEnd = clock.Elapsed + TimeSpan.FromSeconds(options.SettleSeconds);
                while (clock.Elapsed < settleEnd)
                {
                    await Task.Delay(200);
                    progress.Print(session);
                }

                await session.StopAsync();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[early-session] 结果：FAIL - {ex.GetType().Name}: {ex.Message}");
            await session.StopAsync();
            return 1;
        }
        finally
        {
            await session.DisposeAsync();
            if (synthesizer is not null)
            {
                await synthesizer.DisposeAsync();
            }
        }

        var snapshot = session.FinalSnapshot;
        if (snapshot is null)
        {
            Console.WriteLine("[early-session] 结果：FAIL - 会话停止后没有统计快照。");
            return 1;
        }

        return Report(snapshot, recognizer, audio, source, options, maxUtterance, clock.Elapsed);
    }

    /// <summary>按实时节奏把语料写进默认输出设备；预写 300ms 后用测时补偿，抖动由设备缓冲吸收。</summary>
    private static async Task PlayAsync(byte[] pcm, WasapiPcmPlayer player, Stopwatch clock, CancellationToken cancellationToken)
    {
        var start = clock.Elapsed;
        var written = 0;

        for (var offset = 0; offset < pcm.Length; offset += PlaybackFrameBytes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var length = Math.Min(PlaybackFrameBytes, pcm.Length - offset);

            if (written >= PlaybackPrefillBytes)
            {
                var due = start + TimeSpan.FromMilliseconds((written - PlaybackPrefillBytes) / 32.0);
                var wait = due - clock.Elapsed;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, cancellationToken);
                }
            }

            player.Write(pcm.AsSpan(offset, length));
            written += length;
        }

        // 让设备把缓冲里剩下的 300ms 播完，避免停止采集时最后一句被切断。
        await Task.Delay(400, cancellationToken);
    }

    private static async Task<byte[]> SynthesizeAsync(AliyunSpeechSynthesizer synthesizer, string text)
    {
        using var stream = new MemoryStream();
        await foreach (var frame in synthesizer.SynthesizeAsync(text, CancellationToken.None))
        {
            stream.Write(frame.Span);
        }

        return stream.ToArray();
    }

    private static int Report(
        VoiceSessionSnapshot snapshot,
        AliyunSpeechRecognizer recognizer,
        PcmAudio audio,
        string source,
        Options options,
        int maxUtterance,
        TimeSpan elapsed)
    {
        Console.WriteLine();
        Console.WriteLine($"[early-session] 会话时长：{elapsed.TotalSeconds:F1}s；语料：{source}");
        Console.WriteLine($"[early-session] 采集：回调 {snapshot.CaptureCallbacks}，设备字节 {snapshot.CaptureDeviceBytes}，"
                          + $"环形缓冲丢弃 {snapshot.CaptureDroppedBytes} 字节（{snapshot.CaptureDevice}）；"
                          + $"取帧 {snapshot.FramesPumped} 帧（20ms/帧）");

        if (snapshot.CommitFailure is { } commitFailure)
        {
            Console.WriteLine($"[early-session] 提前送翻失败：{commitFailure}");
        }

        if (snapshot.Failure is { } failure)
        {
            Console.WriteLine($"[early-session] 会话异常：{failure.GetType().Name}: {failure.Message}");
        }

        Console.WriteLine($"[early-session] 提前送翻计数：单元 {snapshot.CommitUnits}，强制终结 {snapshot.CommitForcedTruncations}"
                          + $"（计数口径含停止时的 1 次），拆分单元 {snapshot.CommitSplitUnits}，"
                          + $"识别任务 {snapshot.CommitSessions}，送帧丢弃 {snapshot.CommitDroppedFrames}，"
                          + $"finish 超时 {snapshot.CommitFinishTimeouts}；ASR 建连 {recognizer.ConnectionCount} 次");
        Console.WriteLine($"[early-session] 管线：提交 {snapshot.SubmittedSegments} 段，未提交丢弃 {snapshot.UnsubmittedDropped}，"
                          + $"积压丢弃 {snapshot.BacklogDrops}，阶段暂停丢弃 {snapshot.StagePausedDrops}，熔断 {snapshot.CircuitBreakerTrips}；"
                          + $"停止宽限 {snapshot.StopGraceElapsed.TotalSeconds:F2}s / 上限 {snapshot.StopGrace.TotalSeconds:F1}s，"
                          + $"因停止丢弃 {snapshot.StoppedDrops} 段");

        var units = snapshot.Segments.ToList();
        Console.WriteLine();
        Console.WriteLine("[early-session] 单元清单（段 id / 强制 / 音频区间 / 送翻时刻 / 状态 / 原文 / 译文）");
        foreach (var segment in units)
        {
            var triggered = segment.CommitTriggeredAt is { } at ? $"{at.TotalSeconds:F2}s" : "—";
            var translated = segment.TranslationCompletedAt is { } translatedAt
                ? $"译出 {translatedAt.TotalSeconds:F2}s"
                : segment.DropReason is { } reason ? $"丢弃 {reason}" : "未译出";
            Console.WriteLine($"[early-session]   {segment.Id} 强制={(segment.ForcedTruncation ? "是" : "否")} "
                              + $"Pcm {segment.PcmStart.TotalSeconds:F2}～{segment.PcmEnd.TotalSeconds:F2}s "
                              + $"送翻@{triggered} 状态={segment.State} {translated} "
                              + $"原文「{Truncate(segment.SourceText, 40)}」"
                              + (segment.TranslatedText is { } text ? $" 译文「{Truncate(text, 40)}」" : string.Empty));
        }

        if (units.Count == 0)
        {
            Console.WriteLine("[early-session]   （无单元）");
        }

        PrintSegmentation(units, elapsed);

        return Check(snapshot, units, audio, options, maxUtterance, recognizer);
    }

    /// <summary>400ms 断句下的过切观察：单元数、字数分布、碎片样例与单元音频连续性。</summary>
    private static void PrintSegmentation(IReadOnlyList<Segment> units, TimeSpan elapsed)
    {
        if (units.Count == 0)
        {
            return;
        }

        var lengths = units.Select(segment => segment.SourceText?.Trim().Length ?? 0).ToList();
        var fragments = units.Where(segment => (segment.SourceText?.Trim().Length ?? 0) <= 6).ToList();
        var gaps = new List<double>();
        for (var index = 1; index < units.Count; index++)
        {
            gaps.Add((units[index].PcmStart - units[index - 1].PcmEnd).TotalMilliseconds);
        }

        Console.WriteLine();
        Console.WriteLine($"[early-session] 过切观察：{units.Count} 个单元 / {elapsed.TotalSeconds:F1}s ≈ "
                          + $"{units.Count / Math.Max(elapsed.TotalSeconds, 1) * 10:F1} 单元/10s；"
                          + $"字数 min {lengths.Min()} / 中位 {Percentile(lengths, 50):F0} / max {lengths.Max()}，"
                          + $"≤6 字的碎片 {fragments.Count} 个");
        Console.WriteLine($"[early-session] 单元音频连续性：相邻单元间隙 min {(gaps.Count == 0 ? 0 : gaps.Min()):F0}ms / "
                          + $"max {(gaps.Count == 0 ? 0 : gaps.Max()):F0}ms（间隙即句间静音，计入下一个单元前应接近 0）");

        foreach (var fragment in fragments.Take(10))
        {
            Console.WriteLine($"[early-session]   碎片样例：{fragment.Id} Pcm {fragment.PcmStart.TotalSeconds:F2}～"
                              + $"{fragment.PcmEnd.TotalSeconds:F2}s「{Truncate(fragment.SourceText, 20)}」");
        }

        Console.WriteLine("           字数分布：" + string.Join(" / ", units.Select(segment => segment.SourceText?.Trim().Length ?? 0)));

        // 一句一条字幕：定稿文本按句拆分后，强制截断/停止尾段不应再出现「一段含两句」。
        var multiSentence = units
            .Where(segment => SentenceTextSplitter.Split(segment.SourceText).Count > 1)
            .ToList();
        Console.WriteLine($"[early-session] 一句一段核对：含多句的段 {multiSentence.Count} 个"
                          + (multiSentence.Count == 0
                              ? "（没有一段含两句）"
                              : "：" + string.Join("、", multiSentence.Select(segment => segment.Id))));
    }

    private static int Check(
        VoiceSessionSnapshot snapshot,
        IReadOnlyList<Segment> units,
        PcmAudio audio,
        Options options,
        int maxUtterance,
        AliyunSpeechRecognizer recognizer)
    {
        var problems = new List<string>();
        var notes = new List<string>();

        if (snapshot.Failure is { } failure)
        {
            problems.Add($"会话异常 {failure.GetType().Name}: {failure.Message}");
        }

        if (snapshot.CommitFailure is { } commitFailure)
        {
            problems.Add($"提前送翻失败：{commitFailure}");
        }

        if (snapshot.CaptureCallbacks == 0 || snapshot.CaptureDeviceBytes == 0)
        {
            problems.Add("采集回调为 0（无音频设备、系统静音或设备被独占），先执行 --verify-capture 2 查设备");
        }

        if (snapshot.CommitUnits == 0)
        {
            problems.Add("没有产生任何送翻单元（语料未被环回采集到，或服务端未断句）");
        }

        if (snapshot.SubmittedSegments != snapshot.CommitUnits)
        {
            problems.Add($"提交段数 {snapshot.SubmittedSegments} 与单元数 {snapshot.CommitUnits} 不一致");
        }

        if (snapshot.CommitDroppedFrames != 0)
        {
            problems.Add($"送帧队列丢弃 {snapshot.CommitDroppedFrames} 帧（应丢弃 0：D-02 不追补但也不该在 1s 队列下溢出）");
        }

        // 不重复送翻：同一文本连续出现两次，或同一音频区间被两个单元覆盖，都算重复。
        for (var index = 1; index < units.Count; index++)
        {
            var previous = units[index - 1];
            var current = units[index];
            if (string.Equals(previous.SourceText?.Trim(), current.SourceText?.Trim(), StringComparison.Ordinal))
            {
                problems.Add($"单元 {previous.Id} 与 {current.Id} 文本重复（同一句被送翻两次）");
            }

            if (current.PcmStart < previous.PcmEnd - TimeSpan.FromMilliseconds(1))
            {
                problems.Add($"单元 {previous.Id} 与 {current.Id} 音频区间重叠（{previous.PcmEnd.TotalSeconds:F2}s > "
                             + $"{current.PcmStart.TotalSeconds:F2}s）");
            }
        }

        if (units.Any(unit => !Segment.IsTerminal(unit.State)))
        {
            problems.Add("存在未到终态的段");
        }

        if (units.Any(unit => string.IsNullOrWhiteSpace(unit.SourceText)))
        {
            problems.Add("存在没有原文的单元（送翻单元必须带服务端终结文本）");
        }

        // 一句一条字幕：强制截断/停止尾段的定稿文本已按句拆分，不应再有「一段含两句」。
        var multiSentenceForced = units
            .Where(unit => unit.ForcedTruncation && SentenceTextSplitter.Split(unit.SourceText).Count > 1)
            .ToList();
        if (multiSentenceForced.Count > 0)
        {
            problems.Add($"强制截断/停止尾段里仍有 {multiSentenceForced.Count} 段含多句"
                         + $"（{string.Join("、", multiSentenceForced.Select(unit => unit.Id))}），未按句拆分");
        }

        // 单元音频覆盖：最后一个单元的终点应接近语料时长（含播放延迟与停止点截断）。
        var covered = units.Count == 0 ? 0 : units[^1].PcmEnd.TotalSeconds;
        var expected = options.StopAtMs is { } stopAt
            ? Math.Min(stopAt, audio.Duration.TotalMilliseconds) / 1000.0
            : audio.Duration.TotalSeconds;
        var coverageDelta = covered - expected;
        Console.WriteLine();
        Console.WriteLine($"[early-session] 音频覆盖：单元终点 {covered:F2}s / 语料{(options.StopAtMs is null ? "全长" : "到停止点")} "
                          + $"{expected:F2}s，差 {coverageDelta:+0.00;-0.00}s（含播放启动与 300ms 预写延迟）");

        if (expected - covered > 1.5)
        {
            problems.Add($"单元音频比语料少 {expected - covered:F2}s（疑似丢帧或尾段未被送翻）");
        }

        var forced = units.Where(unit => unit.ForcedTruncation).ToList();
        var natural = units.Where(unit => !unit.ForcedTruncation).ToList();

        // 专项 1：同一连接连续 run-task / finish-task。
        if (snapshot.CommitSessions > 1)
        {
            notes.Add($"同一连接上先后开了 {snapshot.CommitSessions} 个识别任务（ASR 建连 {recognizer.ConnectionCount} 次），"
                      + "finish-task → run-task 往返未见错误");
        }

        // 专项 1b：强制截断/停止尾段的定稿文本按句拆分（一条字幕一句话）。
        if (snapshot.CommitSplitUnits > 0)
        {
            notes.Add($"强制截断/停止尾段按句拆分出 {snapshot.CommitSplitUnits} 个额外送翻单元"
                      + $"（单元 {snapshot.CommitUnits} 个，含多句的段 0 个；额外翻译调用即 {snapshot.CommitSplitUnits} 次）");
        }

        // 专项 2：10s 音频级强制截断 + 同连接续识别。
        // 计数口径：强制终结含「停止时的那一次」，这里只取 10s 上限产生的截断。
        var capTruncations = Math.Max(0, snapshot.CommitForcedTruncations - 1);
        if (options.StopAtMs is null)
        {
            if (capTruncations > 0)
            {
                var cap = TimeSpan.FromSeconds(maxUtterance);
                var continued = units.Where(unit => unit.PcmEnd > cap).ToList();
                notes.Add($"{maxUtterance}s 音频级强制截断 {capTruncations} 次（截断时先停送音频再 finish-task）"
                          + (continued.Count > 0
                              ? $"；截断点之后仍有 {continued.Count} 个单元：{string.Join("、", continued.Select(unit => $"{unit.Id} 起于 {unit.PcmStart.TotalSeconds:F2}s"))}（同连接新任务继续识别）"
                              : "；截断后没有更多单元"));
                if (continued.Count == 0 && expected > maxUtterance + 1)
                {
                    problems.Add($"{maxUtterance}s 截断后没有后续单元，无法证明同连接继续识别");
                }
            }
            else if (expected > maxUtterance + 1)
            {
                problems.Add($"语料 {expected:F1}s 且预期不停顿，但没有触发 {maxUtterance}s 音频级强制截断"
                             + "（服务端在 10s 内就断句了，本次不构成专项 2 的证据）");
            }
            else
            {
                notes.Add($"语料只有 {expected:F1}s，没有覆盖 {maxUtterance}s 截断路径");
            }
        }

        // 专项 3：未成句时停止。
        if (options.StopAtMs is { } stopMs)
        {
            var last = units.LastOrDefault();
            var stopPoint = TimeSpan.FromMilliseconds(stopMs);
            if (snapshot.CommitFinishTimeouts > 0)
            {
                notes.Add($"停止时 finish-task 在 {snapshot.StopGrace.TotalSeconds:F1}s 宽限内未返回（超时 {snapshot.CommitFinishTimeouts} 次）："
                          + (last is null ? "不产出尾段，也没有半截字幕" : $"只有 {last.Id} 一个单元"));
            }
            else if (last is not null && last.PcmEnd >= stopPoint - TimeSpan.FromSeconds(1.5))
            {
                notes.Add($"停止尾段由服务端终结文本产生：{last.Id}（本地截断标记={last.ForcedTruncation}）"
                          + $"「{Truncate(last.SourceText, 40)}」，Pcm 到 {last.PcmEnd.TotalSeconds:F2}s"
                          + $"（停止点 {stopPoint.TotalSeconds:F2}s；差值为 MaxSentenceSilence 回推的估计量）");
            }
            else
            {
                problems.Add($"在 {stopMs}ms 停止后没有覆盖到停止点的尾段（finish-task 应回吐未成句文本）");
            }

            if (natural.Count == 0 && forced.Count == 0)
            {
                problems.Add("停止场景下没有任何单元（既无自然断句也无尾段）");
            }
        }

        Console.WriteLine();
        foreach (var note in notes)
        {
            Console.WriteLine($"[early-session] 证据：{note}");
        }

        Console.WriteLine();
        if (problems.Count == 0)
        {
            Console.WriteLine("[early-session] 结果：PASS（真实设备采集 + 真实供应商；单元/任务/截断/尾段与送帧丢弃均符合预期）");
            return 0;
        }

        Console.WriteLine($"[early-session] 结果：FAIL（{string.Join("；", problems)}）");
        return 1;
    }

    private static Options ParseArguments(string[] args)
    {
        string? wav = null;
        int? stopAt = null;
        int? silence = null;
        int? maxUtterance = null;
        Language? language = null;
        var settleSeconds = 4.0;

        for (var index = 1; index < args.Length; index++)
        {
            var argument = args[index];
            if (argument.Equals("--stop-at", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
            {
                stopAt = Math.Clamp(int.Parse(args[++index]), 500, 60000);
            }
            else if (argument.Equals("--silence", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
            {
                silence = Math.Clamp(int.Parse(args[++index]), 200, 6000);
            }
            else if (argument.Equals("--max-utterance", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
            {
                maxUtterance = Math.Clamp(int.Parse(args[++index]), 3, 30);
            }
            else if (argument.Equals("--lang", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
            {
                language = args[++index].Equals("zh", StringComparison.OrdinalIgnoreCase) ? Language.Zh : Language.En;
            }
            else if (argument.Equals("--settle", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
            {
                settleSeconds = Math.Clamp(double.Parse(args[++index]), 1, 30);
            }
            else if (!argument.StartsWith("--", StringComparison.Ordinal))
            {
                wav = argument;
            }
        }

        return new Options(wav, stopAt, silence, maxUtterance, language, settleSeconds);
    }

    private static double Percentile(IReadOnlyList<int> values, int percentile)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var ordered = values.OrderBy(value => value).ToArray();
        var index = (int)Math.Ceiling(percentile / 100.0 * ordered.Length) - 1;
        return ordered[Math.Clamp(index, 0, ordered.Length - 1)];
    }

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "（空）" : text.Length <= max ? text : text[..max] + "…";

    private sealed record Options(
        string? WavPath,
        int? StopAtMs,
        int? SilenceMs,
        int? MaxUtteranceSeconds,
        Language? Language,
        double SettleSeconds);

    /// <summary>每 1s 打印一次进度，避免刷屏又能看出单元是实时产出的。</summary>
    private sealed class ProgressPrinter(Stopwatch clock)
    {
        private int _next;

        public void Print(VoiceSession session)
        {
            if (clock.Elapsed.TotalSeconds < _next)
            {
                return;
            }

            _next = (int)clock.Elapsed.TotalSeconds + 1;
            var snapshot = session.CaptureSnapshot();
            Console.WriteLine($"[early-session] {clock.Elapsed.TotalSeconds,5:F0}s  单元 {snapshot?.CommitUnits ?? 0}"
                              + $"（强制 {snapshot?.CommitForcedTruncations ?? 0}） 任务 {snapshot?.CommitSessions ?? 0}"
                              + $"  送帧丢弃 {snapshot?.CommitDroppedFrames ?? 0}  已提交 {session.SubmittedSegments} 段"
                              + $" / 在飞 {session.PendingSegments}");
        }
    }
}
