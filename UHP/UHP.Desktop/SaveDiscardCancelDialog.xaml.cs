using System.Windows;

namespace UHP.Desktop;

public enum SaveDiscardCancelResult
{
    Save,
    Discard,
    Cancel,
}

/// <summary>Same dark-themed shape as ConfirmDialog, but a distinct type -
/// three mutually exclusive choices, not two, for the one place that
/// ever needs them: leaving a VM's Settings tab (navigating away, or
/// closing the app) while it has unsaved edits (UX-2 PR 4 item 4's own
/// explicit requirement). Cancel aborts whatever navigation/close
/// triggered this and leaves the in-progress edit untouched; Discard
/// proceeds without saving; Save writes through the caller's own
/// validation path first - see MainWindow.ConfirmLeavingDirtySettings.</summary>
public partial class SaveDiscardCancelDialog : Window
{
    private SaveDiscardCancelResult _result = SaveDiscardCancelResult.Cancel;

    private SaveDiscardCancelDialog(string message, string title)
    {
        InitializeComponent();
        Title = title;
        MessageText.Text = message;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e) { _result = SaveDiscardCancelResult.Save; DialogResult = true; }
    private void DiscardButton_Click(object sender, RoutedEventArgs e) { _result = SaveDiscardCancelResult.Discard; DialogResult = true; }
    private void CancelButton_Click(object sender, RoutedEventArgs e) { _result = SaveDiscardCancelResult.Cancel; DialogResult = false; }

    public static SaveDiscardCancelResult Show(Window? owner, string message, string title)
    {
        var dialog = new SaveDiscardCancelDialog(message, title);
        if (owner != null) dialog.Owner = owner;
        dialog.ShowDialog();
        return dialog._result;
    }
}
