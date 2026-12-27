using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace AIQuota;

sealed class WarmupWindow : Window
{
    readonly CancellationTokenSource lifetime = new();
    readonly ComboBox model = new() { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
    readonly ComboBox effort = new() { HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = false };
    readonly ToggleSwitch automatic = new() { OnContent = "On", OffContent = "Off" };
    readonly Button send = new() { Content = "Warm Up Now", IsEnabled = false };
    readonly TextBlock plan = Detail("Loading available models…");
    readonly TextBlock lastAuto = Detail("");
    readonly TextBlock lastManual = Detail("");
    readonly TextBlock status = Detail("");
    readonly Settings settings;
    readonly Reading reading;
    WarmupModel[] models = [];
    bool retry, restoring;

    static TextBlock Detail(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, FontSize = 13, Opacity = .85
    };

    static TextBlock Heading(string text) => new()
    {
        Text = text, FontSize = 16, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center
    };

    static Grid Choices(ComboBox model, ComboBox effort)
    {
        var choices = new Grid { ColumnDefinitions = new ColumnDefinitions("*,150"), ColumnSpacing = 12 };
        choices.Children.Add(new StackPanel { Spacing = 4, Children = { Detail("Model"), model } });
        var levels = new StackPanel { Spacing = 4, Children = { Detail("Reasoning effort"), effort } };
        Grid.SetColumn(levels, 1);
        choices.Children.Add(levels);
        return choices;
    }

    public WarmupWindow(Settings settings, Reading reading, Func<Settings, bool> persist, Action<WarmupOptions> submit)
    {
        this.settings = settings;
        this.reading = reading;
        Title = "Codex Warm-Up";
        Width = 476;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        automatic.IsChecked = settings.CodexWarmup;
        send.HorizontalAlignment = HorizontalAlignment.Right;
        send.Classes.Add("accent");
        var header = new DockPanel();
        DockPanel.SetDock(automatic, Dock.Right);
        header.Children.Add(automatic);
        header.Children.Add(Heading("Automatic warm-up"));
        Content = new ScrollViewer { MaxHeight = 620, Content = new StackPanel
        {
            Margin = new Thickness(22, 14), Spacing = 8,
            Children =
            {
                header,
                Choices(model, effort),
                plan,
                Heading("Message"),
                new TextBox { Text = CodexProvider.WarmupMessage, IsReadOnly = true, TextWrapping = TextWrapping.Wrap },
                Detail("Changes save automatically. Each warm-up uses Codex quota."),
                new Separator(),
                Heading("Latest activity"),
                lastAuto, lastManual, status,
                send
            }
        }};
        automatic.IsCheckedChanged += (_, _) => Edited(true);
        model.SelectionChanged += (_, _) =>
        {
            if (restoring || SelectedModel is not { } selected) return;
            var level = effort.SelectedItem as string;
            restoring = true;
            try
            {
                effort.ItemsSource = selected.Efforts;
                effort.SelectedItem = level != null && selected.Efforts.Contains(level) ? level : selected.PreferredEffort;
            }
            finally { restoring = false; }
            Edited();
        };
        effort.SelectionChanged += (_, _) => { if (!restoring) Edited(); };
        void Edited(bool toggle = false)
        {
            if (restoring) return;
            var previous = (settings.CodexWarmup, settings.AutomaticModel, settings.AutomaticEffort);
            if (toggle) settings.CodexWarmup = automatic.IsChecked == true;
            else if (Choice is { } choice)
            {
                settings.AutomaticModel = model.SelectedIndex == 0 ? null : choice.Model;
                settings.AutomaticEffort = choice.Effort;
            }
            else return;
            if (!persist(settings))
            {
                (settings.CodexWarmup, settings.AutomaticModel, settings.AutomaticEffort) = previous;
                restoring = true;
                try { automatic.IsChecked = settings.CodexWarmup; }
                finally { restoring = false; }
                if (models.Length > 0) SetModels(models);
                plan.Text = "Could not save changes. Previous settings restored.";
            }
            else if (Choice is { } current)
                plan.Text = model.SelectedIndex == 0 ? $"Current model · {current.Model}" : "";
            UpdateState();
        }
        Opened += async (_, _) => await LoadModels();
        Closed += (_, _) => lifetime.Cancel();
        send.Click += async (_, _) =>
        {
            if (retry) { await LoadModels(); return; }
            if (!reading.Busy && !reading.WarmupBlocked && Choice is { } choice) submit(choice);
        };
        UpdateState();
    }

    WarmupModel? SelectedModel => model.SelectedIndex < 0 ? null :
        model.SelectedIndex == 0 ? models[^1] : models[model.SelectedIndex - 1];

    WarmupOptions? Choice => SelectedModel is { } selected && effort.SelectedItem is string level &&
        selected.Efforts.Contains(level) ? new(selected.Id, level) : null;

    internal void SetModels(WarmupModel[] available)
    {
        models = available;
        restoring = true;
        try
        {
            model.ItemsSource = models.Select(m => m.Id).Prepend("Last available model").ToArray();
            var id = settings.AutomaticModel;
            var level = settings.AutomaticEffort;
            var index = id == null ? models.Length - 1 : Array.FindIndex(models, m => m.Id == id);
            model.PlaceholderText = id;
            model.SelectedIndex = id == null ? 0 : index < 0 ? -1 : index + 1;
            effort.PlaceholderText = level;
            effort.ItemsSource = index < 0 ? Array.Empty<string>() : models[index].Efforts;
            var choice = CodexProvider.AutomaticChoice(models, id, level);
            effort.SelectedItem = choice?.Effort;
            plan.Text = choice == null ? "Selection unavailable. Choose another option to resume." :
                id == null ? $"Current model · {choice.Model}" : "";
        }
        finally { restoring = false; }
        UpdateState();
    }

    async Task LoadModels()
    {
        retry = false;
        send.Content = "Warm Up Now";
        send.IsEnabled = false;
        plan.Text = "Loading available models…";
        UpdateState();
        var token = lifetime.Token;
        try
        {
            var available = await Task.Run(() => CodexProvider.Models(token), token);
            if (!token.IsCancellationRequested) SetModels(available);
        }
        catch (Exception)
        {
            if (token.IsCancellationRequested) return;
            plan.Text = "Could not load models. Check the Codex CLI and sign-in.";
            retry = true;
            send.Content = "Retry";
        }
        UpdateState();
    }

    static string Describe(string mode, WarmupRun? run)
    {
        if (run == null) return $"{mode} · No recorded requests";
        var target = run.Options is { } o ? $"{o.Model} · {o.Effort} · " : "";
        return $"{mode} · {run.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}\n{target}{run.Result}";
    }

    public void UpdateState()
    {
        lastAuto.Text = Describe("Automatic", settings.LastAutomatic);
        lastManual.Text = Describe("Manual", settings.LastManual);
        automatic.IsEnabled = !reading.Busy && (settings.CodexWarmup || Choice != null);
        model.IsEnabled = !reading.Busy && models.Length > 0;
        effort.IsEnabled = !reading.Busy && SelectedModel != null;
        send.IsEnabled = !reading.Busy && (retry || !reading.WarmupBlocked && Choice != null);
        plan.IsVisible = !string.IsNullOrEmpty(plan.Text);
        status.Text = reading.WarmupProgress ?? (reading.Busy ? "Checking quota…" :
            reading.Status.Contains("Save failed") ? "Could not save activity." :
            reading.WarmupBlocked ? "Warm-up unavailable while a Codex quota is empty." :
            reading.SuggestWarmup(settings) ? "Warm-up recommended." : "");
        status.IsVisible = status.Text != "";
    }
}
