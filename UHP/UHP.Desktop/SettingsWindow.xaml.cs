using System.Windows;
using UHP.Core.Services;

namespace UHP.Desktop;

public partial class SettingsWindow : Window
{
    public int RiscvShutdownTimeoutSeconds { get; private set; }

    /// <summary>App-wide "How will you use UHP?" choice (phase 1 PR 4) -
    /// read back only on OK, same as RiscvShutdownTimeoutSeconds above;
    /// Cancel leaves AppSettings.UiMode untouched.</summary>
    public UiMode SelectedUiMode { get; private set; }

    public SettingsWindow(int currentRiscvShutdownTimeoutSeconds, UiMode currentUiMode)
    {
        InitializeComponent();
        RiscvShutdownTimeoutSeconds = currentRiscvShutdownTimeoutSeconds;
        RiscvShutdownTimeoutBox.Text = currentRiscvShutdownTimeoutSeconds.ToString();
        SelectedUiMode = currentUiMode;
        ClassicModeRadio.IsChecked = currentUiMode == UiMode.Classic;
        DevelopmentModeRadio.IsChecked = currentUiMode == UiMode.Development;
        VersionText.Text = AppVersion.DisplayString;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        // Any non-positive value would make ShutdownAsync give up before
        // a genuinely-shutting-down guest had any real chance to - fall
        // back to the previous value rather than silently saving
        // something that defeats the whole point of this field, same as
        // VmService.ShutdownAsync's own Math.Max(1, ...) floor already
        // does defensively for a value that somehow got here anyway.
        var timeoutText = RiscvShutdownTimeoutBox.Text.Trim();
        if (int.TryParse(timeoutText, out var timeoutSeconds) && timeoutSeconds > 0)
        {
            RiscvShutdownTimeoutSeconds = timeoutSeconds;
            SelectedUiMode = DevelopmentModeRadio.IsChecked == true ? UiMode.Development : UiMode.Classic;
            DialogResult = true;
        }
        else
        {
            ValidationText.Text = $"\"{timeoutText}\" is not a positive whole number of seconds.";
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
