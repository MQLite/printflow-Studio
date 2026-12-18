using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.App.Resources;
using PrintFlow.Domain.AiDesign;
using PrintFlow.Workflow.AiDesign;

namespace PrintFlow.App.ViewModels.AiDesign;

public sealed class ChatGptPickerViewModel : ObservableObject
{
    private readonly Action selectionChanged;
    private readonly ChatGptModelChoice webpage;
    private IReadOnlyList<ChatGptSelection> options = [];
    private ChatGptSelection? savedDefault;
    private ChatGptModelChoice model;
    private string? level;
    private bool checkedOptions;
    private string? notice;

    internal ChatGptPickerViewModel(bool followUp, Func<CancellationToken, Task> check,
        Func<CancellationToken, Task>? saveDefault, Action selectionChanged)
    {
        this.selectionChanged = selectionChanged;
        model = webpage = new(null, L(followUp ? "FollowSource" : "FollowPage"));
        Models = [webpage];
        CheckCommand = new AsyncRelayCommand(check);
        SaveDefaultCommand = saveDefault is null ? null : new AsyncRelayCommand(saveDefault,
            () => CanSubmit && Selection != savedDefault && !IsUnavailable);
        PresetCommand = new RelayCommand<ChatGptSelection>(preset =>
        {
            if (preset is not null && Presets.Contains(preset)) SetSelection(preset);
        });
    }

    public string Summary => $"ChatGPT · {DescribeSelection()}";
    public string ModelLabel => L("Model");
    public string LevelLabel => L("Level");
    public string CheckLabel => L("CheckConnection");
    public string SaveDefaultLabel => L("SaveDefault");
    public string? SavedDefaultLabel => CanSaveDefault
        ? Format("SavedDefault", savedDefault is { } selection ? Describe(selection) : webpage.Label) : null;
    public bool CanSaveDefault => SaveDefaultCommand is not null;
    public bool HasLevels => model.Value is not null;
    public bool HasChecks => Checks.Count > 0;
    public string? Warning => IsUnavailable ? L("SelectionUnavailable") : null;
    public string? Notice { get => notice; private set => SetProperty(ref notice, value); }
    public IReadOnlyList<ChatGptModelChoice> Models { get; private set; }
    public IReadOnlyList<string> Levels { get; private set; } = [];
    public IReadOnlyList<ChatGptSelection> Presets { get; private set; } = [];
    public IReadOnlyList<ChatGptCheckItem> Checks { get; private set; } = [];
    public IAsyncRelayCommand CheckCommand { get; }
    public IAsyncRelayCommand? SaveDefaultCommand { get; }
    public IRelayCommand<ChatGptSelection> PresetCommand { get; }

    public ChatGptModelChoice Model
    {
        get => model;
        set
        {
            if (value is null || value == model || !Models.Contains(value)) return;
            var available = LevelsFor(value.Value);
            UpdateSelection(value, available.Count == 1 ? available[0] : null);
        }
    }

    public string? Level
    {
        get => level;
        set
        {
            if (value is null || value == level || !Levels.Contains(value)) return;
            UpdateSelection(model, value);
        }
    }

    internal ChatGptSelection? Selection => model.Value is { } selected && level is not null ? new(selected, level) : null;
    internal bool CanSubmit => model.Value is null || (level is not null && !IsUnavailable);
    private bool IsUnavailable => checkedOptions && Selection is { } selection && !options.Contains(selection);

    internal void UseSavedDefault(ChatGptSelection? value)
    {
        savedDefault = value;
        SetSelection(value);
        OnPropertyChanged(nameof(SavedDefaultLabel));
    }

    internal void BeginCheck() => Notice = L("Checking");

    internal void ResetCheck()
    {
        Notice = null;
        ApplyCheck(null, null);
    }

    internal void ResetFollowUp()
    {
        ResetCheck();
        SetSelection(null);
    }

