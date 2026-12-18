using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PrintFlow.App.Navigation;
using PrintFlow.App.Resources;
using PrintFlow.Domain.AiDesign;
using PrintFlow.Domain.AiDesign.Authoring;
using PrintFlow.Domain.Results;
using PrintFlow.Workflow.AiDesign;
using PrintFlow.Workflow.AiDesign.Authoring;
using PrintFlow.Workflow.AiDesign.Memorial;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.App.ViewModels.AiDesign;

/// <summary>One editable draft. Module commands own persistence; this host retains unsaved UI text.</summary>
public sealed partial class AiPromptWorkbenchViewModel : ObservableObject, IAiAuthoringCloseGuard, IEntryScreenLifetime
{
    private readonly AiAuthoringModule module;
    private readonly AiTemplateCatalog catalog;
    private readonly IAiAuthoringAssetPreview preview;
    private readonly IFilePicker picker;
    private readonly IAiPromptClipboard clipboard;
    private readonly AiMemorialServices? memorial;
    private readonly IAiDesignTextSubmission? textSubmission;
    private readonly IAiDesignApiGeneration? apiGeneration;
    private readonly IAiDesignApiConsent? apiConsent;
    private readonly SemaphoreSlim operations = new(1, 1);
    private long epoch, editGeneration;
    private bool active, busy;
    private AiAuthoringDraft? draft;
    private bool hasOutdatedMemorialSpecification;
    private AiPromptDocument document = new([]);
    private AiPromptDocument generatedDocument = new([]);
    private string? error, status;
    private AiTemplateRef? pendingTemplate;
    private long? pendingRestore;
    private bool changePending;
    private AiTemplateEditorViewModel? templateEditor;

