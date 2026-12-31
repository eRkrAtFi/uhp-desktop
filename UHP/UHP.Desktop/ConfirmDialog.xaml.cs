using System.Windows;
using Brush = System.Windows.Media.Brush;

namespace UHP.Desktop;

/// <summary>App-styled replacement for System.Windows.MessageBox, used
/// everywhere in UHP.Desktop instead of the OS-chrome dialog - the same
/// dark theme as the rest of the app, not a jarring native popup on top
/// of it. No icon (this app's own existing dialogs, e.g.
/// CreateDiskWindow's "already exists" prompt, already get by on message
/// text + button color alone) - isDestructive styles the primary button
/// with the app's own DangerBg instead of the default accent, carrying
/// the same "this is a dangerous action" signal MessageBoxImage.Warning
/// used to.</summary>
public partial class ConfirmDialog : Window
{
    private ConfirmDialog(string message, string title, string primaryText, string? secondaryText, bool isDestructive)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
        PrimaryButton.Content = primaryText;
        if (isDestructive) PrimaryButton.Background = (Brush)FindResource("DangerBg");

        if (secondaryText == null)
        {
            SecondaryButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            SecondaryButton.Content = secondaryText;
        }
    }

    private void PrimaryButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;
    private void SecondaryButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>Replaces MessageBox.Show(owner, message, title,
    /// MessageBoxButton.YesNo, ...) - same mechanical shape (owner,
    /// message, title, returns whether the user confirmed). isDestructive
    /// matches what MessageBoxImage.Warning/Error signaled at each call
    /// site this replaces (delete, force-terminate, overwrite, reset).</summary>
    public static bool ShowYesNo(Window? owner, string message, string title, bool isDestructive = true)
    {
        var dialog = new ConfirmDialog(message, title, "Yes", "No", isDestructive);
        if (owner != null) dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }

    /// <summary>Like ShowYesNo, but with the caller's own button text
    /// instead of the fixed "Yes"/"No" - for a choice that is not
    /// actually a yes/no question (e.g. "Save anyway" / "Go back"),
    /// where "Yes"/"No" buttons would leave which one does what
    /// ambiguous without reading the message text first.</summary>
    public static bool ShowChoice(Window? owner, string message, string title, string primaryText, string secondaryText, bool isDestructive = false)
    {
        var dialog = new ConfirmDialog(message, title, primaryText, secondaryText, isDestructive);
        if (owner != null) dialog.Owner = owner;
        return dialog.ShowDialog() == true;
    }

    /// <summary>Replaces MessageBox.Show(..., MessageBoxButton.OK, ...).
    /// owner may be null - App.ShowCrashMessage has no window to parent
    /// to when the crash happens before any window exists (or the window
    /// that crashed is itself gone).</summary>
    public static void ShowNotice(Window? owner, string message, string title)
    {
        var dialog = new ConfirmDialog(message, title, "OK", null, isDestructive: false);
        if (owner != null) dialog.Owner = owner;
        dialog.ShowDialog();
    }
}
