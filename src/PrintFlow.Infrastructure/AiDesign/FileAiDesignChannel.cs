using System.Diagnostics;
using System.IO;
using System.Text.Json;
using PrintFlow.Domain.AiDesign;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.AiDesign;

namespace PrintFlow.Infrastructure.AiDesign;

/// <summary>Local persistent-port handoff. A registry entry alone can never establish channel readiness.</summary>
public sealed class FileAiDesignChannel(AiDesignBridgeConfiguration? configuration,string? installationDirectory=null,TimeProvider? clock=null,string? expectedLaunchNonce=null,
    Func<AiDesignRequest, CancellationToken, Task<OperationResult<string>>>? prepareResult=null):IAiDesignChannel
{
    private readonly string _installation=Path.GetFullPath(installationDirectory??AiDesignBridgeConfiguration.InstallationDirectory);
    private readonly TimeProvider _clock=clock??TimeProvider.System;
    public async Task<OperationResult<AiDesignBridgeReadiness>> CheckAsync(CancellationToken ct)
    {
        if (configuration is null) return Unavailable("BridgeNotConfigured", "");
        var valid = configuration.Validate(configuration.ExtensionOrigin);
        if (valid.IsFailure) return Unavailable(valid.Failure.TechnicalDetail, "");
        var result = await ReadConnectionAsync(configuration, valid.Value, diagnostics: false, ct);
        if (result.IsFailure) return Unavailable(result.Failure.TechnicalDetail, valid.Value);
        var connection = result.Value;
        bool verified = IsVerified(configuration, connection);
        return OperationResult.Ok(new AiDesignBridgeReadiness(verified, 1, configuration.HostVersion,
            configuration.ExtensionOrigin, valid.Value, verified ? null : "WorkContractUnverified",
            connection.ConnectionId, verified && connection.SupportsWorkFollowUp)
        {
            SupportsChatGptSelection = verified && connection.SupportsChatGptSelection
        });
    }

    public async Task<OperationResult<ChatGptPageDiagnostics>> CheckDiagnosticsAsync(CancellationToken ct)
    {
        if (configuration is null || expectedLaunchNonce is null)
            return OperationResult.Fail<ChatGptPageDiagnostics>(FailureCode.AdapterUnavailable, "BridgeNotConfigured");
        var valid = configuration.Validate(configuration.ExtensionOrigin);
        if (valid.IsFailure) return OperationResult.Fail<ChatGptPageDiagnostics>(valid.Failure);
        var result = await ReadConnectionAsync(configuration, valid.Value, diagnostics: true, ct);
        if (result.IsFailure) return OperationResult.Fail<ChatGptPageDiagnostics>(result.Failure);
        return IsVerified(configuration, result.Value) && result.Value.Diagnostics is { } page && page.IsValid()
            ? OperationResult.Ok(page)
            : OperationResult.Fail<ChatGptPageDiagnostics>(FailureCode.AdapterUnavailable, "WorkCheckUnavailable");
    }

    private bool IsVerified(AiDesignBridgeConfiguration config, AiDesignBridgeConnection connection) =>
        config.VerifiedWorkContractHash is not null && connection.WorkContractHash == config.VerifiedWorkContractHash &&
        connection.Available && (expectedLaunchNonce is null || connection.LaunchNonce == expectedLaunchNonce);

    private async Task<OperationResult<AiDesignBridgeConnection>> ReadConnectionAsync(AiDesignBridgeConfiguration config,
        string identity, bool diagnostics, CancellationToken ct)
    {
        try
        {
            string path=Path.Combine(_installation, diagnostics ? ChatGptPageDiagnostics.RecordName : "connection.local.json");
            ReparsePointGuard.RefuseAncestry(path);
            await using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if(input.Length>65536)return ConnectionFailure("BridgeConnectionInvalid");
            var connection=await JsonSerializer.DeserializeAsync<AiDesignBridgeConnection>(input,NativeMessageCodec.JsonOptions,ct);
            if(connection is null||connection.ConnectionId==Guid.Empty||connection.WorkspaceIdentity!=identity||connection.ExtensionOrigin!=config.ExtensionOrigin
                ||connection.ProtocolVersion!=1||connection.HostVersion!=AiDesignBridgeConfiguration.CurrentHostVersion||
                diagnostics != (connection.Diagnostics is not null))return ConnectionFailure("BridgeVersionOrRootMismatch");
            using var process=Process.GetProcessById(connection.ProcessId);
            if(process.HasExited||process.StartTime.ToUniversalTime().Ticks!=connection.ProcessStartUtcTicks||_clock.GetUtcNow()-connection.LastSeenUtc>TimeSpan.FromSeconds(10))return ConnectionFailure("BridgeDisconnected");
            string gatePath=Path.Combine(_installation, diagnostics ? ChatGptPageDiagnostics.LockName : "connection.lock");
            ReparsePointGuard.RefuseAncestry(gatePath);
            bool held;
            try{using var gate=new FileStream(gatePath,FileMode.Open,FileAccess.ReadWrite,FileShare.None);held=false;}
            catch (IOException ex) when ((ex.HResult & 0xFFFF) == 32) { held = true; }
            if (!held) return ConnectionFailure("BridgeDisconnected");
            // An unrelated launch or an expired heartbeat must never trigger a reload.
            if (config.VerifiedWorkContractHash == AiDesignBridgeConfiguration.TextSubmissionTrialContract &&
                expectedLaunchNonce is not null && IsVerified(config, connection) &&
                connection.ExtensionVersion != AiDesignBridgeConfiguration.WorkExtensionVersion)
                return ConnectionFailure("WorkExtensionVersionMismatch");
            return OperationResult.Ok(connection);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {return ConnectionFailure("BridgeDisconnected");}
    }
    public async Task<OperationResult<Unit>> EnqueueAsync(AiDesignRequest request,CancellationToken ct)
    {
        var readiness=await CheckAsync(ct);
        if(readiness.IsFailure||!readiness.Value.Available||configuration is null)return OperationResult.Fail<Unit>(FailureCode.AdapterUnavailable,"WorkBridgeUnavailable");
        if (request.RequestedModel is not null && !readiness.Value.SupportsChatGptSelection)
            return OperationResult.Fail<Unit>(FailureCode.AdapterUnavailable, "WorkModelUnavailable");
        if (request.WorkFollowUp?.ConversationId is not null && (!readiness.Value.SupportsWorkFollowUp || prepareResult is null))
            return OperationResult.Fail<Unit>(FailureCode.AdapterUnavailable, "WorkFollowUpBridgeUnavailable");
        var store=new FileAiDesignRequestStore(configuration.WorkspaceRoot);var read=await store.ReadAsync(request.RequestId,ct);
        if(read.IsFailure||!FileAiDesignRequestStore.Matches(read.Value,request.Fence)||request.State!=AiDesignState.Queued||request.ConnectionId!=readiness.Value.ConnectionId
            ||request.WorkspaceIdentity!=readiness.Value.WorkspaceIdentity)return OperationResult.Fail<Unit>(FailureCode.PreconditionNotMet,"BridgeFenceMismatch");
        try
        {
            string path=Path.Combine(store.RequestsRoot,request.RequestId.ToString("D"),"bridge-queue.local.json");ReparsePointGuard.RefuseAncestry(path);
            string gatePath=Path.Combine(Path.GetDirectoryName(path)!,".bridge-queue.lock");ReparsePointGuard.RefuseAncestry(gatePath);
            await using var gate=new FileStream(gatePath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            if(File.Exists(path))
            {
                await using var previous=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                if(previous.Length>65536)return OperationResult.Fail<Unit>(FailureCode.PreconditionNotMet,"BridgeQueueInvalid");
                var old=await JsonSerializer.DeserializeAsync<BridgeQueueEntry>(previous,NativeMessageCodec.JsonOptions,ct);
                if(old is null||old.Fence.RequestId!=request.RequestId||old.WorkspaceIdentity!=request.WorkspaceIdentity)return OperationResult.Fail<Unit>(FailureCode.PreconditionNotMet,"BridgeQueueInvalid");
                if(old.Fence.AttemptId==request.AttemptId)return OperationResult.Fail<Unit>(FailureCode.PreconditionNotMet,"BridgeAttemptAlreadyQueued");
            }
            string? uploadTicket = null;
            if (prepareResult is not null)
            {
                var prepared = await prepareResult(request, ct);
                if (prepared.IsFailure) return OperationResult.Fail<Unit>(prepared.Failure);
                uploadTicket = prepared.Value;
                if (!WorkResultPrompt.IsTicket(uploadTicket) || WorkResultPrompt.Append(request, uploadTicket).Length > 100000)
                    return OperationResult.Fail<Unit>(FailureCode.PreconditionNotMet, "WorkResultPromptTooLong");
            }
            using var staged=AiDesignOwnedStagingFiles.CreateRequest(configuration.WorkspaceRoot,request.RequestId,AiDesignOwnedStagingFiles.RequestPurpose.BridgeQueue);
            await JsonSerializer.SerializeAsync(staged.Output,new BridgeQueueEntry(request.Fence,request.ConnectionId!.Value,request.WorkspaceIdentity,uploadTicket),NativeMessageCodec.JsonOptions,ct);
            await staged.PublishAsync(ct);
            return OperationResult.Ok();
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or OperationCanceledException)
        {return OperationResult.Fail<Unit>(FailureCode.AdapterUnavailable,"BridgeQueueFailed");}
    }
    // Success here means actual page-level stop confirmation. A local queue write, protocol Ack,
    // registry record or disconnected port cannot supply that evidence. T07 will provide the adapter.
    public Task<OperationResult<Unit>> StopAsync(AiDesignFence fence,CancellationToken ct)
        =>Task.FromResult(OperationResult.Fail<Unit>(FailureCode.AdapterUnavailable,"RemoteStopUnverified"));
    private OperationResult<AiDesignBridgeReadiness> Unavailable(string reason,string identity)=>OperationResult.Ok(new AiDesignBridgeReadiness(false,
        configuration?.ProtocolVersion??1,configuration?.HostVersion??AiDesignBridgeConfiguration.CurrentHostVersion,configuration?.ExtensionOrigin??"",identity,reason));
    private static OperationResult<AiDesignBridgeConnection> ConnectionFailure(string reason) =>
        OperationResult.Fail<AiDesignBridgeConnection>(FailureCode.AdapterUnavailable, reason);
}
public sealed record BridgeQueueEntry(AiDesignFence Fence,Guid ConnectionId,string WorkspaceIdentity,string? WorkResultUploadTicket=null);