    internal void ApplyCheck(ChatGptDiagnostics? report, string? bridgeFailure)
    {
        checkedOptions = report is { SignedIn: true, Composer: true };
        options = report?.Options.Distinct().ToArray() ?? [];
        RefreshModels();
        Presets = options.Where(IsPreset).ToArray();
        OnPropertyChanged(nameof(Presets));

        Checks = report is null && bridgeFailure is null ? [] :
        [
            new(L("Bridge"), bridgeFailure ?? L("Ready")),
            new(L("Login"), L(report switch
            {
                { SignedIn: true } => "SignedIn",
                { Page: "Unified" or "Legacy" } => "SignInNeeded",
                _ => "Unknown"
            })),
            new(L("Page"), L(report switch
            {
                { Page: "Unified", Composer: true } => "UnifiedReady",
                { Page: "Legacy", Composer: true } => "LegacyReady",
                { Page: "Unified" or "Legacy" } => "ComposerUnavailable",
                _ => "Unknown"
            })),
            new(L("Attachments"), L(report?.Attachments == true ? "Ready" : report?.Composer == true ? "Unavailable" : "Unknown")),
            new(L("Plugin"), L(report?.Plugin switch { true => "Confirmed", false => "Unavailable", _ => "Unknown" })),
            new(L("Receiver"), L(report?.Receiver switch
            {
                "Ready" => "PipeReachable",
                "NotConfigured" => "NotConfigured",
                "WorkTunnelUnavailable" => "TunnelUnavailable",
                "WorkRuntimeStartupFailed" => "ReturnServicesUnavailable",
                null => "Unknown",
                _ => "Unavailable"
            })),
            new(L("Current"), report?.Current is { } current ? Describe(current) : L("Unknown"))
        ];
        Notice = null;
        OnPropertyChanged(nameof(Checks));
        OnPropertyChanged(nameof(HasChecks));
        NotifySelection();
    }

    internal void ShowSaved(bool success) => Notice = L(success ? "DefaultSaved" : "SaveFailed");
    internal void ShowLoadDefaultFailed() => Notice = L("LoadDefaultFailed");

    private void SetSelection(ChatGptSelection? selection) => UpdateSelection(
        selection is null ? webpage : new(selection.Model, selection.Model), selection?.Level);

    private void UpdateSelection(ChatGptModelChoice nextModel, string? nextLevel)
    {
        model = nextModel;
        level = nextLevel;
        RefreshModels();
        NotifySelection();
    }

    private void RefreshModels()
    {
        var names = options.Select(x => x.Model);
        if (model.Value is { } selected) names = names.Append(selected);
        var available = new[] { webpage }.Concat(names.Distinct(StringComparer.Ordinal)
            .Select(name => new ChatGptModelChoice(name, name))).ToArray();
        if (!Models.SequenceEqual(available))
        {
            Models = available;
            OnPropertyChanged(nameof(Models));
        }
        var levels = LevelsFor(model.Value);
        if (level is { } selectedLevel && !levels.Contains(selectedLevel)) levels = [.. levels, selectedLevel];
        if (!Levels.SequenceEqual(levels))
        {
            Levels = levels;
            OnPropertyChanged(nameof(Levels));
        }
    }

    private void NotifySelection()
    {
        OnPropertyChanged(nameof(Model));
        OnPropertyChanged(nameof(Level));
        OnPropertyChanged(nameof(HasLevels));
        OnPropertyChanged(nameof(Warning));
        OnPropertyChanged(nameof(Summary));
        SaveDefaultCommand?.NotifyCanExecuteChanged();
        selectionChanged();
    }

    private string DescribeSelection() => Selection is { } selection ? Describe(selection)
        : model.Value is null ? webpage.Label : Format("ChooseLevel", model.Label);

    private IReadOnlyList<string> LevelsFor(string? selected) => options.Where(x => x.Model == selected)
        .Select(x => x.Level).Distinct(StringComparer.Ordinal).ToArray();

    private static bool IsPreset(ChatGptSelection selection)
    {
        var words = selection.Model.Split([' ', '-', '(', ')'], StringSplitOptions.RemoveEmptyEntries);
        return (words.Contains("Sol", StringComparer.OrdinalIgnoreCase) && Matches(selection.Level, "Instant", "Medium")) ||
            (words.Contains("Astra", StringComparer.OrdinalIgnoreCase) && Matches(selection.Level, "High", "Pro"));
    }

    private static bool Matches(string value, string first, string second) =>
        value.Equals(first, StringComparison.OrdinalIgnoreCase) || value.Equals(second, StringComparison.OrdinalIgnoreCase);

    internal static string Describe(ChatGptSelection selection) => $"{selection.Model} · {selection.Level}";
    internal static string Format(string key, string value) => string.Format(CultureInfo.CurrentCulture, L(key), value);
    internal static string L(string key) => Strings.Resolve("ChatGpt_" + key);
}

public sealed record ChatGptModelChoice(string? Value, string Label);
public sealed record ChatGptCheckItem(string Component, string Status);
