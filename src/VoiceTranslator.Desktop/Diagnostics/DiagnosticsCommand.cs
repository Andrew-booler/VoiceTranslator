namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>M0 诊断入口：不启动 UI，只验证本机音频与供应商网络可达性。</summary>
internal static class DiagnosticsCommand
{
    public static int Run(string[] args)
    {
        return args[0].ToLowerInvariant() switch
        {
            "--verify-loopback" => LoopbackCheck.Run(ParseSeconds(args)),
            "--verify-providers" => ProviderConnectivityCheck.RunAsync().GetAwaiter().GetResult(),
            "--verify-all" => RunAll(args),
            _ => Usage(),
        };
    }

    private static int RunAll(string[] args)
    {
        var seconds = ParseSeconds(args);
        var loopback = LoopbackCheck.Run(seconds);
        Console.WriteLine();
        var providers = ProviderConnectivityCheck.RunAsync().GetAwaiter().GetResult();
        return loopback == 0 && providers == 0 ? 0 : 1;
    }

    private static int ParseSeconds(string[] args)
        => args.Length > 1 && int.TryParse(args[1], out var seconds)
            ? Math.Clamp(seconds, 2, 30)
            : 5;

    private static int Usage()
    {
        Console.WriteLine("用法：");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-loopback [秒数]   验证 WASAPI 环回采集（默认 5 秒）");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-providers        验证 ASR / 翻译 / TTS 端点可达性");
        Console.WriteLine("  VoiceTranslator.Desktop --verify-all [秒数]       依次执行以上两项");
        Console.WriteLine();
        Console.WriteLine("不带参数时启动 Avalonia 主窗口。");
        return 2;
    }
}
