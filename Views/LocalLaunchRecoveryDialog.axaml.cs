using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;

namespace FluxMux.Avalonia.Views;

/// <summary>Which recovery action the user picked in the local-launch recovery dialog.</summary>
public enum LocalLaunchRecoveryAction
{
    None = 0,
    UseSmallerContext = 1,
    RetryAsIs = 2,
    PickSmallerModel = 3,
    StopAndCleanUp = 4,
    WaitLonger = 5,
    /// <summary>Escalation: force-kill the local model process tree when a graceful stop hangs.</summary>
    ForceStop = 6,
    /// <summary>Escalation: kill whatever process is holding the daemon port (port-in-use case).</summary>
    FreePort = 7,
    /// <summary>Escalation: deep reset of the local server state when a force stop did not help.</summary>
    ResetState = 8,
    /// <summary>Diagnose: open the engine log / stderr capture for the failed launch.</summary>
    OpenLogs = 9,
}

public partial class LocalLaunchRecoveryDialog : Window
{
    public LocalLaunchRecoveryDialog()
    {
        InitializeComponent();
        RequestedThemeVariant = Application.Current?.RequestedThemeVariant ?? ThemeVariant.Light;
    }

    /// <summary>
    /// Configures the dialog's heading, message, and which escalation buttons are visible.
    /// The buttons are laid out as a vertical stack grouped into three escalation tiers:
    ///   1. "Try these first"  — Retry as-is, Wait longer, Use a smaller context
    ///   2. "If that doesn't work" — Pick a smaller model, Open logs
    ///   3. "Last resort"      — Stop and clean up, Force stop, Free the port, Reset server state
    /// Each button (and its tier header) is shown only when the corresponding flag is true, so
    /// the dialog adapts to the failure kind (e.g. "Wait longer" only for a cold-start timeout,
    /// "Free the port" only for a port-in-use failure).
    /// </summary>
    public void Configure(
        string title,
        string message,
        string smallerContextLabel,
        bool showSmallerContext = true,
        bool showStop = false,
        string stopLabel = "Stop and clean up",
        bool showWaitLonger = false,
        bool showForceStop = true,
        bool showFreePort = false,
        bool showResetState = true,
        bool showOpenLogs = true,
        string retryLabel = "Retry as-is")
    {
        Title = "AI-FluxMux — " + title;
        HeadingText.Text = title;
        MarkedText.ApplyTo(MessageText, message);

        // Tier 1 — Try these first.
        RetryButton.Content = string.IsNullOrWhiteSpace(retryLabel) ? "Retry as-is" : retryLabel;
        WaitLongerButton.Content = "Wait longer";
        WaitLongerButton.IsVisible = showWaitLonger;
        SmallerContextButton.Content = string.IsNullOrWhiteSpace(smallerContextLabel) ? "Use a smaller context" : smallerContextLabel;
        SmallerContextButton.IsVisible = showSmallerContext;
        Tier1Header.IsVisible = showWaitLonger || showSmallerContext; // Retry is always shown, so tier 1 always has content.

        // Tier 2 — If that doesn't work.
        SmallerModelButton.Content = "Pick a smaller model";
        OpenLogsButton.Content = "Open logs";
        OpenLogsButton.IsVisible = showOpenLogs;
        Tier2Header.IsVisible = showOpenLogs; // Smaller model is always shown, so tier 2 always has content.

        // Tier 3 — Last resort.
        StopButton.Content = string.IsNullOrWhiteSpace(stopLabel) ? "Stop and clean up" : stopLabel;
        StopButton.IsVisible = showStop;
        ForceStopButton.Content = "Force stop";
        ForceStopButton.IsVisible = showForceStop;
        FreePortButton.Content = "Free the port";
        FreePortButton.IsVisible = showFreePort;
        ResetStateButton.Content = "Reset server state";
        ResetStateButton.IsVisible = showResetState;
        Tier3Header.IsVisible = showStop || showForceStop || showFreePort || showResetState;
    }

    private void SmallerContext_Click(object? sender, RoutedEventArgs e) => Close(LocalLaunchRecoveryAction.UseSmallerContext);
    private void Retry_Click(object? sender, RoutedEventArgs e) => Close(LocalLaunchRecoveryAction.RetryAsIs);
    private void SmallerModel_Click(object? sender, RoutedEventArgs e) => Close(LocalLaunchRecoveryAction.PickSmallerModel);
    private void Stop_Click(object? sender, RoutedEventArgs e) => Close(LocalLaunchRecoveryAction.StopAndCleanUp);
    private void WaitLonger_Click(object? sender, RoutedEventArgs e) => Close(LocalLaunchRecoveryAction.WaitLonger);
    private void ForceStop_Click(object? sender, RoutedEventArgs e) => Close(LocalLaunchRecoveryAction.ForceStop);
    private void FreePort_Click(object? sender, RoutedEventArgs e) => Close(LocalLaunchRecoveryAction.FreePort);
    private void ResetState_Click(object? sender, RoutedEventArgs e) => Close(LocalLaunchRecoveryAction.ResetState);
    private void OpenLogs_Click(object? sender, RoutedEventArgs e) => Close(LocalLaunchRecoveryAction.OpenLogs);
}
