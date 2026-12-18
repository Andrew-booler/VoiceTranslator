using System.Reflection;
using System.Runtime.InteropServices;
using VoiceTranslator.Core.Configuration;
using VoiceTranslator.Core.Diagnostics;

namespace VoiceTranslator.Desktop.Diagnostics;

/// <summary>
/// 运行时日志的启动装配（FR-701）：解析 debug 开关、选定日志目录、用当前配置的密钥构造脱敏器，
/// 并把「启动上下文 + 配置来源」写成日志头的头几行。开关关闭时不做任何初始化，后续日志调用都是空操作。
/// </summary>
internal static class RuntimeLogSetup
{
    /// <summary>返回是否真正启用了日志（便于调用方提示用户去哪儿找文件）。</summary>
    public static bool TryStart(ConfigurationLoadResult configuration, IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var setting = DebugModeResolver.Resolve(configuration.Configuration.Diagnostics.Debug, args);
        if (!setting.Enabled)
        {
            return false;
        }

        var (directory, fellBack) = LogDirectoryResolver.Resolve(
            AppContext.BaseDirectory,
            LogDirectoryResolver.DefaultFallbackDirectory);

        if (directory is null)
        {
            Console.Error.WriteLine("[log] 软件目录与用户目录都不可写，本次不生成日志。");
            return false;
        }

        var providers = configuration.Configuration.Providers;
        var options = new RuntimeLogOptions
        {
            Directory = directory,
            Secrets = new[] { providers.Asr.ApiKey, providers.Mt.ApiKey, providers.Tts.ApiKey },
        };

        try
        {
            RuntimeLog.Initialize(options);
        }
        catch (Exception ex)
        {
            // 日志启不来不能阻止程序启动：退回「无日志」继续运行，只在控制台提示。
            Console.Error.WriteLine($"[log] 日志初始化失败，本次不写日志：{ex.GetType().Name}: {ex.Message}");
            return false;
        }

        LogStartup(configuration, args, setting, fellBack);
        return true;
    }

    private static void LogStartup(
        ConfigurationLoadResult configuration,
        IReadOnlyList<string> args,
        DebugModeSetting setting,
        bool fellBack)
    {
        var version = typeof(RuntimeLogSetup).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(RuntimeLogSetup).Assembly.GetName().Version?.ToString()
            ?? "未知";

        RuntimeLog.Info(
            LogArea.Startup,
            $"启动：版本 {version}；进程 {Environment.ProcessId}；{RuntimeInformation.OSDescription}；"
            + $"{RuntimeInformation.ProcessArchitecture}；目录 {AppContext.BaseDirectory}");
        RuntimeLog.Info(
            LogArea.Startup,
            $"debug 模式：启用（来源：{setting.ToDisplayName()}）；日志目录：{RuntimeLog.LogDirectory}"
            + (fellBack ? "（软件目录不可写，已回退到用户目录）" : "（软件所在目录）"));
        RuntimeLog.Info(
            LogArea.Startup,
            "日志滚动：runtime.log 单文件 2MiB、保留 3 份归档；errors.log 单文件 1MiB、保留 1 份归档；总量上限 10MiB。");
        RuntimeLog.Info(
            LogArea.Startup,
            args.Count == 0
                ? "命令行：无参数（启动界面）"
                : "命令行：" + string.Join(' ', args));

        foreach (var line in ConfigurationLogText.DescribeLoad(configuration))
        {
            RuntimeLog.Info(LogArea.Configuration, line);
        }

        foreach (var line in ConfigurationLogText.Describe(configuration.Configuration))
        {
            RuntimeLog.Info(LogArea.Configuration, line);
        }

        foreach (var warning in configuration.Warnings)
        {
            RuntimeLog.Warn(LogArea.Configuration, $"配置告警出现 [{warning.Id}]：{warning.DisplayText}");
        }
    }
}
