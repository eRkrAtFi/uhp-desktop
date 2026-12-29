using System;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace UHP.Desktop;

/// <summary>Opens one of the docs\*.md files the build copies next to the
/// .exe (see UHP.Desktop.csproj's own docs ItemGroup) - the one place every
/// "?" guide link in DeveloperEditor/ClassicEditor goes through, so they all
/// share the same "file missing from this install" handling instead of each
/// editor growing its own copy. notepad.exe, not UseShellExecute's own .md
/// file association - same reasoning as MainWindow's OpenEngineLogButton_Click
/// (no network access assumed, no picker dialog on a machine with no .md
/// association, ships with every supported Windows version).</summary>
internal static class GuideLinks
{
    public static void Open(FrameworkElement source, string topicFileName)
    {
        var owner = Window.GetWindow(source);
        var path = Path.Combine(AppContext.BaseDirectory, "docs", topicFileName);
        if (!File.Exists(path))
        {
            ConfirmDialog.ShowNotice(owner, $"This guide is missing from the install ({topicFileName}).", "Open guide");
            return;
        }
        try { Process.Start(new ProcessStartInfo("notepad.exe", $"\"{path}\"") { UseShellExecute = true }); }
        catch (Exception ex) { ConfirmDialog.ShowNotice(owner, $"Could not open guide: {ex.Message}", "Open guide"); }
    }
}
