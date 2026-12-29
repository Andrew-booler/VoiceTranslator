using System.Text.RegularExpressions;
using System.Xml.Linq;
using VoiceTranslator.Acceptance.Tests.Infrastructure;

namespace VoiceTranslator.Acceptance.Tests;

/// <summary>
/// FR-701 可自动化部分：入口位置、控件名、命令绑定与「不放进主窗口」的结构约束（契约 §3.1）。
/// 「资源管理器真的打开了」「未启用日志不建目录」等只能真机断言，见
/// Manual/iteration1-acceptance-checklist.md（F701-2/3/4/5/6）。
/// </summary>
public sealed class Fr701UiContractTests
{
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    [Trait("contract", "F701-1")]
    public void F701_1_运行日志行存在打开日志文件夹按钮()
    {
        var document = XDocument.Load(RepoPaths.SettingsWindowAxaml);
        var button = document.Descendants()
            .FirstOrDefault(element =>
                element.Name.LocalName == "Button" &&
                (string?)element.Attribute(Xaml + "Name") == "OpenLogFolderButton");

        if (button is null)
        {
            Assert.Fail(
                "F701-1 未实现（W4）：SettingsWindow.axaml 中不存在 x:Name=\"OpenLogFolderButton\" 的按钮。"
                + "这是功能缺失，不是测试缺陷；契约 §3.1 冻结了控件标识。");
            return;
        }

        Assert.Contains("打开日志文件夹", (string?)button.Attribute("Content") ?? string.Empty);
        Assert.Contains("OpenLogFolderCommand", (string?)button.Attribute("Command") ?? string.Empty);

        var logRowLabel = document.Descendants()
            .FirstOrDefault(element =>
                element.Name.LocalName == "TextBlock" &&
                (string?)element.Attribute("Text") == "运行日志");
        Assert.NotNull(logRowLabel);

        // 契约只要求「与运行日志同一视觉行」，不限定按钮自身挂 Grid.Row：
        // 按钮可能在行内的 StackPanel 里。因此比较两者最近的 Grid 归属与所在行。
        var buttonPlacement = GridPlacement(button);
        var labelPlacement = GridPlacement(logRowLabel!);
        Assert.True(buttonPlacement.HasValue, "按钮必须位于 Grid 布局内（F701-1）");
        Assert.True(labelPlacement.HasValue, "「运行日志」必须位于 Grid 布局内（F701-1）");
        Assert.Same(buttonPlacement!.Value.Grid, labelPlacement!.Value.Grid);
        Assert.Equal(
            (string?)labelPlacement.Value.RowOwner.Attribute("Grid.Row"),
            (string?)buttonPlacement.Value.RowOwner.Attribute("Grid.Row"));
    }

    /// <summary>
    /// 找到元素最近的 Grid 祖先，并返回该 Grid 的直接子元素（决定 Grid.Row 的那一层）。
    /// </summary>
    private static (XElement Grid, XElement RowOwner)? GridPlacement(XElement element)
    {
        var rowOwner = element;
        for (var parent = element.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.Name.LocalName == "Grid")
            {
                return (parent, rowOwner);
            }

            rowOwner = parent;
        }

        return null;
    }

    [Fact]
    [Trait("contract", "F701-1")]
    public void F701_1_主窗口不得再放一个打开日志文件夹入口()
    {
        var document = XDocument.Load(RepoPaths.MainWindowAxaml);
        var offenders = document.Descendants()
            .Where(element => element.Name.LocalName == "Button")
            .Where(element =>
                ((string?)element.Attribute("Content") ?? string.Empty).Contains("打开日志文件夹") ||
                (string?)element.Attribute(Xaml + "Name") == "OpenLogFolderButton")
            .ToArray();

        Assert.True(
            offenders.Length == 0,
            "契约 §3.1 明确不放主窗口：主窗口已有「打开记录文件夹」，再放日志入口会让用户分不清两个文件夹。");
    }

    [Fact]
    [Trait("contract", "F701-1")]
    public void F701_1_视图模型暴露_OpenLogFolderCommand()
    {
        // 命令由 [RelayCommand] 源生成器产出，不落在手写 .cs 文本里；
        // 因此同时证明「视图绑定到该命令」与「VM 上有对应生成源」。
        var document = XDocument.Load(RepoPaths.SettingsWindowAxaml);
        var bound = document.Descendants()
            .Where(element => element.Name.LocalName == "Button")
            .Select(element => (string?)element.Attribute("Command") ?? string.Empty)
            .Any(command => command.Contains("OpenLogFolderCommand", StringComparison.Ordinal));

        if (!bound)
        {
            Assert.Fail(
                "F701-1 未实现（W4）：SettingsWindow 没有按钮绑定 OpenLogFolderCommand。"
                + "这是功能缺失，不是测试缺陷；契约 §3.1 冻结了命令名供 UI 断言引用。");
            return;
        }

        var source = File.ReadAllText(RepoPaths.MainWindowViewModelSource);
        var hasGeneratedCommand = Regex.IsMatch(
            source,
            @"\[RelayCommand[^\]]*\][\s\S]{0,500}?\bOpenLogFolder(?:Async)?\s*\(",
            RegexOptions.CultureInvariant);

        Assert.True(
            hasGeneratedCommand,
            "F701-1 未实现（W4）：MainWindowViewModel 上没有可生成 OpenLogFolderCommand 的 [RelayCommand] 方法。"
            + "这是功能缺失，不是测试缺陷。");
    }
}