    public AiAuthoringDraft? Draft
    {
        get => draft;
        private set
        {
            bool changedOwner = draft?.Id != value?.Id;
            hasOutdatedMemorialSpecification = value is not null && PromptDocumentComposer.HasOutdatedProductSpecification(value);
            if (!SetProperty(ref draft, value)) return;
            OnPropertyChanged(nameof(RequiresSpecificationUpdate));
            AutoGenerateCommand.NotifyCanExecuteChanged();
            if (changedOwner)
            {
                GenerationChatGpt.UseSavedDefault(defaultChatGptSelection);
                ResetMemorialLayoutEditor(); ResetMemorialResult(); ResetWorkCard();
            }
            else NotifyMemorial();
        }
    }
    public AiPromptDocument Document
    {
        get => document;
        set
        {
            var frozen = AiAuthoringSnapshots.Document(value);
            if (document.Parts.SequenceEqual(frozen.Parts)) return;
            document = frozen; Edited(); RefreshExport(); OnPropertyChanged();
        }
    }
    public ObservableCollection<AiPromptFieldInput> Fields { get; } = [];
    public ObservableCollection<AiPromptPhotoSlot> Photos { get; } = [];
    public IEnumerable<AiPromptPhotoSlot> ActivePhotoSlots
    {
        get
        {
            var slots = Document.Parts.OfType<AiImagePart>().Select(x => x.SlotId).ToHashSet(StringComparer.Ordinal);
            return Photos.Where(x => slots.Contains(x.SlotId));
        }
    }
    public IReadOnlyList<AiTemplateDefinition> Templates { get; private set; } = [];
    public IReadOnlyList<AiDesignAttachment> AttachmentManifest { get; private set; } = [];
    public IReadOnlyList<AiAuthoringIssue> Issues { get; private set; } = [];
    public IReadOnlyList<AiAuthoringDraft> History { get; private set; } = [];
    public IReadOnlyDictionary<string, string> ReferenceLabels { get; private set; } = new Dictionary<string, string>();
    public AiPromptPhotoSlot? ExpandedPhoto { get; private set; }
    public AiTemplateEditorViewModel? TemplateEditor { get => templateEditor; private set => SetProperty(ref templateEditor, value); }
    public bool IsChangePending { get => changePending; private set => SetProperty(ref changePending, value); }
    public bool IsBusy
    {
        get => busy;
        private set
        {
            SetProperty(ref busy, value);
            OnPropertyChanged(nameof(CanEdit));
            AddReferenceCommand.NotifyCanExecuteChanged();
            NotifyWorkActions();
            NotifyMemorial();
        }
    }
    public bool CanEdit => !IsBusy && !isClosing;
    public bool HasUnsavedChanges => Draft is not null && (!Document.Parts.SequenceEqual(Draft.FinalDocument.Parts) ||
        Fields.Any(x => !x.IsReadOnly && x.Value != Draft.Fields.GetValueOrDefault(x.Key, x.InitialValue)) || HasUnsavedPreservationChanges || memorialLayoutDirty);
    private bool HasOutdatedMemorialSpecification => hasOutdatedMemorialSpecification;
    public bool RequiresSpecificationUpdate => HasOutdatedMemorialSpecification;
    public string? Error { get => error; private set => SetProperty(ref error, value); }
    public string? Status { get => status; private set => SetProperty(ref status, value); }
    public string? PromptNotice
    {
        get
        {
            if (Draft is null) return null;
            if (HasOutdatedMemorialSpecification) return L("OutdatedPromptSpecification");
            return PromptFieldSynchronization.ContentEquals(Document, generatedDocument) ? null : Strings.AiPrompt_ManualNotice;
        }
    }
    public IAsyncRelayCommand SaveInstanceTemplateCommand { get; }
    public IAsyncRelayCommand ComposeCommand { get; }
    public IAsyncRelayCommand CopyCommand { get; }
    public IAsyncRelayCommand AutoGenerateCommand { get; }
    public IAsyncRelayCommand SaveDraftCommand { get; }
    public IAsyncRelayCommand EditTemplateCommand { get; }
    public IAsyncRelayCommand<string> PickSlotImageCommand { get; }
    public IAsyncRelayCommand ConfirmChangeCommand { get; }
    public IRelayCommand CancelChangeCommand { get; }
    public IAsyncRelayCommand<AiTemplateDefinition> SelectTemplateCommand { get; }
    public IAsyncRelayCommand RefreshHistoryCommand { get; }
    public IAsyncRelayCommand<AiAuthoringDraft> RestoreHistoryCommand { get; }
    public IAsyncRelayCommand<AiPromptPhotoSlot> RemovePhotoCommand { get; }
    public IAsyncRelayCommand<AiPromptPhotoSlot> ReusePhotoCommand { get; }
    public IRelayCommand ChooseReferenceImageCommand { get; }
    public IRelayCommand DiscardReferenceCommand { get; }
    public IAsyncRelayCommand AddReferenceCommand { get; }
    public IRelayCommand<AiPromptPhotoSlot> ExpandPhotoCommand { get; }
    public IRelayCommand ClosePhotoCommand { get; }
    public IAsyncRelayCommand CloseTemplateCommand { get; }

