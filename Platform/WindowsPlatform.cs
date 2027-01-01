using static AIQuota.Localization;
using System.Runtime.InteropServices;
using System.Security;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace AIQuota;

static partial class WindowsPlatform
{
    const string AppId = "AIQuota.Desktop";
    const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool Startup
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(Run);
                return key?.GetValue("AIQuota") as string == Command;
            }
            catch (Exception ex) { Log.Error("Startup read", ex); return false; }
        }
        set
        {
            using var run = Registry.CurrentUser.CreateSubKey(Run);
            if (value) run.SetValue("AIQuota", Command);
            else run.DeleteValue("AIQuota", false);
        }
    }

    [LibraryImport("user32.dll")]
    private static partial int MessageBeep(uint type);

    [StructLayout(LayoutKind.Sequential)]
    struct Point { public int X, Y; }

    [LibraryImport("user32.dll")]
    private static partial int GetCursorPos(out Point point);

    public static Avalonia.PixelPoint CursorPosition() =>
        GetCursorPos(out var point) != 0 ? new(point.X, point.Y) : default;

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetStyle(nint hwnd, int index);
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetStyle(nint hwnd, int index, nint style);
    [LibraryImport("user32.dll")]
    private static partial int SetLayeredWindowAttributes(nint hwnd, uint color, byte alpha, uint flags);

    internal static bool SetOverlayAlpha(nint hwnd, byte alpha)
    {
        const int extended = -20, layered = 0x80000, transparent = 0x20;
        var style = GetStyle(hwnd, extended) | layered;
        // Pass clicks through even before the next cursor sample.
        SetStyle(hwnd, extended, alpha == 255 ? style & ~transparent : style | transparent);
        return SetLayeredWindowAttributes(hwnd, 0, alpha, 2) != 0;
    }

#if DEBUG
    [LibraryImport("user32.dll")]
    private static partial int GetLayeredWindowAttributes(nint hwnd, out uint color, out byte alpha, out uint flags);

    internal static bool CheckOverlayAlpha(nint hwnd, byte expected) =>
        GetLayeredWindowAttributes(hwnd, out _, out var alpha, out var flags) != 0 &&
        (flags & 2) != 0 && alpha == expected &&
        ((GetStyle(hwnd, -20) & 0x20) != 0) == (expected != 255);
#endif

    public static void Notify(Settings settings, string service, List<Pool> pools)
    {
        Log.Info($"{service} reset notification pools={pools.Count} sound={settings.Sound} toast={settings.Toast}");
        var details = string.Join("\n", pools.Select(x => $"{PoolName(x)} · {string.Format(T("{0} remaining"), x.Percent)}"));
        Notify(settings, $"{service} {T("quota reset")}", details);
    }

    public static void Notify(Settings settings, string title, string details)
    {
        if (settings.Sound && MessageBeep(0x40) == 0) Log.Info("Notification sound failed");
        if (!settings.Toast) return;
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId);
        key.SetValue("DisplayName", "AIQuota");
        var doc = new XmlDocument();
        doc.LoadXml($"""
            <toast><visual><binding template="ToastGeneric">
            <text>{SecurityElement.Escape(title)}</text>
            <text>{SecurityElement.Escape(details)}</text>
            </binding></visual><audio silent="true"/></toast>
            """);
        ToastNotificationManager.CreateToastNotifier(AppId).Show(new ToastNotification(doc));
    }
}
