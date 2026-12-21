using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace UHP.Desktop;

/// <summary>Dark title bar for every UHP window, via DWM's own
/// DWMWA_USE_IMMERSIVE_DARK_MODE - registered once, centrally (see
/// App.xaml.cs's own OnStartup), so no current or future Window
/// subclass (MainWindow, ConsoleWindow, SettingsWindow, ConfirmDialog,
/// SaveDiscardCancelDialog, CreateDiskWindow, NewEnvironmentTypeWindow,
/// RowDetailWindow, ...) needs to remember to call this itself.
/// Hooked on FrameworkElement.LoadedEvent rather than Window's own
/// SourceInitialized (the conventionally "earliest HWND-safe" choice
/// for this exact call) because SourceInitialized is a plain CLR
/// event, not a RoutedEvent - EventManager.RegisterClassHandler needs
/// a RoutedEvent to hook every Window subclass this way. Loaded still
/// fires after the HWND already exists and before the window is first
/// shown on screen (same ordering a per-window SourceInitialized
/// override would give), so there is no visible light-to-dark
/// flash.</summary>
internal static class DarkTitleBar
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int attributeValue, int attributeSize);

    // Windows 10 20H1 (build 19041) and later ship attribute 20;
    // slightly older Insider builds (19H1/19H2, roughly builds
    // 18985-18999) shipped the same feature one cycle earlier under
    // attribute 19 instead. Both are tried, in that order - there is
    // no cheap way to ask Windows which one a given build wants other
    // than trying the current one first and falling back.
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeOld = 19;

    /// <summary>Call once, before any Window is created (App.OnStartup,
    /// before StartupUri's own MainWindow is instantiated) - registering
    /// twice would just invoke the dark-mode call twice per window,
    /// harmlessly, but there is no reason to.</summary>
    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnLoaded));
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window) Apply(window);
    }

    /// <summary>Best-effort and silent on failure: a system too old for
    /// either attribute (pre-Windows-10-19H1), or dwmapi.dll's own
    /// absence, just keeps its default light title bar - a cosmetic
    /// call is never worth failing window creation over.</summary>
    private static void Apply(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var useDark = 1;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeOld, ref useDark, sizeof(int));
        }
        catch
        {
            // DllNotFoundException (no dwmapi.dll) or anything else
            // from this best-effort cosmetic call - silently keep the
            // window's default title bar instead.
        }
    }
}