    public AiPromptWorkbenchViewModel(AiAuthoringModule module, AiTemplateCatalog catalog, IAiAuthoringAssetPreview preview,
        IFilePicker picker, IAiPromptClipboard clipboard, IAiDraftLeavePrompt? leavePrompt = null, INavigationService? navigation = null,
        AiMemorialServices? memorial = null, IAiDesignTextSubmission? textSubmission = null,
        IWorkTaskQuery? workTasks = null, WorkTaskTracker? workTracker = null,
        PrintFlow.Workflow.Services.IArtefactPreviewService? workPreviews = null, IWorkConversationLauncher? workLauncher = null,
        IAiDesignApiGeneration? apiGeneration = null, IAiDesignApiConsent? apiConsent = null,
        ICloudDesignPdfExport? pdfExport = null, ICloudDesignPdfSavePicker? pdfPicker = null,
        ISettingsRepository? chatGptSettings = null)
    {
        this.module = module; this.catalog = catalog; this.preview = preview; this.picker = picker; this.clipboard = clipboard;
        this.leavePrompt = leavePrompt; this.navigation = navigation;
        this.memorial = memorial;
        this.textSubmission = textSubmission;
        this.apiGeneration = apiGeneration;
        this.apiConsent = apiConsent;
        this.pdfExport = pdfExport;
        this.pdfPicker = pdfPicker;
        this.workTasks = workTasks; this.workTracker = workTracker; this.workPreviews = workPreviews;
        this.workLauncher = workLauncher;
        this.chatGptSettings = chatGptSettings;
        GenerationChatGpt = new(false, ct => CheckChatGptAsync(false, ct),
            chatGptSettings is null ? null : SaveChatGptDefaultAsync, () => AutoGenerateCommand!.NotifyCanExecuteChanged());
        FollowUpChatGpt = new(true, ct => CheckChatGptAsync(true, ct), null, () => SubmitFollowUpCommand!.NotifyCanExecuteChanged());
        OpenWorkResultPreviewCommand = new AsyncRelayCommand(OpenWorkResultPreviewAsync);
        CloseWorkResultPreviewCommand = new RelayCommand(CloseWorkPreview);
        CopyOpenAiResponseIdCommand = new RelayCommand(CopyOpenAiResponseId);
        SaveCloudPdfCommand = new AsyncRelayCommand(SaveCloudPdfAsync);
        RegenerateInWorkCommand = new AsyncRelayCommand(RegenerateInWorkAsync);
        SubmitFollowUpCommand = new AsyncRelayCommand(SubmitFollowUpAsync, CanSubmitFollowUp);
        CloseFollowUpEditorCommand = new RelayCommand(CloseFollowUpEditor);
        ViewWorkCommand = new RelayCommand(() => { if (WorkCard?.OpenWork(workLauncher) == false) Error = Strings.Resolve("WorkTask_OpenFailed"); });
        ReturnHomeCommand = new AsyncRelayCommand(async () => { if (this.navigation is not null) await this.navigation.GoHomeAsync(default); });
        ShowSavedDraftsCommand = new AsyncRelayCommand(async () => await RunAsync(async () => { await ListSavedDraftsCoreAsync(default); }, default));
        OpenSavedDraftCommand = new AsyncRelayCommand<AiSavedDraftChoice>(OpenSavedDraftAsync);
        CloseSavedDraftsCommand = new AsyncRelayCommand(async () =>
        { if (Draft is null && navigation is not null) await navigation.GoHomeAsync(default); else if (Draft is not null) IsSavedDraftsVisible = false; });
        InitializeTemplateCommands();
        InitializeDetailedCommands();
        InitializeMemorialLayoutCommands();
        InitializeMemorialResultCommands();
        ComposeCommand = new AsyncRelayCommand(() => ComposeAsync(false, default));
        CopyCommand = new AsyncRelayCommand(CopyAsync);
        ShowWorkTasksCommand = new AsyncRelayCommand(async ct =>
        {
            if (this.navigation is IAiDesignNavigation ai) await ai.GoToAiWorkTasksAsync(Draft?.Id, ct);
        });
        ContinueWorkResultCommand = new AsyncRelayCommand(ContinueWorkResultAsync);
        AutoGenerateCommand = new AsyncRelayCommand(GenerateAsync,
            () => CanEdit && Draft is not null && !IsWaitingForWorkResult && !isLoadingWorkCard && !workCardUnavailable &&
                (!UsesChatGpt || GenerationChatGpt.CanSubmit));
        CancelOpenAiGenerationCommand = new RelayCommand(AutoGenerateCommand.Cancel);
        StopReceivingCommand = new AsyncRelayCommand(StopReceivingAsync);
        SaveDraftCommand = new AsyncRelayCommand(async () => { await FlushAsync(default); });
        EditTemplateCommand = new AsyncRelayCommand(EditTemplateAsync);
        SaveInstanceTemplateCommand = new AsyncRelayCommand(SaveInstanceTemplateAsync);
        PickSlotImageCommand = new AsyncRelayCommand<string>(PickSlotImageAsync);
        ConfirmChangeCommand = new AsyncRelayCommand(ConfirmChangeAsync);
        CancelChangeCommand = new RelayCommand(ClearPending);
        SelectTemplateCommand = new AsyncRelayCommand<AiTemplateDefinition>(async value =>
        { if (value is not null) await SelectTemplateAsync(value.Reference, false, default); });
        RefreshHistoryCommand = new AsyncRelayCommand(() => RefreshHistoryAsync(default));
        RestoreHistoryCommand = new AsyncRelayCommand<AiAuthoringDraft>(async value =>
        {
            if (value is null || (await FlushAsync(default)).IsFailure) return;
            pendingRestore = value.Revision; pendingTemplate = null; IsChangePending = true;
        });
        RemovePhotoCommand = new AsyncRelayCommand<AiPromptPhotoSlot>(async value =>
        { if (value?.Asset is { } asset) await EditAsync(new AiAuthoringEdit.RemoveImage(asset.Id)); });
        ReusePhotoCommand = new AsyncRelayCommand<AiPromptPhotoSlot>(async value =>
        { if (value?.SelectedAsset is { } asset) await EditAsync(new AiAuthoringEdit.BindExistingImage(value.SlotId, asset.Id)); });
        ChooseReferenceImageCommand = new RelayCommand(ChooseReferenceImage);
        DiscardReferenceCommand = new RelayCommand(ResetPendingReference);
        AddReferenceCommand = new AsyncRelayCommand(AddReferenceAsync, CanAddReference);
        ExpandPhotoCommand = new RelayCommand<AiPromptPhotoSlot>(value => { ExpandedPhoto = value; OnPropertyChanged(nameof(ExpandedPhoto)); });
        ClosePhotoCommand = new RelayCommand(() => { ExpandedPhoto = null; OnPropertyChanged(nameof(ExpandedPhoto)); });
        CloseTemplateCommand = new AsyncRelayCommand(async () =>
        { if (TemplateEditor?.HasUnsavedChanges != true || await RequestCloseAsync(default)) TemplateEditor = null; });
    }

