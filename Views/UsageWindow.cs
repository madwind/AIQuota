using static AIQuota.Localization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AIQuota;

sealed class UsageWindow : Window
{
    readonly CodexTokens source = new();
    readonly CancellationTokenSource stop = new();
    readonly Button refresh = new() { Content = T("Refresh (F5)") };
    readonly Button rebuild = new() { Content = T("Rebuild…"), Margin = new Thickness(0, 0, 8, 0) };
    readonly DockPanel confirmation = new() { IsVisible = false, HorizontalSpacing = 10 };
    public event Action? Rebuilt;
    readonly Button[] tabs = [new(), new(), new(), new()];
    readonly TextBlock summary = Text("", 20);
    readonly TextBlock note = Text("", 12, .78);
    readonly Grid chart = new() { Height = 106, ColumnSpacing = 5 };
    readonly StackPanel table = new();
    readonly ScrollViewer scroll = new();
    readonly StackPanel headings = new();
    readonly IBrush accent = new SolidColorBrush(Color.Parse("#129E8C"));
    UsageHistory? history;
    public UsagePeriod Period { get; private set; }

    static TextBlock Text(string value, double size = 13, double opacity = 1) =>
        new() { Text = value, FontSize = size, Opacity = opacity, VerticalAlignment = VerticalAlignment.Center };

    readonly Func<string?>? currentAccount;
    public UsageWindow(UsagePeriod period, Func<string?>? account = null)
    {
        currentAccount = account;
        Title = "AIQuota · Codex · " + T("Usage history");
        Width = 1080;
        Height = 690;
        MinWidth = 985;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var controls = new DockPanel();
        DockPanel.SetDock(refresh, Dock.Right);
        controls.Children.Add(refresh);
        DockPanel.SetDock(rebuild, Dock.Right);
        controls.Children.Add(rebuild);
        var confirm = new Button { Content = T("Rebuild now") };
        var cancel = new Button { Content = T("Cancel") };
        var warning = Text(T("Rebuild from existing sessions? Deleted sessions will no longer count. Settings, warm-ups and recorded quota windows are kept."));
        warning.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(confirm, Dock.Right);
        DockPanel.SetDock(cancel, Dock.Right);
        confirmation.Children.AddRange([cancel, confirm, warning]);
        rebuild.Click += (_, _) => confirmation.IsVisible = true;
        cancel.Click += (_, _) => confirmation.IsVisible = false;
        confirm.Click += async (_, _) => await Reload(rebuildUsage: true);
        var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        string[] labels = ["5 hours", "7 days", "Daily", "Monthly"];
        for (var i = 0; i < tabs.Length; i++)
        {
            var choice = (UsagePeriod)i;
            tabs[i].Content = T(labels[i]);
            tabs[i].Click += (_, _) => SelectPeriod(choice);
            choices.Children.Add(tabs[i]);
        }
        controls.Children.Add(choices);
        var header = new StackPanel { Spacing = 12 };
        header.Children.AddRange([controls, confirmation, summary, chart, headings]);
        var layout = new DockPanel { Margin = new Thickness(22, 18), VerticalSpacing = 8 };
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(note, Dock.Bottom);
        note.TextWrapping = TextWrapping.Wrap;
        scroll.Content = table;
        layout.Children.AddRange([header, note, scroll]);
        Content = layout;
        SelectPeriod(period);
        Opened += async (_, _) => await Reload(false);
        refresh.Click += async (_, _) => await Reload();
        Closed += (_, _) => stop.Cancel();
        KeyDown += async (_, e) =>
        {
            if (e.Key == Key.F5 && refresh.IsEnabled) await Reload();
            if (e.Key == Key.Escape)
            {
                if (confirmation.IsVisible) confirmation.IsVisible = false;
                else Close();
            }
        };
    }

