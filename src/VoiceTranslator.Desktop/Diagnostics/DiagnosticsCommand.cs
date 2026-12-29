using VoiceTranslator.Core.Configuration;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>M0 诊断入口：不启动 UI，只验证本机配置、音频与供应商网络可达性。</summary>
internal static class DiagnosticsCommand
{
    public static int Run(string[] args, ConfigurationLoadResult configuration)
    {
        return args[0].ToLowerInvariant() switch
        {
            "--verify-config" => ConfigCheck.Run(configuration),
            "--verify-live" => LiveProbe.RunAsync(configuration.Configuration).GetAwaiter().GetResult(),
            "--verify-e2e" => E2eCheck.RunAsync(configuration.Configuration, args).GetAwaiter().GetResult(),
            "--verify-asr-timeline" => AsrTimelineCheck.RunAsync(configuration.Configuration).GetAwaiter().GetResult(),
            "--verify-early-commit" => EarlyCommitProbe.RunAsync(configuration.Configuration).GetAwaiter().GetResult(),
            "--verify-early-threshold" => EarlyThresholdProbe.RunAsync(configuration.Configuration, args).GetAwaiter().GetResult(),
            "--verify-early-commit-session" => EarlyCommitSessionCheck.RunAsync(configuration.Configuration, args).GetAwaiter().GetResult(),
            "--verify-provider-timing" => ProviderTimingCheck.RunAsync(configuration.Configuration).GetAwaiter().GetResult(),
            "--verify-loopback" => LoopbackCheck.Run(ParseSeconds(args)),
            "--verify-mute" => MuteProbe.RunAsync(ParseSeconds(args)).GetAwaiter().GetResult(),
            "--verify-capture" => CaptureCheck.Run(args),
            "--verify-duck" => DuckCheck.Run(args),
            "--play-beeps" => PlayBeepsCheck.Run(args),
            "--verify-pan" => PanCheck.Run(args),
            "--eval-mt" => MtQualityCheck.RunAsync(configuration.Configuration, args).GetAwaiter().GetResult(),
            "--verify-vad" => VadCheck.Run(args, configuration.Configuration.Audio.Vad.ToVadOptions()),
            "--verify-pipeline" => PipelineCheck.RunAsync(configuration.Configuration.Providers.Tts).GetAwaiter().GetResult(),
            "--verify-echo" => EchoCheck.RunAsync(configuration.Configuration.Audio.Echo).GetAwaiter().GetResult(),
            "--verify-circuit" => CircuitCheck.RunAsync().GetAwaiter().GetResult(),
            "--verify-playback" => PlaybackCheck.RunAsync(configuration.Configuration.Audio.Output).GetAwaiter().GetResult(),
            "--verify-session" => SessionCheck.RunAsync(configuration.Configuration, args).GetAwaiter().GetResult(),
            "--verify-eval" => EvalCheck.RunAsync(configuration.Configuration, args).GetAwaiter().GetResult(),
            "--verify-providers" => ProviderConnectivityCheck.RunAsync(configuration.Configuration).GetAwaiter().GetResult(),
            "--verify-all" => RunAll(args, configuration),
            _ => Usage(),
        };
    }

    private static int RunAll(string[] args, ConfigurationLoadResult configuration)
    {
        var seconds = ParseSeconds(args);
        var config = ConfigCheck.Run(configuration);
        Console.WriteLine();
        var loopback = LoopbackCheck.Run(seconds);
        Console.WriteLine();
        var providers = ProviderConnectivityCheck.RunAsync(configuration.Configuration).GetAwaiter().GetResult();
        return config == 0 && loopback == 0 && providers == 0 ? 0 : 1;
    }

    private static int ParseSeconds(string[] args)
        => args.Length > 1 && int.TryParse(args[1], out var seconds)
            ? Math.Clamp(seconds, 2, 30)
            : 5;

