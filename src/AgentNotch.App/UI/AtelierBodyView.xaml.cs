using System.Windows;
using System.Windows.Input;
using AgentNotch.App.Diagnostics;
using AgentNotch.App.Jump;
using AgentNotch.App.Sessions;
using AgentNotch.App.ViewModels;

namespace AgentNotch.App.UI;

/// <summary>
/// The Atelier theme's expanded editorial panel. DataContext is MainViewModel;
/// prompt cards re-scope to ActivePrompt so action handlers resolve MainVm from
/// the hosting window.
/// </summary>
public partial class AtelierBodyView
{
    public AtelierBodyView()
    {
        InitializeComponent();
    }

    private MainViewModel? MainVm => Window.GetWindow(this)?.DataContext as MainViewModel;

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        try { MainVm?.ToggleSettings(); }
        catch (Exception ex) { AppLog.Write("atelier settings click: " + ex.Message); }
    }

    private void OnSessionRowClick(object sender, MouseButtonEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is AgentSession session)
            {
                bool activated = TerminalJump.FocusSession(session);
                if (!activated) AppLog.Write("jump: no window activated for session");
            }
        }
        catch (Exception ex) { AppLog.Write("atelier jump click: " + ex.Message); }
    }

    private void OnAllow(object sender, RoutedEventArgs e)
    {
        try { MainVm?.AllowPrompt((sender as FrameworkElement)?.DataContext as PromptViewModel); }
        catch (Exception ex) { AppLog.Write("atelier allow: " + ex.Message); }
    }

    private void OnDeny(object sender, RoutedEventArgs e)
    {
        try { MainVm?.DenyActive(); }
        catch (Exception ex) { AppLog.Write("atelier deny: " + ex.Message); }
    }

    private void OnPass(object sender, RoutedEventArgs e)
    {
        try { MainVm?.PassActive(); }
        catch (Exception ex) { AppLog.Write("atelier pass: " + ex.Message); }
    }

    private void OnOption(object sender, RoutedEventArgs e)
    {
        try
        {
            if ((sender as FrameworkElement)?.DataContext is QuestionOption option)
                MainVm?.ChooseOption(option.Index);
        }
        catch (Exception ex) { AppLog.Write("atelier option click: " + ex.Message); }
    }
}
