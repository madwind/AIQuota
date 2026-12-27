using Avalonia;

namespace AIQuota;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
#if DEBUG
        if (args.Contains("--check"))
        {
            Checks.Run(args.Contains("--live")).GetAwaiter().GetResult();
            if (args.Contains("--overlay")) Checks.CheckOverlay();
            return;
        }
#endif
        using var instance = new Mutex(true, @"Local\AIQuota.Desktop", out var first);
        if (!first) return;
        AppBuilder.Configure<App>().UseWin32().UseSkia().UseHarfBuzz()
            .With(new Win32PlatformOptions { RenderingMode = [Win32RenderingMode.Software] })
            .StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
    }
}
