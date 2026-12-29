namespace VoiceTranslator.Acceptance.Tests.Infrastructure;

/// <summary>
/// 验收用例只认仓库内文件：契约文档、被验收的 UI 定义（AXAML）与 JSONL 校验脚本。
/// 不从实现推导预期，实现细节一律不读。
/// </summary>
internal static class RepoPaths
{
    public static string Root { get; } = FindRoot();

    public static string ValidatorScript => Path.Combine(Root, "tools", "verify_latency_jsonl.py");

    public static string TestDataDirectory =>
        Path.Combine(Root, "tests", "VoiceTranslator.Acceptance.Tests", "TestData");

    public static string SettingsWindowAxaml =>
        Path.Combine(Root, "src", "VoiceTranslator.Desktop", "SettingsWindow.axaml");

    public static string MainWindowAxaml =>
        Path.Combine(Root, "src", "VoiceTranslator.Desktop", "MainWindow.axaml");

    public static string MainWindowViewModelSource =>
        Path.Combine(Root, "src", "VoiceTranslator.Desktop", "MainWindowViewModel.cs");

    public static string TestData(string fileName) => Path.Combine(TestDataDirectory, fileName);

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VoiceTranslator.slnx")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException(
            $"无法从 {AppContext.BaseDirectory} 向上找到 VoiceTranslator.slnx");
    }
}