    public async Task OpenAsync(Guid? draftId, CancellationToken ct)
    {
        long opening = ++epoch; active = true;
        SubscribeToWorkResults();
        await RunAsync(async () =>
        {
            if (Draft is not null && HasUnsavedChanges && (await FlushCoreAsync(ct)).IsFailure) return;
            if (!IsCurrent(opening)) return;
            var library = await catalog.ReadLibraryAsync(ct);
            if (library.IsFailure) { await ShowRecoveryAfterOpenFailureAsync(ct); return; }
            SetTemplates(library.Value);
            var result = draftId is { } id ? await module.ReadAsync(id, ct) :
                await module.CreateAsync(Templates.Single(x => x.Reference.Id == library.Value.DefaultId).Reference, ct);
            if (result.IsFailure) { await ShowRecoveryAfterOpenFailureAsync(ct); return; }
            if (!IsCurrent(opening)) return;
            await RestoreChatGptDefaultAsync(opening, ct);
            if (!IsCurrent(opening)) return;
            ClearPending(); TemplateEditor = null; History = []; OnPropertyChanged(nameof(History));
            ResetMemorialLayoutEditor(); ResetMemorialResult();
            await PresentAsync(result.Value, ct);
        }, ct);
    }

    public void Deactivate()
    {
        active = false; epoch++; ClearPending();
        UnsubscribeFromWorkResults();
        ResetPendingReference();
        GenerationChatGpt.CheckCommand.Cancel();
        GenerationChatGpt.SaveDefaultCommand?.Cancel();
        if (CanCancelOpenAiGeneration) CancelOpenAiGenerationCommand.Execute(null);
        ResetWorkCard();
        CancelMemorialTaskCommand.Execute(null);
        ResetMemorialLayoutEditor(); ResetMemorialResult();
    }
    private bool IsCurrent(long capturedEpoch) => active && epoch == capturedEpoch;
    private void Edited()
    {
        editGeneration++; Status = null; ClearPending(); ClearMemorialConversion();
        OnPropertyChanged(nameof(HasUnsavedChanges)); OnPropertyChanged(nameof(PromptNotice)); NotifyDetailed();
    }
    internal void PreservationEdited() => Edited();
    private void FieldEdited(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AiPromptFieldInput.Value) || Draft is null) return;
        var values = Fields.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var next = PromptDocumentComposer.Compose(Draft.TemplateSnapshot, values).Document;
        var previous = generatedDocument;
        generatedDocument = next;
        if (!PromptFieldSynchronization.ContentEquals(previous, next))
        {
            var updated = PromptFieldSynchronization.Update(Document, previous, next);
            if (!Document.Parts.SequenceEqual(updated.Parts))
            {
                Document = updated;
                return;
            }
        }
        Edited();
    }
    private void ClearPending() { IsChangePending = false; pendingTemplate = null; pendingRestore = null; }
    private static OperationResult<AiAuthoringDraft> Refused() => OperationResult.Fail<AiAuthoringDraft>(FailureCode.PreconditionNotMet, "Draft is unavailable or changed; retry the action.");

    public Task<OperationResult<AiAuthoringDraft>> FlushAsync(CancellationToken ct) => FlushAsync(ct, saveLayout: true);

    private async Task<OperationResult<AiAuthoringDraft>> FlushAsync(CancellationToken ct, bool saveLayout)
    {
        var result = Refused();
        await RunAsync(async () => { result = await FlushCoreAsync(ct, saveLayout); }, ct);
        return result;
    }
    private async Task<OperationResult<AiAuthoringDraft>> FlushCoreAsync(CancellationToken ct, bool saveLayout = true)
    {
        if (Draft is null || !active) return Refused();
        long generation = editGeneration, capturedEpoch = epoch;
        var capturedDocument = Document;
        var fields = Fields.Where(x => !x.IsReadOnly && x.Value != Draft.Fields.GetValueOrDefault(x.Key, x.InitialValue))
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var rules = PreservationChecks.Where(x => x.IsEdited).Select(x => x.Rule).ToArray();
        if (fields.Count > 0 || !Draft.FinalDocument.Parts.SequenceEqual(capturedDocument.Parts))
        {
            var saved = await ApplyCoreAsync(new AiAuthoringEdit.SaveWorkbench(fields, capturedDocument), ct);
            if (saved.IsFailure) return saved;
        }
        foreach (var rule in rules)
        {
            if (!IsCurrent(capturedEpoch)) return Refused();
            if (Draft.Preservation.Contains(rule)) continue;
            var saved = await ApplyCoreAsync(new AiAuthoringEdit.SetPreservation(rule), ct);
            if (saved.IsFailure) return saved;
        }
        if (saveLayout && memorialLayoutDirty)
        {
            var saved = await SaveMemorialLayoutCoreAsync(ct);
            if (saved.IsFailure) return saved;
        }
        OnPropertyChanged(nameof(HasUnsavedChanges));
        if (!IsCurrent(capturedEpoch) || generation != editGeneration) { Error = Strings.AiPrompt_Changed; return Refused(); }
        RefreshExport(); Status = memorialLayoutDirty ? null : Strings.AiPrompt_Saved;
        NotifyDetailed();
        return OperationResult.Ok(Draft);
    }
    private async Task<OperationResult<AiAuthoringDraft>> ApplyCoreAsync(AiAuthoringEdit edit, CancellationToken ct)
    {
        if (Draft is null) return Refused();
        var saved = await module.ApplyAsync(Draft.Id, Draft.Revision, edit, ct);
        if (saved.IsFailure) { Status = null; Error = Strings.AiPrompt_SaveFailed; return saved; }
        if (saved.Value.Template != Draft.Template) editingTemplate = null;
        Draft = saved.Value; OnPropertyChanged(nameof(PromptNotice));
        return saved;
    }
    private async Task RunAsync(Func<Task> action, CancellationToken ct)
    {
        try
        {
            await operations.WaitAsync(ct);
            try { IsBusy = true; Error = null; await action(); }
            finally { IsBusy = false; operations.Release(); }
        }
        catch (OperationCanceledException) { Error = Strings.AiPrompt_SaveFailed; }
    }

    private async Task PresentAsync(AiAuthoringDraft value, CancellationToken ct)
    {
        long capturedEpoch = epoch;
        if (Draft?.Id != value.Id)
        {
            ResetPendingReference();
            Status = null;
        }
        if (Draft?.Id != value.Id || Draft.Template != value.Template) editingTemplate = null;
        bool changedDraft = Draft?.Id != value.Id;
        Draft = value;
        if (changedDraft || WorkCard is null) QueueWorkCardRefresh();
        generatedDocument = PromptDocumentComposer.Compose(value.TemplateSnapshot, value.Fields).Document;
        document = value.FinalDocument;
        if (!value.IsManuallyEdited && !HasOutdatedMemorialSpecification &&
            !PromptFieldSynchronization.ContentEquals(document, generatedDocument))
            document = PromptFieldSynchronization.Update(document, document, generatedDocument);
        foreach (var input in Fields) input.PropertyChanged -= FieldEdited;
        Fields.Clear();
        foreach (var definition in value.TemplateSnapshot.Fields.Where(x => x.Kind != AiTemplateFieldKind.ImageReference))
        {
            string? specification = MemorialLayoutModule.FixedPromptSpecification(value.Product, definition);
            var input = new AiPromptFieldInput(definition, specification ?? value.Fields.GetValueOrDefault(definition.Key, definition.DefaultValue ?? ""),
                isReadOnly: specification is not null);
            input.PropertyChanged += FieldEdited; Fields.Add(input);
            if (definition.Kind == AiTemplateFieldKind.OptionalDateLine)
            {
                string labelKey = AiTemplateMetadata.LabelKey(value.TemplateSnapshot, definition);
                var label = new AiPromptFieldInput(definition with { Key = labelKey }, value.Fields.GetValueOrDefault(labelKey, definition.DateLabel ?? ""), false, definition.Key);
                label.PropertyChanged += FieldEdited; Fields.Add(label);
            }
            if (AiAuthoringConfirmationRules.IsDate(definition))
            {
                string formatKey = AiTemplateMetadata.FormatKey(value.TemplateSnapshot, definition);
                var format = new AiPromptFieldInput(definition with { Key = formatKey }, value.Fields.GetValueOrDefault(formatKey, ""), true, definition.Key);
                format.PropertyChanged += FieldEdited; Fields.Add(format);
            }
        }
        RefreshFieldOptions();
        OnPropertyChanged(nameof(Document));
        Photos.Clear(); ExpandedPhoto = null; OnPropertyChanged(nameof(ExpandedPhoto));
        foreach (var slot in value.Slots)
        {
            var assetId = value.Bindings.SingleOrDefault(x => x.SlotId == slot.SlotId)?.AssetId;
            Photos.Add(new(slot, value.Assets.SingleOrDefault(x => x.Id == assetId), value.Assets));
        }
        RefreshExport(); OnPropertyChanged(nameof(HasUnsavedChanges)); OnPropertyChanged(nameof(PromptNotice));
        await WorkCardRefresh;
        RefreshDetailed();
        foreach (var photo in Photos.ToArray())
        {
            if (photo.Asset is not { } asset) continue;
            var loaded = await preview.LoadAsync(value.Id, asset, ct);
            if (!IsCurrent(capturedEpoch) || Draft.Id != value.Id || Draft.Revision != value.Revision) return;
            if (loaded.IsSuccess) photo.Preview = loaded.Value;
            else photo.PreviewError = Strings.AiPrompt_PreviewFailed;
        }
        NotifyMemorial();
    }
    private void RefreshExport()
    {
        if (Draft is null) return;
        var exported = module.Export(Draft with { FinalDocument = Document });
        AttachmentManifest = exported.RequiredAttachments; Issues = exported.Issues;
        ReferenceLabels = Draft.Slots.ToDictionary(slot => slot.SlotId, slot =>
        {
            var assetId = Draft.Bindings.SingleOrDefault(x => x.SlotId == slot.SlotId)?.AssetId;
            var asset = Draft.Assets.SingleOrDefault(x => x.Id == assetId);
            return slot.Role + " · " + (asset?.UploadName ?? Strings.AiPrompt_ChoosePhoto);
        }, StringComparer.Ordinal);
        OnPropertyChanged(nameof(ReferenceLabels)); OnPropertyChanged(nameof(AttachmentManifest)); OnPropertyChanged(nameof(Issues));
        OnPropertyChanged(nameof(ActivePhotoSlots));
    }
    private void SetTemplates(AiTemplateLibrary library)
    {
        var byId = library.Templates.ToDictionary(x => x.Reference.Id, StringComparer.Ordinal);
        Templates = Array.AsReadOnly(library.OrderedIds.Select(id => byId[id]).ToArray());
        DefaultTemplateName = byId[library.DefaultId].Content.Name;
        FavoriteTemplateNames = string.Join(" · ", library.FavoriteIds.Select(id => byId[id].Content.Name));
        OnPropertyChanged(nameof(DefaultTemplateName)); OnPropertyChanged(nameof(FavoriteTemplateNames));
        OnPropertyChanged(nameof(Templates)); RefreshTemplateChoices();
    }
}

