using CommunityToolkit.Mvvm.ComponentModel;

namespace VoiceTranslator.Desktop;

public partial class MainWindowViewModel : ObservableObject
{
    [ObservableProperty]
    private string _status = "M0 骨架：仅验证编译与依赖，尚未接入采集与供应商。";
}
