using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using VoiceTranslator.Core.Audio;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Pipeline;
using VoiceTranslator.Core.Presentation;
using VoiceTranslator.Core.Providers;
using VoiceTranslator.Core.Providers.Aliyun;
using VoiceTranslator.Core.Providers.Stub;
using VoiceTranslator.Desktop.Audio;
using VoiceTranslator.Desktop.Session;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 连续会话取证（M2-11）：把真实采集设备、VAD 切句、段通道、三段管线、播放队列与输出设备串成一次完整会话。
/// 默认使用替身（无声、无网络）：先播 0.6 秒 440Hz 种子音，被系统混音环回采到后切段 → 替身识别/翻译 →
/// 替身合成音调播放 → 再被采集 → 回声抑制命中，因此「采集 → 切句 → 通道 → 管线 → 播放 → 再采集」闭环可自证。
/// <c>--real</c> 改用已配置的真实密钥，需要系统正在播放语音（或麦克风有人说话）才有段可处理。
/// 自测期间每秒采样内存；工作集持续增长（6 个采样窗口内基本单调上升且增幅 &gt;32MB）立即中止并判 FAIL，
/// 不硬跑完。会话停止时按 FR-501 释放设备与连接，并打印停止后的统计快照。
/// </summary>
internal static class SessionCheck
{
    private const string StubSourceText = "这是会话装配的替身原文。";
    private const string StubTranslatedText = "This is the stub translation for the session assembly.";
    private const int SeedFrames = 30; // 30 × 20ms = 0.6s
    private const long GrowthThresholdBytes = 32L * 1024 * 1024;

