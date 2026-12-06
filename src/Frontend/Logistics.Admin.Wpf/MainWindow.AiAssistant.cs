using System.Windows;
using Logistics.Admin.Wpf.Services;
using Logistics.Admin.Wpf.ViewModels;
using Logistics.Admin.Wpf.Views.AiAssistant;
using Microsoft.Extensions.DependencyInjection;

namespace Logistics.Admin.Wpf;

public partial class MainWindow
{
    private AiAssistantPanel? aiPanel;
    private async void AiAssistant_Click(object sender, RoutedEventArgs e)
    {
        if (_authenticationSession.Role != "Admin") return;
        if (aiPanel is null) await OpenAiAssistantAsync();
        else AiPanelColumn.Width = new GridLength(AiPanelColumn.Width.Value == 0 ? Math.Min(480, ActualWidth * 0.42) : 0);
    }
    private async Task OpenAiAssistantAsync()
    {
        if (_authenticationSession.Role != "Admin") return;
        if (aiPanel is null)
        {
            aiPanel = new(new AiAssistantViewModel(App.Services.GetRequiredService<IAiAssistantApiClient>()));
            aiPanel.CloseRequested += () => AiPanelColumn.Width = new GridLength(0);
            AiAssistantHost.Content = aiPanel;
        }
        AiPanelColumn.Width = new GridLength(Math.Min(480, ActualWidth * 0.42));
        await aiPanel.Model.InitializeAsync();
    }
    private void ClearAiAssistant()
    {
        aiPanel?.Model.Dispose(); aiPanel = null;
        AiAssistantHost.Content = null; AiPanelColumn.Width = new GridLength(0);
    }
}
