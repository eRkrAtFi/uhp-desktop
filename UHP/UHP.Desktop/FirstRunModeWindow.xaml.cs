using System.Windows;
using UHP.Core.Services;
using Brush = System.Windows.Media.Brush;

namespace UHP.Desktop;

/// <summary>First-launch "How will you use UHP?" dialog (phase 1 PR 4,
/// vision/ROADMAP-1.0.md goal 5, mockup vision/ux-design/FirstRun.dc.html).
/// Also shown on an existing install with no AppSettings.UiMode saved
/// yet - defaultMode (see UiModeRules.DefaultFor) decides which card
/// starts highlighted, not a blind Classic default, so an install that
/// already has a Developer-kind Environment doesn't get asked to accept
/// a mode that would hide what it's already using.</summary>
public partial class FirstRunModeWindow : Window
{
    public UiMode SelectedMode { get; private set; }

    public FirstRunModeWindow(UiMode defaultMode)
    {
        InitializeComponent();
        SelectedMode = defaultMode;
        Select(defaultMode);
        DefaultReasonText.Text = defaultMode == UiMode.Development
            ? "Pre-selected because this install already has a Development-type Environment."
            : "";
    }

    private void ClassicButton_Click(object sender, RoutedEventArgs e) => Select(UiMode.Classic);
    private void DevelopmentButton_Click(object sender, RoutedEventArgs e) => Select(UiMode.Development);

    private void Select(UiMode mode)
    {
        SelectedMode = mode;
        var accent = (Brush)FindResource("Accent");
        var cardBorder = (Brush)FindResource("CardBorder");
        ClassicButton.BorderBrush = mode == UiMode.Classic ? accent : cardBorder;
        DevelopmentButton.BorderBrush = mode == UiMode.Development ? accent : cardBorder;
    }

    private void ContinueButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
