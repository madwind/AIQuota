using static AIQuota.Localization;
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
    readonly ToggleSwitch automatic = new() { OnContent = T("On"), OffContent = T("Off") };
    readonly Button send = new() { Content = T("Warm Up Now"), IsEnabled = false };
    readonly TextBlock plan = Detail(T("Loading available models…"));
    readonly TextBlock activity = Detail("");
    readonly ScrollViewer history;
    WarmupRun[]? displayed;
    readonly TextBlock status = Detail("");
    readonly Settings settings;
    readonly Reading reading;
    readonly WarmupProfile profile;
    WarmupPreferences Preferences
    {
        get => profile.Read(settings);
        set => profile.Write(settings, value);
    }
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
        choices.Children.Add(new StackPanel { Spacing = 4, Children = { Detail(T("Model")), model } });
        var levels = new StackPanel { Spacing = 4, Children = { Detail(T("Reasoning effort")), effort } };
        Grid.SetColumn(levels, 1);
        choices.Children.Add(levels);
        return choices;
    }

    public WarmupWindow(Settings settings, Reading reading, Func<Settings, bool> persist, Action<WarmupOptions> submit)
    {
        this.settings = settings;
        this.reading = reading;
        profile = ((IWarmupProvider)reading.Provider).Profile;
        Title = T(profile.Title);
        Width = 476;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        automatic.IsChecked = Preferences.Enabled;
        send.HorizontalAlignment = HorizontalAlignment.Right;
        send.Classes.Add("accent");
        var header = new DockPanel();
        DockPanel.SetDock(automatic, Dock.Right);
        header.Children.Add(automatic);
        header.Children.Add(Heading(T("Automatic warm-up")));
        history = new ScrollViewer { MaxHeight = 190, Content = activity };
        Content = new ScrollViewer { MaxHeight = 620, Content = new StackPanel
        {
            Margin = new Thickness(22, 14), Spacing = 8,
            Children =
            {
                header,
                Choices(model, effort),
                plan,
                Heading(T("Message")),
                new TextBox { Text = IWarmupProvider.Message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap },
                new Separator(),
                Heading(T("Recent activity")),
                history, status,
                send
            }
        }};
        automatic.IsCheckedChanged += (_, _) => Edited(true);
        model.SelectionChanged += (_, _) =>
        {
            if (restoring || SelectedModel is not { } selected) return;
            var level = model.SelectedIndex == 0 ? null : effort.SelectedItem as string;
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
            var previous = Preferences;
            if (toggle) Preferences = previous with { Enabled = automatic.IsChecked == true };
            else if (Choice is { } choice)
            {
                Preferences = model.SelectedIndex == 0 ? new(previous.Enabled, null, null) : new(previous.Enabled, choice.Model, choice.Effort);
            }
            else return;
            if (!persist(settings))
            {
                Preferences = previous;
                restoring = true;
                try { automatic.IsChecked = previous.Enabled; }
                finally { restoring = false; }
                if (models.Length > 0) SetModels(models);
                plan.Text = T("Could not save changes. Previous settings restored.");
            }
            else if (Choice is { } current)
                plan.Text = model.SelectedIndex == 0 ? $"{T("Current model")} · {current.Model}" : "";
            UpdateState();
        }
        Opened += async (_, _) => await LoadModels();
        Closed += (_, _) => lifetime.Cancel();
        send.Click += async (_, _) =>
        {
            if (retry) { await LoadModels(); return; }
            if (send.IsEnabled && Choice is { } choice) submit(choice);
        };
        UpdateState();
    }

    WarmupModel DefaultModel => profile.DefaultModel(models);
    WarmupModel? SelectedModel => model.SelectedIndex < 0 ? null :
        model.SelectedIndex == 0 ? DefaultModel : models[model.SelectedIndex - 1];

    WarmupOptions? Choice => SelectedModel is { } selected && effort.SelectedItem is string level &&
        selected.Efforts.Contains(level) ? new(selected.Id, level) : null;

    internal void SetModels(WarmupModel[] available)
    {
        models = available;
        restoring = true;
        try
        {
            model.ItemsSource = models.Select(m => m.Id).Prepend(T(profile.AutomaticLabel)).ToArray();
            var id = Preferences.Model;
            var level = id == null ? null : Preferences.Effort;
            var index = id == null ? Array.IndexOf(models, DefaultModel) : Array.FindIndex(models, m => m.Id == id);
            model.PlaceholderText = id;
            model.SelectedIndex = id == null ? 0 : index < 0 ? -1 : index + 1;
            effort.PlaceholderText = level;
            effort.ItemsSource = index < 0 ? Array.Empty<string>() : models[index].Efforts;
            var choice = profile.Select(models, id, level);
            effort.SelectedItem = choice?.Effort;
            plan.Text = choice == null ? T("Selection unavailable. Choose another option to resume.") :
                id == null ? $"{T("Current model")} · {choice.Model}" : "";
        }
        finally { restoring = false; }
        UpdateState();
    }

    async Task LoadModels()
    {
        using var scope = new Log.Scope(Log.Category.Warmup);
        retry = false;
        send.Content = T("Warm Up Now");
        send.IsEnabled = false;
        plan.Text = T("Loading available models…");
        UpdateState();
        var token = lifetime.Token;
        try
        {
            var available = await Task.Run(() => profile.Models(token), token);
            if (!token.IsCancellationRequested) SetModels(available);
        }
        catch (Exception ex)
        {
            Log.Error($"{reading.Provider.DisplayName} model lookup cancelled={token.IsCancellationRequested}", ex);
            if (token.IsCancellationRequested) return;
            plan.Text = T(profile.LoadError);
            retry = true;
            send.Content = T("Retry");
        }
        UpdateState();
    }

    string Describe(WarmupRun run)
    {
        var mode = run.Automatic ? T("Automatic") : T("Manual");
        var target = run.Options is { } o ? $" · {o.Model} · {o.Effort}" : "";
        var details = run.Result.Split(" · Reply: ", 2, StringSplitOptions.None);
        string FormatUsage(string total, string[] counters)
        {
            var breakdown = string.Join(" · ", counters.Chunk(2).Select(pair => $"{T(pair[0])} {pair[1]}"));
            return total + (breakdown.Length == 0 ? "" : $"\n{breakdown}");
        }
        var header = $"{mode} · {run.Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}{target}";
        if (run.Result.Split(" · ") is [var result, var total, .. var counters] &&
            total.EndsWith(" tokens", StringComparison.Ordinal) && counters.Length % 2 == 0)
        {
            return $"{header}\n{T(result)} · {FormatUsage(total, counters)}";
        }
        if (run.Result == "Sending…")
            return $"{header}\n{T("Prompt: ")}{IWarmupProvider.Message}\n{T("Sending…")}";
        if (details.Length != 2 || run.Options is null)
            return $"{header}\n{TranslateStatus(run.Result)}";

        if (details[0].Split(" · ") is [var tokens, .. var counts, var message] &&
            tokens.EndsWith(" tokens", StringComparison.Ordinal) && counts.Length % 2 == 0 &&
            message.StartsWith("Prompt: ", StringComparison.Ordinal))
        {
            header += "\n" + FormatUsage(tokens, counts);
            details[0] = message;
        }
        var prompt = details[0].StartsWith("Prompt: ", StringComparison.Ordinal)
            ? T("Prompt: ") + details[0]["Prompt: ".Length..] : details[0];
        var reply = details[1] is "(no output)" or "(not stored)" ? T(details[1]) : details[1];
        return $"{header}\n{prompt}\n{T("Reply: ")}{reply}";
    }

    public void UpdateState()
    {
        var runs = reading.WarmupHistory;
        if (!reading.AccountKnown)
        {
            displayed = null;
            activity.Text = T("Waiting for account details.");
        }
        else if (displayed != runs)
        {
            displayed = runs;
            activity.Text = displayed.Length == 0 ? T("No recorded requests") :
                string.Join("\n\n", displayed.Select(Describe));
            history.Offset = default;
        }
        var availability = reading.Availability;
        var warming = availability == WarmupStatus.Running;
        automatic.IsEnabled = Preferences.Enabled || Choice != null;
        model.IsEnabled = models.Length > 0;
        effort.IsEnabled = model.SelectedIndex > 0;
        send.IsEnabled = retry ? !warming : availability == WarmupStatus.Ready && Choice != null;
        plan.IsVisible = !string.IsNullOrEmpty(plan.Text);
        status.Text = warming ? "" : (
            reading.WarmupSaveFailed ? T("Could not save settings.") :
            availability == WarmupStatus.Exhausted ? T(profile.ExhaustedMessage) :
            availability == WarmupStatus.QuotaUnavailable ? T("Waiting for current account and quota data.") :
            reading.SuggestWarmup(settings) ? T("Warm-up recommended.") : "");
        status.IsVisible = status.Text != "";
    }
}
