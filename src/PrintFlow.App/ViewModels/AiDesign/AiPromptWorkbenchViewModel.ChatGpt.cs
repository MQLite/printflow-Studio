using System.Text.Json;
using PrintFlow.App.Resources;
using PrintFlow.Domain.AiDesign;
using PrintFlow.Domain.Settings;
using PrintFlow.Workflow.Ports;

namespace PrintFlow.App.ViewModels.AiDesign;

public sealed partial class AiPromptWorkbenchViewModel
{
    private readonly ISettingsRepository? chatGptSettings;
    private ChatGptSelection? defaultChatGptSelection;

    public ChatGptPickerViewModel GenerationChatGpt { get; }
    public ChatGptPickerViewModel FollowUpChatGpt { get; }
    public bool UsesChatGpt => GenerationProvider == AiDesignProvider.ChatGptWork;

    private async Task RestoreChatGptDefaultAsync(long capturedEpoch, CancellationToken ct)
    {
        if (chatGptSettings is null) return;
        var stored = await chatGptSettings.ReadAsync(SettingKey.ChatGptDefaultSelection, ct);
        if (!IsCurrent(capturedEpoch)) return;
        if (stored.IsFailure)
        {
            GenerationChatGpt.ShowLoadDefaultFailed();
            return;
        }
        try
        {
            var value = stored.Value is { } entry ? JsonSerializer.Deserialize<ChatGptSelection>(entry.Value) : null;
            defaultChatGptSelection = ChatGptSelection.IsValid(value) ? value : null;
            if (value is not null && defaultChatGptSelection is null) GenerationChatGpt.ShowLoadDefaultFailed();
        }
        catch (JsonException)
        {
            defaultChatGptSelection = null;
            GenerationChatGpt.ShowLoadDefaultFailed();
        }
        GenerationChatGpt.UseSavedDefault(defaultChatGptSelection);
    }

    private Task SaveChatGptDefaultAsync(CancellationToken ct) => RunAsync(async () =>
    {
        if (!active || !UsesChatGpt || chatGptSettings is null || !GenerationChatGpt.CanSubmit) return;
        long capturedEpoch = epoch;
        var choice = GenerationChatGpt.Selection;
        var stored = await chatGptSettings.UpsertAsync(
            [SettingEntry.Text(SettingKey.ChatGptDefaultSelection, JsonSerializer.Serialize(choice))], ct);
        if (!IsCurrent(capturedEpoch)) return;
        if (stored.IsSuccess)
        {
            defaultChatGptSelection = choice;
            GenerationChatGpt.UseSavedDefault(choice);
        }
        GenerationChatGpt.ShowSaved(stored.IsSuccess);
    }, ct);

    private Task CheckChatGptAsync(bool followUp, CancellationToken ct) => RunAsync(async () =>
    {
        if (!active || (followUp ? followUpSource is null : !UsesChatGpt)) return;
        long capturedEpoch = epoch;
        var picker = followUp ? FollowUpChatGpt : GenerationChatGpt;
        var source = followUp ? followUpSource : null;
        picker.BeginCheck();
        if (textSubmission is null)
        {
            picker.ApplyCheck(null, Strings.Resolve("AiPrompt_WorkSetup"));
            return;
        }
        try
        {
            var result = await textSubmission.CheckChatGptAsync(source?.Snapshot.WorkConversationId, ct);
            if (!IsCurrent(capturedEpoch) || ct.IsCancellationRequested || (followUp && source != followUpSource)) return;
            if (result.IsSuccess) picker.ApplyCheck(result.Value, null);
            else picker.ApplyCheck(null, ResolveChatGptFailure(result.Failure.TechnicalDetail, "ChatGpt_CheckFailed"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }, default);

    private static string ResolveChatGptFailure(string? detail, string fallback) => Strings.Resolve(detail switch
    {
        "BridgeNotConfigured" or "BridgeRootMismatch" or "WorkContractUnverified" or "BridgeConfigurationChanged" or
            "WorkTrialConfigurationInvalid" => "AiPrompt_WorkSetup",
        "BridgeHandshakeTimedOut" or "ChromeNotFound" or "ChromeLaunchFailed" => "AiPrompt_WorkChromeFailed",
        "WorkModeUnavailable" or "WorkPageUnknown" => "ChatGpt_PageUnknown",
        "WorkComposerChanged" => "ChatGpt_ComposerChanged",
        "WorkAttachmentsUnavailable" => "ChatGpt_AttachmentsUnavailable",
        "WorkFollowUpUnavailable" => "ChatGpt_SourceUnavailable",
        "WorkLoginRequired" => "ChatGpt_LoginRequired",
        "WorkModelUnavailable" => "ChatGpt_ModelUnavailable",
        "WorkExtensionVersionMismatch" => "ChatGpt_ExtensionMismatch",
        "WorkModelChanged" => "ChatGpt_ModelChanged",
        "WorkPluginUnavailable" => "ChatGpt_PluginUnavailable",
        "WorkPromptAttachmentRequired" => "AiPrompt_WorkAttachmentRequired",
        "WorkUploadFailed" or "WorkUploadReceiptInvalid" => "AiPrompt_WorkUploadFailed",
        "WorkRequestActive" => "AiPrompt_WorkActive",
        "WorkReceiverUnavailable" => "AiPrompt_WorkReceiverUnavailable",
        "WorkTunnelUnavailable" => "AiPrompt_WorkTunnelUnavailable",
        "WorkRuntimeStartupFailed" => "AiPrompt_WorkRuntimeStartupFailed",
        "WorkFollowUpBridgeUnavailable" => "WorkTask_FollowUpBridgeUnavailable",
        "WorkResultPromptTooLong" or "WorkPromptRejected" => "WorkTask_FollowUpTooLong",
        _ => fallback
    });
}
