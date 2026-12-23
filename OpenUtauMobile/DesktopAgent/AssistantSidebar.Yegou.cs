using OpenUtau.Core.Assistant.Agents;

namespace OpenUtau.App.Views;

public partial class AssistantSidebar
{
    private void PromptSetup() => OpenModelSettings();

    /// <summary>配置完模型后，原会话可能仍指向一条已失效的配置。</summary>
    private void RefreshAfterSettings()
    {
        var chat = ViewModel.Chat;
        chat.RefreshModelStatus();
        if (!chat.IsModelConfigured && AgentModelCatalog.Selected is { IsValid: true } selected)
            chat.SelectModel(selected.Id);
    }
}
