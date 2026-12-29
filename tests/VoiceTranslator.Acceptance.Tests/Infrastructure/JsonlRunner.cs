using System.Diagnostics;
using System.Text.Json.Nodes;

namespace VoiceTranslator.Acceptance.Tests.Infrastructure;

internal sealed record JsonlRunResult(int ExitCode, string Stdout, string Stderr, JsonNode? Report)
{
    public IReadOnlyList<string> ErrorCodes =>
        Report?["errors"] is JsonArray errors
            ? errors.Select(item => item?["code"]?.GetValue<string>() ?? string.Empty).ToArray()
            : Array.Empty<string>();

    public string ErrorSummary =>
        Report?["errors"] is JsonArray errors
            ? string.Join(" | ", errors.Select(item => $"{item?["code"]}: {item?["message"]}"))
            : Stdout + Stderr;

    public void AssertPass(string because)
    {
        Assert.True(
            ExitCode == 0 && Report?["ok"]?.GetValue<bool>() == true,
            $"{because}：期望校验通过，实际 exit={ExitCode}；{ErrorSummary}");
    }

    public void AssertViolation(string expectedCode, string because)
    {
        Assert.Equal(1, ExitCode);
        Assert.Contains(expectedCode, ErrorCodes);
        Assert.False(Report?["ok"]?.GetValue<bool>() ?? true, $"{because}：期望判为违规，实际报告 ok=true");
    }
}

/// <summary>
/// 被验收对象是 FR-702 的 JSONL 产物；本类只通过契约给定的解析脚本观察，
/// 不引用 SessionLatencyExport 等实现类型。
/// </summary>
internal static class JsonlRunner
{
    public static JsonlRunResult Run(string jsonlPath, string? tsvPath = null, bool json = true)
    {
        var executable = PythonExecutable.Value;
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(RepoPaths.ValidatorScript);
        startInfo.ArgumentList.Add(jsonlPath);
        if (json)
        {
            startInfo.ArgumentList.Add("--json");
        }
        if (tsvPath is not null)
        {
            startInfo.ArgumentList.Add("--tsv");
            startInfo.ArgumentList.Add(tsvPath);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"无法启动 JSONL 校验脚本：{executable}");
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(90_000))
        {
            process.Kill(entireProcessTree: true);
            return new JsonlRunResult(-1, stdout, "校验脚本超时（90s）", null);
        }

        JsonNode? report = null;
        if (!string.IsNullOrWhiteSpace(stdout))
        {
            try
            {
                report = JsonNode.Parse(stdout);
            }
            catch (System.Text.Json.JsonException)
            {
                // 保留原始输出，由断言展示。
            }
        }

        return new JsonlRunResult(process.ExitCode, stdout, stderr, report);
    }

    /// <summary>VT_PYTHON 优先；否则依次探测 python3 / python（Windows 默认只有 python.exe）。</summary>
    private static readonly Lazy<string> PythonExecutable = new(ResolvePython);

    private static string ResolvePython()
    {
        var configured = Environment.GetEnvironmentVariable("VT_PYTHON");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        foreach (var candidate in new[] { "python3", "python" })
        {
            try
            {
                using var probe = Process.Start(new ProcessStartInfo
                {
                    FileName = candidate,
                    ArgumentList = { "--version" },
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                });
                if (probe is not null && probe.WaitForExit(10_000) && probe.ExitCode == 0)
                {
                    return candidate;
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // 该名字不存在，继续探测下一个。
            }
        }

        return "python3";
    }
}
