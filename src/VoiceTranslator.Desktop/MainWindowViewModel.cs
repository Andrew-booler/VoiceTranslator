using CommunityToolkit.Mvvm.ComponentModel;
using VoiceTranslator.Core.Configuration;

namespace VoiceTranslator.Desktop;

public partial class MainWindowViewModel : ObservableObject
{
    [ObservableProperty]
    private string _status;

    public MainWindowViewModel(ConfigurationLoadResult configuration)
    {
        var providers = configuration.Configuration.Providers;

        _status = "M0 骨架：仅验证编译与依赖，尚未接入采集与供应商。"
            + $"密钥来源 ASR {providers.Asr.ApiKeySource.ToDisplayName()} /"
            + $" MT {providers.Mt.ApiKeySource.ToDisplayName()} /"
            + $" TTS {providers.Tts.ApiKeySource.ToDisplayName()}（详见 --verify-config）。";
    }
}
