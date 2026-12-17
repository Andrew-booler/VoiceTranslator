using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;

namespace VoiceTranslator.Desktop;

public partial class MainWindow : Window
{
    public MainWindow() => AvaloniaXamlLoader.Load(this);

    /// <summary>导出最近一次会话记录（FR-506）：系统保存对话框选目标，VM 负责复制与错误提示。</summary>
    private async void ExportRecord_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel viewModel || viewModel.LastRecordPath is not { } source)
        {
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "导出会话记录",
            SuggestedFileName = System.IO.Path.GetFileName(source),
            DefaultExtension = "tsv",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("TSV 文本")
                {
                    Patterns = new[] { "*.tsv" },
                    MimeTypes = new[] { "text/tab-separated-values" },
                },
            },
        });

        if (file?.TryGetLocalPath() is { } destination)
        {
            viewModel.ExportRecordTo(destination);
        }
    }
}
