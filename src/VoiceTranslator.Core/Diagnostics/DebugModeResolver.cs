namespace VoiceTranslator.Core.Diagnostics;

/// <summary>debug 开关的来源，写进启动日志便于复现（用户反馈时一眼看出是谁打开的）。</summary>
public enum DebugModeSource
{
    Configuration,
    EnvironmentVariable,
    CommandLine,
}

public sealed record DebugModeSetting(bool Enabled, DebugModeSource Source)
{
    public string ToDisplayName() => Source switch
    {
        DebugModeSource.CommandLine => "命令行 --debug",
        DebugModeSource.EnvironmentVariable => $"环境变量 {DebugModeResolver.EnvironmentVariable}",
        _ => "用户/基础配置 diagnostics.debug",
    };
}

/// <summary>
/// debug 模式解析（需求：持久化配置可读，命令行与环境变量可覆盖，便于打不开界面时取证）。
/// 优先级：命令行 <c>--debug</c> / <c>--no-debug</c>（后写生效） &gt; 环境变量 <c>VT_DEBUG</c> &gt; 配置项 <c>diagnostics.debug</c>。
/// </summary>
public static class DebugModeResolver
{
    public const string EnableSwitch = "--debug";
    public const string DisableSwitch = "--no-debug";
    public const string EnvironmentVariable = "VT_DEBUG";

    public static DebugModeSetting Resolve(
        bool configurationValue,
        IReadOnlyList<string>? args = null,
        Func<string, string?>? readEnvironmentVariable = null)
    {
        bool? commandLine = null;
        if (args is not null)
        {
            foreach (var argument in args)
            {
                if (IsDisableSwitch(argument))
                {
                    commandLine = false;
                }
                else if (IsEnableSwitch(argument))
                {
                    commandLine = true;
                }
            }
        }

        if (commandLine is { } fromCommandLine)
        {
            return new DebugModeSetting(fromCommandLine, DebugModeSource.CommandLine);
        }

        var environment = (readEnvironmentVariable ?? Environment.GetEnvironmentVariable)(EnvironmentVariable);
        if (ParseSwitch(environment) is { } fromEnvironment)
        {
            return new DebugModeSetting(fromEnvironment, DebugModeSource.EnvironmentVariable);
        }

        return new DebugModeSetting(configurationValue, DebugModeSource.Configuration);
    }

    public static bool IsEnableSwitch(string? argument) =>
        string.Equals(argument, EnableSwitch, StringComparison.OrdinalIgnoreCase);

    public static bool IsDisableSwitch(string? argument) =>
        string.Equals(argument, DisableSwitch, StringComparison.OrdinalIgnoreCase);

    /// <summary>命令行开关不属于任何诊断子命令的参数，分发前要剔除，否则会被当成 WAV 路径等位置参数。</summary>
    public static bool IsSwitch(string? argument) => IsEnableSwitch(argument) || IsDisableSwitch(argument);

    private static bool? ParseSwitch(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "yes" or "on" => true,
        "0" or "false" or "no" or "off" => false,
        _ => null,
    };
}