public sealed class AiPromptFieldInput(AiTemplateField definition, string initialValue, bool isDateFormat = false,
    string? dateFieldKey = null, bool isReadOnly = false) : ObservableObject
{
    private string value = initialValue;
    public string Key => definition.Key;
    public AiTemplateSemantic Semantic => definition.Semantic;
    public bool Required => definition.Required;
    public string WorkbenchLabel => definition.Semantic switch
    {
        AiTemplateSemantic.Name => Strings.Resolve("AiPrompt_ShortName"),
        AiTemplateSemantic.BirthDate => Strings.Resolve("AiPrompt_ShortBirth"),
        AiTemplateSemantic.DeathDate => Strings.Resolve("AiPrompt_ShortDeath"),
        _ => definition.Key
    };
    public string WorkbenchAutomationId => "AiPrompt.Field." + Key;
    public string Label => dateFieldKey is not null && !isDateFormat ? dateFieldKey + " · " + Strings.AiPrompt_DateLabel : definition.Semantic switch
    {
        AiTemplateSemantic.Name => Strings.AiPrompt_NameField,
        AiTemplateSemantic.BirthDate => Strings.AiPrompt_BirthField,
        AiTemplateSemantic.DeathDate => Strings.AiPrompt_DeathField,
        _ => definition.Key
    };
    public string InitialValue { get; } = initialValue;
    public bool IsDateFormat => isDateFormat;
    public bool IsReadOnly => isReadOnly;
    public string? DateFieldKey => dateFieldKey;
    public string Value { get => value; set { if (!IsReadOnly) SetProperty(ref this.value, value); } }
}

public sealed class AiPromptPhotoSlot(AiReferenceSlot slot, AiDesignAttachment? asset, IReadOnlyList<AiDesignAttachment> available) : ObservableObject
{
    private DecodedPreview? preview;
    private string? previewError;
    public string SlotId => slot.SlotId;
    public string Role => slot.Role;
    public AiDesignAttachment? Asset => asset;
    public string FileName => asset?.OriginalName ?? Strings.AiPrompt_ChoosePhoto;
    public IReadOnlyList<AiDesignAttachment> AvailableAssets => available;
    public AiDesignAttachment? SelectedAsset { get; set; }
    public DecodedPreview? Preview { get => preview; set => SetProperty(ref preview, value); }
    public string? PreviewError { get => previewError; set => SetProperty(ref previewError, value); }
}