    private static int Usage()
    {
        Console.WriteLine("用法：");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-config          检查配置解析结果与密钥来源");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-live            用已配置密钥做最小真实调用（翻译/合成/识别）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-e2e [wav] [zh|en] [--segments N] 单段/多段闭环：识别→翻译→合成→播放（会真实调用并出声）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-asr-timeline     ASR 终结延迟归因：多条件对比 sentence_end 与 task-finished 时刻");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-provider-timing  翻译/合成计时口径复核：冷热连接、首帧、本地入队拆分");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-early-commit     多句连续语音的 sentence_end 提前量（提前送翻前置实验，真实调用）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-early-threshold [--samples N] [--pause ms] [--thresholds 300,400,500]  断句阈值对比：切句率、终结滞后与分段/整段 chrF（真实调用）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-early-commit-session [wav] [--stop-at ms] [--silence ms] [--max-utterance s] [--settle s]  提前送翻真实会话：语料播放+环回采集，验同连接连续任务、10s 截断与停止尾段（真实调用）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-loopback [秒数]   验证 WASAPI 环回采集（默认 5 秒）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-mute [秒数]      临时静音默认输出端点并采集，确认静音时是否仍能产生字幕（默认 5 秒）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-capture [秒数] [--mic] [--app 进程名|pid|self] [--tone] 验证采集→下混/重采样→环形缓冲（默认系统混音 5 秒；--tone 在指定应用模式下播本应用提示音，验证进程隔离）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-duck [duck|mute] [--app 进程名|pid]  验证播报时原声处理：按音频会话压低/静音、排除本应用、退出后写回（会短暂改变目标应用音量）");
        Console.WriteLine("  VoiceTranslator.Desktop --play-beeps [秒数]      在另一个进程里循环播放提示音，充当「指定应用」取证的目标应用（会出声）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-pan [left|right] 验证播报声道偏置：播 1.5s 正弦音并用环回采集比较左右声道能量");
        Console.WriteLine("  VoiceTranslator.Desktop --eval-mt [对数] [--corpus 目录] [--long]  FLEURS 中英参照互译评测（chrF/编辑相似度 + TSV 明细）；--long 检查长句截断");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-vad [wav]       验证 VAD 切句与静音门限（默认合成信号）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-pipeline       验证三段并行管线与播放队列（全替身，无声无网络）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-echo           验证回声抑制接入管线与按方案计数（全替身，无声无网络）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-circuit        验证阶段熔断：连续失败暂停、暂停期丢弃与恢复（全替身，无声无网络）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-playback       验证播放队列 → WASAPI 默认输出设备（0.5 秒正弦，会出声）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-session [秒数] [--real] [--mute] [--silent] [--system] [--app 进程名|pid] [--ducking off|duck|mute] [--export 目录]  连续会话：采集→VAD→段通道→三段管线→播放（默认替身，会出声；--real 用真实密钥；--mute 诊断静音；--silent 不播报，跳过 TTS 与播放；--system 强制系统混音音源；--app 强制指定应用音源；--export 把逐段 JSONL 延迟取证文件写进该目录）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-eval [清单] [--limit N] [--per-lang N] [--no-echo]  冻结清单实机评测：CER/WER、SL/TTFTA、丢弃与回声误抑（真实调用、会计费、不出声）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-providers        验证 ASR / 翻译 / TTS 端点可达性");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-all [秒数]       依次执行以上三项");
        Console.WriteLine();
        Console.WriteLine("不带参数时启动 Avalonia 主窗口。");
        Console.WriteLine("任何入口都可加 --debug（或 --no-debug）覆盖 debug 模式；也支持环境变量 VT_DEBUG=1 与配置键 diagnostics.debug。");
        Console.WriteLine("debug 模式会在软件目录 logs\\ 下生成滚动日志（不可写时回退 %LOCALAPPDATA%\\VoiceTranslator\\logs）。");
        return 2;
    }
}
