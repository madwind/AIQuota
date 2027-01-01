using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using static AIQuota.Localization;

namespace AIQuota;

sealed class UpdateWindow : Window
{
    readonly CancellationTokenSource lifetime = new();
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    readonly Button install = new() { Content = T("Update and Restart"), IsVisible = false };

    public UpdateWindow(Action exit)
    {
        Title = T("Check for Updates…");
        Width = 380;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var close = new Button { Content = T("Close") };
        close.Click += (_, _) => Close();
        Content = new StackPanel
        {
            Margin = new(20), Spacing = 16,
            Children =
            {
                new TextBlock { Text = $"AIQuota  v{AppUpdate.Current}", FontSize = 18, FontWeight = FontWeight.SemiBold },
                status,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                    Spacing = 8, Children = { install, close }
                }
            }
        };
        Closed += (_, _) => lifetime.Cancel();
        Opened += async (_, _) =>
        {
            status.Text = T("Checking for updates…");
            try
            {
                var update = await AppUpdate.Check(lifetime.Token);
                if (lifetime.IsCancellationRequested) return;
                if (update == null)
                {
                    status.Text = T("AIQuota is up to date.");
                    return;
                }
                status.Text = string.Format(T("Version {0} is available."), update.Version);
                install.IsVisible = true;
                install.Click += async (_, _) =>
                {
                    install.IsVisible = false;
                    close.Content = T("Cancel");
                    status.Text = T("Downloading and verifying update…");
                    try
                    {
                        await update.Install(lifetime.Token);
                        exit();
                    }
                    catch (Exception ex)
                    {
                        if (lifetime.IsCancellationRequested) return;
                        Log.Error("Install update", ex);
                        close.Content = T("Close");
                        status.Text = T("Update failed. Check your connection and folder permissions.");
                    }
                };
            }
            catch (Exception ex)
            {
                if (lifetime.IsCancellationRequested) return;
                Log.Error("Check for updates", ex);
                status.Text = T("Could not check for updates. Try again later.");
            }
        };
    }
}