    public static async Task<int> RunAsync(AppConfiguration configuration, string[] args)
    {
        var (seconds, real, mute, silent, system, app, ducking, exportDirectory) = ParseArguments(args);
        var sessionConfiguration = configuration;
        if (system && app is null)
        {
            // 诊断用：强制系统混音，便于在没有麦克风输入的环境里用种子音自证整条链路（不改生产行为）。
            sessionConfiguration = sessionConfiguration with
            {
                Audio = sessionConfiguration.Audio with
                {
                    Input = sessionConfiguration.Audio.Input with { Source = AudioInputConfiguration.DefaultSource },
                },
            };
        }

        if (app is not null)
        {
            // 诊断用：强制指定应用音源（FR-106），目标进程需自己出声（可用 --play-beeps 充当）。
            sessionConfiguration = sessionConfiguration with
            {
                Audio = sessionConfiguration.Audio with
                {
                    Input = sessionConfiguration.Audio.Input with { Source = "app", App = app },
                },
            };
        }

        if (ducking is not null)
        {
            sessionConfiguration = sessionConfiguration with
            {
                Audio = sessionConfiguration.Audio with
                {
                    Output = sessionConfiguration.Audio.Output with { Ducking = ducking },
                },
            };
        }

        if (mute)
        {
            sessionConfiguration = sessionConfiguration with
            {
                Audio = sessionConfiguration.Audio with
                {
                    Output = sessionConfiguration.Audio.Output with { Mute = true },
                },
            };
        }

        if (silent)
        {
            // 不播报模式（FR-407）：跳过 TTS 与播放，只验证 ASR → 翻译 → Completed 的接线。
            sessionConfiguration = sessionConfiguration with
            {
                Audio = sessionConfiguration.Audio with
                {
                    Output = sessionConfiguration.Audio.Output with { Speak = false },
                },
            };
        }

        if (!silent)
        {
            // 默认配置已改为不播报（2026-12-18）；本自测的闭环（播放 → 环回采集 → 回声抑制）需要真实播放，
            // 因此取证时强制播报，只有 --silent 才走不播报路径。
            sessionConfiguration = sessionConfiguration with
            {
                Audio = sessionConfiguration.Audio with
                {
                    Output = sessionConfiguration.Audio.Output with { Speak = true },
                },
            };
        }

        configuration = sessionConfiguration;
        var audio = configuration.Audio;
        var echoEnabled = audio.Echo.Enabled && AudioConfigurationMapping.CanCaptureOwnPlayback(audio.Input.Source);

        Console.WriteLine($"[session] 连续会话取证：采集 → VAD → 段通道 → ASR → 翻译 → TTS → 播放 → 输出设备（{seconds}s）");
        Console.WriteLine($"[session] 模式：{(real ? "真实供应商（会联网并计费）" : "全部替身（无声、无网络）")}；"
                          + $"音源={audio.Input.Source}{(app is null ? string.Empty : $"（{app}）")}，采集缓冲 {audio.Capture.BufferSeconds}s，VAD endSilence={audio.Vad.EndSilenceMs}ms/"
                          + $"first={audio.Vad.FirstSegmentEndSilenceMs}ms/max={audio.Vad.MaxSegmentMs}ms/preRoll={audio.Vad.PreRollMs}ms");
        Console.WriteLine($"[session] 输出：volume={audio.Output.Volume}，mute={audio.Output.Mute}，speak={audio.Output.Speak}"
                          + $"{(mute ? "（--mute：诊断强制静音，播放队列照常消费）" : string.Empty)}"
                          + $"{(silent ? "（--silent：不播报模式，跳过 TTS 与播放）" : string.Empty)}"
                          + $"，待播上限 {audio.Output.BacklogMaxAudioMs}ms/段 "
                          + $"（{audio.Output.BacklogMaxSegments} 段）；原声处理={audio.Output.Ducking}"
                          + $"（作用对象={AudioOutputConfiguration.ResolveDuckTarget(audio.Input.Source, audio.Output.Speak, audio.Output.Ducking)}）；"
                          + $"回声抑制={(audio.Echo.Enabled && AudioConfigurationMapping.CanCaptureOwnPlayback(audio.Input.Source) ? "启用" : "停用")}；"
                          + $"providers.tts.concurrency={configuration.Providers.Tts.Concurrency}");

        ISpeechRecognizer recognizer;
        ITranslator translator;
        var synthesizers = new List<ISpeechSynthesizer>();
        AliyunSpeechRecognizer? realRecognizer = null;

        if (real)
        {
            var providers = configuration.Providers;
            var ttsRequired = configuration.Audio.Output.Speak;
            if (!providers.Asr.HasApiKey || !providers.Mt.HasApiKey || (ttsRequired && !providers.Tts.HasApiKey))
            {
                Console.WriteLine($"[session] 结果：FAIL - 密钥未齐备（不播报模式可不配 TTS），先执行 --verify-config 查看来源。");
                return 1;
            }

            if (!string.Equals(providers.Asr.Type, "aliyun", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"[session] 结果：FAIL - providers.asr.type={providers.Asr.Type}，当前只实现 aliyun。");
                return 1;
            }

            realRecognizer = new AliyunSpeechRecognizer(
                providers.Asr.ApiKey,
                AliyunSpeechRecognizer.DefaultModel,
                ResolveEndpoint(providers.Asr.Endpoint, AliyunSpeechRecognizer.DefaultEndpoint));
            recognizer = realRecognizer;
            translator = new AliyunTranslator(providers.Mt.ApiKey, providers.Mt.Type);
            if (configuration.Audio.Output.Speak)
            {
                for (var index = 0; index < configuration.Providers.Tts.Concurrency; index++)
                {
                    synthesizers.Add(new AliyunSpeechSynthesizer(
                        providers.Tts.ApiKey,
                        providers.Tts.Type,
                        providers.Tts.Voice,
                        providers.Tts.Speed));
                }
            }

            Console.WriteLine($"[session] 真实模式：请让系统正在播放语音（系统混音）或对着麦克风说话，否则不会产生段"
                              + $"{(configuration.Audio.Output.Speak ? string.Empty : "；不播报模式不会创建 TTS 客户端")}。");
        }
        else
        {
            recognizer = new StubSpeechRecognizer(StubSourceText);
            translator = new StubTranslator(StubTranslatedText);
            if (configuration.Audio.Output.Speak)
            {
                for (var index = 0; index < configuration.Providers.Tts.Concurrency; index++)
                {
                    synthesizers.Add(new ToneSynthesizer());
                }
            }
        }

        // 墙钟开始时刻只用于 JSONL 的 startedAt（与日志/记录文件对齐），不参与任何延迟计算。
        var startedAt = DateTimeOffset.Now;
        var session = new VoiceSession(configuration, recognizer, translator, synthesizers);

        var stopped = false;
        var samples = new List<MemorySample>();
        var memoryRunaway = false;

        try
        {
            session.Start();
            Console.WriteLine($"[session] 采集设备：{session.CaptureDevice}");
            Console.WriteLine($"[session] 输出设备：{session.OutputDevice}（{session.OutputFormat}；"
                              + "audio.output.device 的显式选择尚未实现，当前跟随系统默认设备）");

            if (!real && app is null)
            {
                // 种子音只在会话外播一次：被环回采集后切出第一段，闭环由此启动（不构成识别准确率证据）。
                await PlaySeedAsync();
                Console.WriteLine($"[session] 已播 {SeedFrames * 20}ms / 440Hz 种子音，等待 VAD 切段与闭环回声");
            }
            else if (!real)
            {
                Console.WriteLine($"[session] 指定应用音源：种子音由本进程播放，目标进程 {app} 不会采到它；"
                                  + "请让目标进程自己出声（例如另开一个 --play-beeps 进程并把它作为 --app 目标）。");
            }

            memoryRunaway = !await MonitorAsync(session, seconds, samples);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[session] 结果：FAIL - {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
        finally
        {
            await session.StopAsync();
            stopped = true;
        }

        var snapshot = session.FinalSnapshot;
        if (snapshot is null)
        {
            Console.WriteLine($"[session] 结果：FAIL - 会话停止后没有统计快照（已停止={stopped}）。");
            return 1;
        }

        Report(snapshot, samples, real, realRecognizer, synthesizers);

        if (exportDirectory is not null && !TryExportLatencyJsonl(configuration, snapshot, startedAt, exportDirectory))
        {
            Console.WriteLine("[session] 结果：FAIL - JSONL 延迟导出失败（见上方原因）。");
            return 1;
        }

        return Check(snapshot, real, echoEnabled, silent, memoryRunaway) ? 0 : 1;
    }

    /// <summary>每秒采样一次内存与进度；返回 false 表示内存持续增长、已中止自测。</summary>
    private static async Task<bool> MonitorAsync(VoiceSession session, int seconds, List<MemorySample> samples)
    {
        var process = Process.GetCurrentProcess();
        var watch = Stopwatch.StartNew();

        while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            await Task.Delay(1000);
            process.Refresh();

            var sample = new MemorySample(watch.Elapsed.TotalSeconds, process.WorkingSet64, GC.GetTotalMemory(false));
            samples.Add(sample);
            Console.WriteLine($"[session] {sample.Seconds,5:F0}s  工作集 {sample.WorkingSet / 1048576.0,7:F1}MB  "
                              + $"托管 {sample.Managed / 1048576.0,7:F1}MB  已提交 {session.SubmittedSegments} 段 / 在飞 {session.PendingSegments}");

            if (IsGrowing(samples))
            {
                Console.WriteLine("[session] 内存持续增长：立即中止自测，不硬跑完（详见下方采样与结论）。");
                return false;
            }
        }

        return true;
    }

    /// <summary>6 个采样窗口内至少 5 次上升且总增幅超过阈值，判为持续增长（容忍一次 GC 回落）。</summary>
    private static bool IsGrowing(List<MemorySample> samples)
    {
        const int window = 6;
        if (samples.Count < window)
        {
            return false;
        }

        var start = samples.Count - window;
        var increases = 0;
        for (var index = start + 1; index < samples.Count; index++)
        {
            if (samples[index].WorkingSet > samples[index - 1].WorkingSet)
            {
                increases++;
            }
        }

        return increases >= window - 1
               && samples[^1].WorkingSet - samples[start].WorkingSet > GrowthThresholdBytes;
    }

    private static void Report(
        VoiceSessionSnapshot snapshot,
        List<MemorySample> samples,
        bool real,
        AliyunSpeechRecognizer? realRecognizer,
        IReadOnlyList<ISpeechSynthesizer> synthesizers)
    {
        Console.WriteLine();
        Console.WriteLine($"[session] 会话时长：{snapshot.Elapsed.TotalSeconds:F1}s；模式：{(real ? "真实供应商" : "替身")}；音源：{snapshot.InputSource}");
        Console.WriteLine($"[session] 采集：回调 {snapshot.CaptureCallbacks}，设备字节 {snapshot.CaptureDeviceBytes}，"
                          + $"环形缓冲丢弃 {snapshot.CaptureDroppedBytes} 字节（{snapshot.CaptureDevice}）");
        Console.WriteLine($"[session] 切句：取出 {snapshot.FramesPumped} 帧（20ms/帧），切出 {snapshot.SegmentsIngested} 段；"
                          + $"通道容量 4 段、挤出 {snapshot.ChannelEvicted} 段、停止时残留 {snapshot.ChannelPending} 段");

        if (snapshot.Vad is { } vad)
        {
            Console.WriteLine($"[session] VAD：帧 {vad.FramesProcessed}，产出 {vad.EmittedSegments}，过短丢弃 {vad.ShortSegmentDrops}，"
                              + $"强制切分 {vad.ForcedCuts}，静音门限进入 {vad.SilenceGateEpisodes} 次（累计 {vad.SilenceGateDuration.TotalSeconds:F2}s）");
        }

        foreach (var evicted in snapshot.RecentEvicted)
        {
            Console.WriteLine($"[session] 通道挤出：{evicted.Id} → {evicted.State}（{evicted.DropReason}）");
        }

        Console.WriteLine();
        Console.WriteLine($"[session] 管线：提交 {snapshot.SubmittedSegments} 段，停止时通道内未提交丢弃 {snapshot.UnsubmittedDropped} 段；"
                          + $"积压丢弃 {snapshot.BacklogDrops}（FR-404），阶段暂停丢弃 {snapshot.StagePausedDrops}，熔断触发 {snapshot.CircuitBreakerTrips}");
        Console.WriteLine($"[session] 回声抑制：命中 {snapshot.EchoSuppressedCount} 段"
                          + (snapshot.EchoSuppressedByStrategy.Count == 0
                              ? string.Empty
                              : "（" + string.Join("；", snapshot.EchoSuppressedByStrategy.Select(pair => $"{pair.Key}={pair.Value}")) + "）"));
        Console.WriteLine($"[session] 停止收尾（Q-14）：开口段 {snapshot.StopOpenSegment.TotalSeconds:F2}s"
                          + (snapshot.StopOpenSegment > TimeSpan.Zero
                              ? snapshot.StopOpenSegmentFlushed ? "（已补成段）" : "（过短未成段）"
                              : string.Empty)
                          + $"；宽限 {snapshot.StopGraceElapsed.TotalSeconds:F2}s / 上限 {snapshot.StopGrace.TotalSeconds:F1}s；"
                          + $"因停止丢弃 {snapshot.StoppedDrops} 段（其中通道内未提交 {snapshot.UnsubmittedDropped} 段）");

        var latencies = SessionLatencyExport.ProjectSegments(snapshot.Segments);
        ReportLatency(SessionLatencyExport.Summarize(latencies, (int)snapshot.SubmittedSegments));

        if (realRecognizer is not null)
        {
            var ttsConnections = synthesizers.OfType<AliyunSpeechSynthesizer>().Sum(client => client.ConnectionCount);
            Console.WriteLine($"[session] 供应商连接：ASR 建连 {realRecognizer.ConnectionCount} 次，TTS 建连 {ttsConnections} 次；"
                              + "停止时客户端 DisposeAsync 已完成（释放路径已执行，未从对端观测关闭）");
        }

        foreach (var segment in snapshot.Segments)
        {
            var drop = segment.DropReason is { } reason ? $"（{reason}：{segment.DropDetail}）" : string.Empty;
            var latency = segment.Latency is { } value ? $"{value.TotalMilliseconds:F0}ms" : "无（未送入设备）";
            var text = segment.SourceText is { } source ? $"原文「{Truncate(source, 40)}」" : "无原文";
            var translation = segment.TranslatedText is { } translated ? $"；译文「{Truncate(translated, 40)}」" : string.Empty;
            Console.WriteLine($"[session] {segment.Id}：{segment.State}{drop}；"
                              + $"Pcm {segment.PcmStart.TotalSeconds:F2}～{segment.PcmEnd.TotalSeconds:F2}s；SL {latency}；{text}{translation}");
        }

        if (snapshot.Segments.Count == 0)
        {
            Console.WriteLine("[session] 段清单：无（未切出任何段）");
        }

        Console.WriteLine();
        Console.WriteLine($"[session] 播放：写入设备 {snapshot.FramesWritten} 帧（20ms/帧），欠载补静音 {snapshot.Underruns} 次（FR-405）；"
                          + $"停止后输出设备已释放={snapshot.OutputReleased}，空闲释放后重建 {snapshot.PlayerReopenCount} 次");

        if (samples.Count > 0)
        {
            var first = samples[0];
            var last = samples[^1];
            var peak = samples.Max(sample => sample.WorkingSet);
            Console.WriteLine($"[session] 内存：工作集首 {first.WorkingSet / 1048576.0:F1}MB → 末 {last.WorkingSet / 1048576.0:F1}MB，"
                              + $"峰值 {peak / 1048576.0:F1}MB，托管 首 {first.Managed / 1048576.0:F1}MB → 末 {last.Managed / 1048576.0:F1}MB；"
                              + $"采样 {samples.Count} 次");
        }
    }

    /// <summary>
    /// 延迟取证摘要（FR-702）：SL/CF/TL 段级指标、TTFTA 会话级指标与各阶段耗时，
    /// 样本不足时只报 n 不报分位（不得把不足写成达标或未达标）。
    /// </summary>
    private static void ReportLatency(LatencySummary summary)
    {
        Console.WriteLine();
        Console.WriteLine("[session] 延迟口径：SL/TL 的起点 PcmEnd 是服务端断句回推的估计值（系统性偏小）；"
                          + "CF 两端都是本地单调打点；TTFTA 每会话 1 个样本（首个真正出声的段）");
        PrintMetric("SL(估计)", SessionLatencyExport.KeySl, summary.Sl, summary.Verdict);
        PrintMetric("CF(送翻→首帧)", SessionLatencyExport.KeyCf, summary.Cf, summary.Verdict);
        PrintMetric("TL(估计)", SessionLatencyExport.KeyTl, summary.Tl, summary.Verdict);

        Console.WriteLine(summary.Ttfta.N == 0
            ? $"[session] {SessionLatencyExport.KeyTtfta}：样本不足（n=0，本次会话没有段送入输出设备；判定 {summary.Verdict[SessionLatencyExport.KeyTtfta]}）"
            : $"[session] {SessionLatencyExport.KeyTtfta}：{summary.Ttfta.Ms}ms（段 {summary.Ttfta.SegmentId}，n=1；"
              + $"充分度 {summary.Sufficiency[SessionLatencyExport.KeyTtfta]}，判定 {summary.Verdict[SessionLatencyExport.KeyTtfta]}）");

        Console.WriteLine("[session] 阶段耗时（毫秒）："
                          + $"{SessionLatencyExport.KeyMt} {DescribeStage(summary.Mt)}；"
                          + $"{SessionLatencyExport.KeyTtsFirstPacket} {DescribeStage(summary.TtsFirstPacket)}；"
                          + $"{SessionLatencyExport.KeyPlayStart} {DescribeStage(summary.PlayStart)}；"
                          + $"{SessionLatencyExport.KeyAsrFinalize} {DescribeStage(summary.AsrFinalize)}");

        var coverage = summary.SampleCoverage;
        Console.WriteLine("[session] 入样覆盖率（入样/提交）："
                          + string.Join(
                              "，",
                              SessionLatencyExport.SegmentMetricKeys.Select(key =>
                                  $"{key} {coverage[key].Sample}/{coverage[key].Submitted}"
                                  + (coverage[key].Ratio is { } ratio ? $"（{ratio:P1}）" : "（提交段为 0，比例无定义）")))
                          + $"；丢弃分布 {DescribeDropBreakdown(summary.DropBreakdown)}；"
                          + $"门槛 {summary.ThresholdProfile.Id}");
        if (coverage[SessionLatencyExport.KeySl].Ratio is < 0.9)
        {
            // E-4：覆盖率 <90% 时任何 P50/P95 不得单独引用，必须并列丢弃原因分布（D-19 硬规则）。
            Console.WriteLine("[session] 注意：SL 入样覆盖率低于 90%，引用分位时必须并列上面的丢弃原因分布。");
        }
    }

    private static void PrintMetric(
        string title,
        string key,
        LatencyMetricSummary metric,
        IReadOnlyDictionary<string, string> verdict)
    {
        if (metric.N < SessionLatencyExport.DescriptiveSampleCount)
        {
            Console.WriteLine($"[session] {title}：样本不足（n={metric.N}），不作判定（{verdict[key]}）");
            return;
        }

        Console.WriteLine($"[session] {title}：P50 {metric.P50Ms}ms / P95 {metric.P95Ms}ms"
                          + $"（n={metric.N}，min {metric.MinMs}ms，max {metric.MaxMs}ms，>4s {metric.Over4s} 段；"
                          + $"判定 {verdict[key]}）");
    }

    private static string DescribeStage(LatencyStageSummary stage) =>
        stage.N == 0 ? "无样本" : $"n={stage.N} P50 {stage.P50Ms}ms / P95 {stage.P95Ms}ms";

    private static string DescribeDropBreakdown(IReadOnlyDictionary<string, int> breakdown) =>
        breakdown.Count == 0
            ? "无"
            : string.Join("，", breakdown.Select(pair => $"{pair.Key}={pair.Value}"));

    /// <summary>诊断入口的 <c>--export</c>：把同一份 JSONL 写进指定目录（不写 TSV、不落别的文件）。</summary>
    private static bool TryExportLatencyJsonl(
        AppConfiguration configuration,
        VoiceSessionSnapshot snapshot,
        DateTimeOffset startedAt,
        string directory)
    {
        try
        {
            var metadata = SessionLatencyExport.CreateMetadata(
                configuration,
                snapshot.SessionId,
                startedAt,
                snapshot.InputSource,
                snapshot.CaptureDevice);
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, SessionLatencyExport.FileNameFor(snapshot.SessionId));
            File.WriteAllText(
                path,
                SessionLatencyExport.BuildJsonl(metadata, snapshot.Segments, (int)snapshot.SubmittedSegments),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            Console.WriteLine($"[session] JSONL 已导出：{path}");
            return true;
        }
        catch (Exception ex) when (ex is IOException
                                       or UnauthorizedAccessException
                                       or ArgumentException
                                       or NotSupportedException)
        {
            Console.WriteLine($"[session] JSONL 导出失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    private static bool Check(
        VoiceSessionSnapshot snapshot,
        bool real,
        bool echoEnabled,
        bool silent,
        bool memoryRunaway)
    {
        var problems = new List<string>();

        if (snapshot.Failure is { } failure)
        {
            problems.Add($"会话线程异常 {failure.GetType().Name}: {failure.Message}");
        }

        if (!snapshot.OutputReleased)
        {
            problems.Add("停止后输出设备未释放");
        }

        if (snapshot.CaptureCallbacks == 0 || snapshot.CaptureDeviceBytes == 0)
        {
            problems.Add("采集回调为 0（设备被独占、远程会话无音频设备或系统静音时环回停止回调）");
        }

        if (snapshot.ChannelPending != 0)
        {
            problems.Add($"停止时段通道仍有 {snapshot.ChannelPending} 段未清理");
        }

        if (snapshot.Segments.Any(segment => !Segment.IsTerminal(segment.State)))
        {
            problems.Add("存在未到终态的段");
        }

        if (snapshot.SegmentsIngested == 0)
        {
            problems.Add(real ? "未切出任何段（真实模式需要有声音输入）" : "未切出任何段（闭环未启动）");
        }

        if (snapshot.SubmittedSegments == 0)
        {
            problems.Add("没有任何段提交到管线");
        }

        if (snapshot.Segments.Any(segment => segment.State == SegmentState.Completed) == false)
        {
            problems.Add("没有任何段播完");
        }

        if (!silent && snapshot.FramesWritten == 0)
        {
            problems.Add("没有音频帧写入输出设备");
        }

        if (!silent && !real && echoEnabled && snapshot.EchoSuppressedCount == 0)
        {
            problems.Add("替身闭环未触发回声抑制（播放的译文未被环回采集/识别，或阈值不匹配）");
        }

        if (memoryRunaway)
        {
            problems.Add("内存持续增长，自测已中止");
        }

        Console.WriteLine();
        if (problems.Count == 0)
        {
            Console.WriteLine("[session] 结果：PASS（连续会话：采集 → 切句 → 段通道 → 三段管线 → 播放 → 再采集；停止后设备与连接已释放）");
            return true;
        }

        Console.WriteLine($"[session] 结果：FAIL（{string.Join("；", problems)}）");
        return false;
    }

    private static (int Seconds, bool Real, bool Mute, bool Silent, bool System, string? App, string? Ducking, string? Export)
        ParseArguments(string[] args)
    {
        var seconds = 10;
        var real = false;
        var mute = false;
        var silent = false;
        var system = false;
        string? app = null;
        string? ducking = null;
        string? export = null;

        for (var index = 1; index < args.Length; index++)
        {
            var argument = args[index];
            if (argument.Equals("--real", StringComparison.OrdinalIgnoreCase))
            {
                real = true;
            }
            else if (argument.Equals("--mute", StringComparison.OrdinalIgnoreCase))
            {
                // 诊断用：静音输出但照常写设备、照常消费播放队列，用于把播放负载压满（FR-404）。
                mute = true;
            }
            else if (argument.Equals("--silent", StringComparison.OrdinalIgnoreCase))
            {
                // 诊断用：不播报模式（FR-407），跳过 TTS 与播放。
                silent = true;
            }
            else if (argument.Equals("--system", StringComparison.OrdinalIgnoreCase))
            {
                // 诊断用：强制系统混音音源（覆盖 audio.input.source），用于日志链路取证。
                system = true;
            }
            else if (argument.Equals("--app", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
            {
                // 诊断用：强制指定应用音源（FR-106），目标进程由 --play-beeps 等入口充当。
                app = args[++index];
            }
            else if (argument.Equals("--export", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
            {
                // FR-702：把本次会话的逐段 JSONL 写进该目录，供独立复算；不给则只打印摘要。
                export = args[++index];
            }
            else if (argument.Equals("--ducking", StringComparison.OrdinalIgnoreCase) && index + 1 < args.Length)
            {
                // 诊断用：覆盖 audio.output.ducking（off / duck / mute），取证原声处理的作用对象。
                ducking = args[++index];
            }
            else if (!argument.StartsWith("--", StringComparison.Ordinal) && int.TryParse(argument, out var value))
            {
                // 上限放到 30 分钟：真实语音长会话（边播边说的回声叠加、积压与内存趋势）需要跑完整段音频。
                seconds = Math.Clamp(value, 5, 1800);
            }
        }

        return (seconds, real, mute, silent, system, app, ducking, export);
    }

    private static Uri ResolveEndpoint(string endpoint, Uri fallback) =>
        string.IsNullOrWhiteSpace(endpoint) ? fallback : new Uri(endpoint);

    private static string Truncate(string? text, int max) =>
        string.IsNullOrEmpty(text) ? "（空）" : text.Length <= max ? text : text[..max] + "…";

    /// <summary>会话外播一次种子音：让它被环回采集，闭环由此启动。</summary>
    private static async Task PlaySeedAsync()
    {
        using var player = new WasapiPcmPlayer();
        player.Enqueue(CreateTone(SeedFrames));

        var deadline = Stopwatch.StartNew();
        while (!player.IsDrained && deadline.Elapsed < TimeSpan.FromSeconds(3))
        {
            await Task.Delay(50);
        }

        await Task.Delay(200); // 等设备把最后一块缓冲播完
    }

    private static byte[] CreateTone(int frames)
    {
        var buffer = new byte[frames * PlaybackQueue.DefaultFrameBytes];
        var samplesPerFrame = PlaybackQueue.DefaultFrameBytes / 2;
        for (var index = 0; index < frames * samplesPerFrame; index++)
        {
            var value = Math.Sin(2 * Math.PI * 440 * index / PcmFormat.Speech16kMono.SampleRate) * 0.25;
            BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(index * 2), (short)(value * short.MaxValue));
        }

        return buffer;
    }

    private readonly record struct MemorySample(double Seconds, long WorkingSet, long Managed);

    /// <summary>替身合成：0.6 秒 440Hz 正弦（16kHz / 单声道 / 16bit），能被系统混音环回采到。</summary>
    private sealed class ToneSynthesizer : ISpeechSynthesizer
    {
        private readonly byte[] _audio = CreateTone(SeedFrames);

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeAsync(
            string text,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var frame = 0; frame < SeedFrames; frame++)
            {
                await Task.Delay(5, cancellationToken);
                yield return _audio.AsMemory(frame * PlaybackQueue.DefaultFrameBytes, PlaybackQueue.DefaultFrameBytes);
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