    async Task Reload(bool import = true, bool rebuildUsage = false)
    {
        confirmation.IsVisible = false;
        rebuild.IsEnabled = refresh.IsEnabled = false;
        foreach (var tab in tabs) tab.IsEnabled = false;
        summary.Text = T(rebuildUsage ? "Rebuilding local usage…" : "Reading local sessions…");
        try
        {
            var account = currentAccount?.Invoke();
            var result = await Task.Run(() => source.History(stop.Token, account, import, rebuildUsage), stop.Token);
            if (stop.IsCancellationRequested) return;
            history = result;
            SelectPeriod(Period);
            if (rebuildUsage)
            {
                summary.Text = T("Rebuilt") + "  ·  " + summary.Text;
                Rebuilt?.Invoke();
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Log.Info($"Usage history unavailable ({ex.GetType().Name})");
            summary.Text = T(rebuildUsage ? "Rebuild failed. Check that session files are available." : "Could not refresh local usage");
        }
        finally
        {
            rebuild.IsEnabled = refresh.IsEnabled = true;
            foreach (var tab in tabs) tab.IsEnabled = true;
        }
    }

    public void SelectPeriod(UsagePeriod period)
    {
        Period = period;
        for (var i = 0; i < tabs.Length; i++) tabs[i].Classes.Set("accent", i == (int)period);
        if (history == null) return;
        RenderRows(history.Rows(period));
    }

    string Label(UsageRow row)
    {
        if (row.End is not DateTime end) return row.Start.ToString(Period == UsagePeriod.Month ? "yyyy-MM" : "yyyy-MM-dd");
        return $"{row.Start:yyyy-MM-dd HH:mm} – " + end.ToString(end.Date == row.Start.Date ? "HH:mm" : "MM-dd HH:mm");
    }

    internal void RenderRows(UsageRow[] rows)
    {
        table.Children.Clear();
        headings.Children.Clear();
        chart.Children.Clear();
        chart.ColumnDefinitions.Clear();
        scroll.Offset = default;
        var cycles = Period is UsagePeriod.FiveHours or UsagePeriod.Week;
        note.Text = T("Local sessions · all accounts") + "   ·   " + T("Cache is part of input. Reasoning is part of output.") +
            (cycles ? "\n" + T("Quota is the last observed value. Tracked windows use the current account. Early reset times are approximate.") : "");
        chart.IsVisible = rows.Length > 0;
        if (rows.Length == 0)
        {
            summary.Text = cycles ? T("No quota snapshots. Try Daily or Monthly.") : T("No local token records");
            return;
        }
        var recent = rows.Take(12).Reverse().ToArray();
        var peak = Math.Max(1, recent.Max(r => r.Tokens.Total));
        summary.Text = $"{T("Token trend")}  ·  {recent.Length} {T("periods")}  ·  {recent.Sum(r => r.Tokens.Total):N0} Token";
        for (var i = 0; i < recent.Length; i++)
        {
            var row = recent[i];
            chart.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
            var column = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Bottom };
            var count = Text(Overlay.Compact(row.Tokens.Total), 11);
            count.HorizontalAlignment = HorizontalAlignment.Center;
            var date = Text(row.Start.ToString(Period switch
            {
                UsagePeriod.Month => "yyyy-MM", UsagePeriod.FiveHours => "MM-dd HH:mm", _ => "MM-dd"
            }), 11, .75);
            date.HorizontalAlignment = HorizontalAlignment.Center;
            column.Children.AddRange([count, new Border
            {
                Height = Math.Max(1, 66d * row.Tokens.Total / peak), MaxWidth = 65, CornerRadius = new(4, 4, 0, 0),
                Background = accent, Opacity = i == recent.Length - 1 ? 1 : .68
            }, date]);
            ToolTip.SetTip(column, $"{Label(row)}\n{row.Tokens.Total:N0} Token");
            Grid.SetColumn(column, i);
            chart.Children.Add(column);
        }
        headings.Children.Add(Line(true, T("Period"), cycles ? T("Status") : "", T("Total"), T("Input"), T("Cached"), T("Output"),
            T("Reasoning"), cycles ? T("Used") : T("Cache hit")));
        foreach (var row in rows)
        {
            var t = row.Tokens;
            var ratio = row.Used is decimal used ? $"{used:0.##}%" : t.Input > 0 ? $"{100d * t.Cached / t.Input:0.#}%" : "—";
            var state = !cycles ? "" : !row.Tracked ? (row.Early ? T("Early?") : T("Inferred")) :
                row.Early ? T("Early reset") : row.Closed ? T("Ended") : row.End <= DateTime.Now ? T("Pending") : T("Active");
            var line = Line(false, Label(row), state, $"{t.Total:N0}", $"{t.Input:N0}", $"{t.Cached:N0}",
                $"{t.Output:N0}", $"{t.Reasoning:N0}", ratio);
            if (cycles)
            {
                var cell = (TextBlock)line.Children[1];
                if (row.Early) cell.Foreground = new SolidColorBrush(Color.Parse("#D58B26"));
                else if (!row.Tracked) cell.Opacity = .68;
                else if (!row.Closed) cell.Foreground = accent;
            }
            table.Children.Add(new Border { Child = line, BorderThickness = new(0, 0, 0, 1),
                BorderBrush = new SolidColorBrush(Color.Parse("#268899AA")) });
        }
    }

    Grid Line(bool title, params string[] cells)
    {
        var grid = new Grid { ColumnDefinitions = new(Period is UsagePeriod.Day or UsagePeriod.Month
                ? "1.6*,0,1.2*,1.2*,1.2*,1*,1*,1*" : "2.3*,.95*,1.15*,1.15*,1.15*,.95*,.9*,.8*"),
            Height = title ? 30 : 38, Margin = new Thickness(0, 0, 16, 0) };
        for (var i = 0; i < cells.Length; i++)
        {
            var cell = Text(cells[i], title ? 12 : 13, title ? .75 : 1);
            cell.HorizontalAlignment = i == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            if (title || i == 2) cell.FontWeight = FontWeight.SemiBold;
            Grid.SetColumn(cell, i);
            grid.Children.Add(cell);
        }
        return grid;
    }
}
