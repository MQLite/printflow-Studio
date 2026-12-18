using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using PrintFlow.Domain.AiDesign;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.AiDesign;
using PrintFlow.NativeHost;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Tests.Unit.AiDesign;
using AiUnit = PrintFlow.Domain.Results.Unit;

namespace PrintFlow.Tests.Integration.AiDesign;

public sealed class AiDesignBridgeLifecycleTests
{
    private static AiDesignBridgeConfiguration Config(string root)=>new(1,"1.0.0",NativeHostBoundaryTests.Origin,root,root,new string('A',64));
    private static NativeMessageEnvelope Hello(string root)=>NativeMessageCodecTests.Message(payload:new{hostVersion="1.0.0",workspaceIdentity=new FileAiDesignRequestStore(root).WorkspaceIdentity,workContractHash=new string('A',64)});
    [Theory]
    [InlineData(null, false)]
    [InlineData("1.0.0", false)]
    [InlineData("1.0.1", true)]
    public async Task Studio_checks_the_live_extension_build_on_the_requested_connection(string? version, bool expected)
    {
        using TempWorkspace root = new();
        using TempWorkspace installation = new();
        var config = Config(root.Root) with { VerifiedWorkContractHash = AiDesignBridgeConfiguration.TextSubmissionTrialContract,
            ChromeProfileDirectory = "Default" };
        string nonce = new('C', 32);
        await using var session = new NativeHostSession(config, config.ExtensionOrigin, installation.Root);
        var hello = NativeMessageCodecTests.Message(payload: new { hostVersion = config.HostVersion, workspaceIdentity = "",
            workContractHash = config.VerifiedWorkContractHash, launchNonce = nonce, extensionVersion = version });
        (await session.HandleAsync(hello, default)).IsSuccess.ShouldBeTrue();
        var channel = new FileAiDesignChannel(config, installation.Root, expectedLaunchNonce: nonce);
        var check = (await channel.CheckAsync(default)).Value;
        check.Available.ShouldBe(expected);
        if (!expected) check.Reason.ShouldBe("WorkExtensionVersionMismatch");
        var other = new FileAiDesignChannel(config, installation.Root, expectedLaunchNonce: new string('D', 32));
        (await other.CheckAsync(default)).Value.Reason.ShouldNotBe("WorkExtensionVersionMismatch");
    }
    private static async Task<AiDesignRequest> Queue(FileAiDesignRequestStore store,Guid connection)
    {
        var d=AiDesignTransitionsTests.Draft();var r=(await store.CreateAsync(d.RequestId,new(d.Prompt,[]),default)).Value;
        return (await store.ChangeAsync(r.Fence,new AiDesignEvent.Queued(Guid.NewGuid(),AiDesignTransitions.NewToken(),Environment.ProcessId,
            System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks,connection),default)).Value;
    }
    [Fact]
    public async Task Retry_replaces_only_old_attempt_mailbox_and_same_attempt_never_replays()
    {
        using TempWorkspace root=new();using TempWorkspace installation=new();await using var session=new NativeHostSession(Config(root.Root),NativeHostBoundaryTests.Origin,installation.Root);
        (await session.HandleAsync(Hello(root.Root),default)).IsSuccess.ShouldBeTrue();var store=new FileAiDesignRequestStore(root.Root);var channel=new FileAiDesignChannel(Config(root.Root),installation.Root);
        var r=await Queue(store,session.ConnectionId);(await channel.EnqueueAsync(r,default)).IsSuccess.ShouldBeTrue();
        (await channel.EnqueueAsync(r,default)).IsFailure.ShouldBeTrue();
        r=(await store.ChangeAsync(r.Fence,new AiDesignEvent.StopAccepted(),default)).Value;
        r=(await store.ChangeAsync(r.Fence,new AiDesignEvent.Queued(Guid.NewGuid(),AiDesignTransitions.NewToken(),Environment.ProcessId,
            System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks,session.ConnectionId),default)).Value;
        (await channel.EnqueueAsync(r,default)).IsSuccess.ShouldBeTrue();
        string path=Path.Combine(root.Root,"AiDesign","Requests",r.RequestId.ToString("D"),"bridge-queue.local.json");
        var saved=JsonSerializer.Deserialize<BridgeQueueEntry>(await File.ReadAllTextAsync(path),NativeMessageCodec.JsonOptions)!;saved.Fence.ShouldBe(r.Fence);
    }

    [Fact]
    public async Task Diagnostic_connection_requires_its_own_nonce_and_leaves_work_port_and_queue_untouched()
    {
        using TempWorkspace workspace = new();
        using TempWorkspace installation = new();
        var config = Config(workspace.Root) with
        {
            VerifiedWorkContractHash = AiDesignBridgeConfiguration.TextSubmissionTrialContract,
            ChromeProfileDirectory = "Default"
        };
        var store = new FileAiDesignRequestStore(workspace.Root);
        string workNonce = new('A', 32);
        string checkNonce = new('B', 32);
        NativeMessageEnvelope TrialHello(string nonce, ChatGptPageDiagnostics? diagnostics = null) =>
            NativeMessageCodecTests.Message(payload: new
            {
                hostVersion = config.HostVersion,
                extensionVersion = AiDesignBridgeConfiguration.WorkExtensionVersion,
                workspaceIdentity = store.WorkspaceIdentity,
                workContractHash = config.VerifiedWorkContractHash,
                launchNonce = nonce,
                diagnostics
            }) with { RequestId = Guid.Empty, AttemptId = Guid.Empty, StateVersion = 0, Token = "" };

        await using var workHost = new NativeHostSession(config, config.ExtensionOrigin, installation.Root);
        (await workHost.HandleAsync(TrialHello(workNonce), default)).IsSuccess.ShouldBeTrue();
        var request = await Queue(store, workHost.ConnectionId);
        var workChannel = new FileAiDesignChannel(config, installation.Root, expectedLaunchNonce: workNonce);
        var checkChannel = new FileAiDesignChannel(config, installation.Root, expectedLaunchNonce: checkNonce);
        using var studio = new ChromeWorkTextSubmission(workspace.Root);
        (await studio.IsReadyAsync(workChannel, default, workHost.ConnectionId)).ShouldBeTrue();
        (await studio.IsReadyAsync(workChannel, default, Guid.NewGuid())).ShouldBeFalse();
        (await studio.IsReadyAsync(checkChannel, default, workHost.ConnectionId)).ShouldBeFalse();
        var chosen = new ChatGptSelection("Thinking", "Extended");
        ChatGptPageDiagnostics expected = new("Unified", true, true, true, null, chosen, [chosen]);

        await using (var checkHost = new NativeHostSession(config, config.ExtensionOrigin, installation.Root))
        {
            var invalid = await checkHost.HandleAsync(TrialHello(checkNonce, expected with { Options = [chosen, chosen] }), default);
            invalid.Failure.TechnicalDetail.ShouldBe("WorkCheckUnavailable");
            (await checkHost.HandleAsync(TrialHello(checkNonce, expected), default)).IsSuccess.ShouldBeTrue();
            var page = (await checkChannel.CheckDiagnosticsAsync(default)).Value;
            page.Page.ShouldBe("Unified");
            page.Plugin.ShouldBeNull();
            page.Current.ShouldBe(chosen);
            page.Options.ShouldBe(new[] { chosen });
            (await workChannel.CheckDiagnosticsAsync(default)).IsFailure.ShouldBeTrue();
            (await checkChannel.CheckAsync(default)).Value.Available.ShouldBeFalse();
            (await workChannel.CheckAsync(default)).Value.ConnectionId.ShouldBe(workHost.ConnectionId);
            var readOnly = await checkHost.HandleAsync(NativeMessageCodecTests.Message("Progress"), default);
            readOnly.Failure.TechnicalDetail.ShouldBe("WorkCheckReadOnly");
            (await store.ReadAsync(request.RequestId, default)).Value.Fence.ShouldBe(request.Fence);
        }
        (await checkChannel.CheckDiagnosticsAsync(default)).IsFailure.ShouldBeTrue();
        (await studio.IsReadyAsync(workChannel, default, workHost.ConnectionId)).ShouldBeTrue();
        (await store.ReadAsync(request.RequestId, default)).Value.Fence.ShouldBe(request.Fence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_model_requires_advertised_selection_support_before_dispatch(bool supportsSelection)
    {
        using TempWorkspace workspace = new();
        using TempWorkspace installation = new();
        var config = Config(workspace.Root);
        await using var host = new NativeHostSession(config, config.ExtensionOrigin, installation.Root);
        var store = new FileAiDesignRequestStore(workspace.Root);
        var hello = NativeMessageCodecTests.Message(payload: new
        {
            hostVersion = config.HostVersion,
            workspaceIdentity = store.WorkspaceIdentity,
            workContractHash = config.VerifiedWorkContractHash,
            supportsChatGptSelection = supportsSelection
        });
        (await host.HandleAsync(hello, default)).IsSuccess.ShouldBeTrue();
        var draft = AiDesignTransitionsTests.Draft();
        var chosen = new ChatGptSelection("Thinking", "Extended");
        var created = (await store.CreateAsync(draft.RequestId, new(draft.Prompt, [])
        {
            RequestedModel = chosen
        }, default)).Value;
        var request = (await store.ChangeAsync(created.Fence, new AiDesignEvent.Queued(Guid.NewGuid(),
            AiDesignTransitions.NewToken(), Environment.ProcessId, 1, host.ConnectionId), default)).Value;
        var channel = new FileAiDesignChannel(config, installation.Root);
        var queued = await channel.EnqueueAsync(request, default);
        if (!supportsSelection)
        {
            queued.Failure.TechnicalDetail.ShouldBe("WorkModelUnavailable");
            File.Exists(Path.Combine(store.RequestsRoot, request.RequestId.ToString("D"), "bridge-queue.local.json")).ShouldBeFalse();
            return;
        }
        queued.IsSuccess.ShouldBeTrue();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var dispatched = new TaskCompletionSource<NativeMessageEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<OperationResult<AiUnit>> Emit(NativeMessageEnvelope frame, CancellationToken _)
        {
            if (frame.Kind == "Request") dispatched.TrySetResult(frame);
            return Task.FromResult(OperationResult.Ok());
        }
        var pump = host.PumpAsync(Emit, timeout.Token);
        try
        {
            var frame = await dispatched.Task.WaitAsync(timeout.Token);
            frame.Payload.GetProperty("selection").Deserialize<ChatGptSelection>(NativeMessageCodec.JsonOptions).ShouldBe(chosen);
        }
        finally
        {
            await timeout.CancelAsync();
            try { await pump; }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task Concurrent_mailbox_reader_observes_only_complete_published_entries()
    {
        using TempWorkspace root=new();using TempWorkspace installation=new();await using var session=new NativeHostSession(Config(root.Root),NativeHostBoundaryTests.Origin,installation.Root);
        (await session.HandleAsync(Hello(root.Root),default)).IsSuccess.ShouldBeTrue();
        var store = new FileAiDesignRequestStore(root.Root);
        var heartbeat = JsonSerializer.Deserialize<AiDesignBridgeConnection>(
            await File.ReadAllTextAsync(Path.Combine(installation.Root, "connection.local.json")), NativeMessageCodec.JsonOptions)!;
        // This bare session publishes Hello but has no heartbeat pump. Mailbox writes use a fixed clock.
        var clock = new FakeTimeProvider(heartbeat.LastSeenUtc);
        var channel = new FileAiDesignChannel(Config(root.Root), installation.Root, clock);
        for(int i=0;i<30;i++)
        {
            var r=await Queue(store,session.ConnectionId);string path=Path.Combine(root.Root,"AiDesign","Requests",r.RequestId.ToString("D"),"bridge-queue.local.json");
            var write=channel.EnqueueAsync(r,default);
            while(!write.IsCompleted)
            {
                if(File.Exists(path))
                {
                    await using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
                    var observed=await JsonSerializer.DeserializeAsync<BridgeQueueEntry>(input,NativeMessageCodec.JsonOptions);observed!.Fence.ShouldBe(r.Fence);
                }
                await Task.Yield();
            }
            var published = await write;
            published.IsSuccess.ShouldBeTrue(published.IsFailure ? published.Failure.TechnicalDetail : null);
            var entry = JsonSerializer.Deserialize<BridgeQueueEntry>(await File.ReadAllTextAsync(path), NativeMessageCodec.JsonOptions);
            entry!.Fence.ShouldBe(r.Fence);
        }

        clock.Advance(TimeSpan.FromSeconds(11));
        (await channel.CheckAsync(default)).Value.Reason.ShouldBe("BridgeDisconnected");
        var stale = await channel.EnqueueAsync(await Queue(store, session.ConnectionId), default);
        stale.IsFailure.ShouldBeTrue();
        stale.Failure.TechnicalDetail.ShouldBe("WorkBridgeUnavailable");
    }
    [Fact]
    public async Task Pump_fault_disconnects_stdio_and_interrupts_owned_request_without_waiting_for_input()
    {
        using TempWorkspace root=new();using TempWorkspace installation=new();using var input=new AnonymousPipeServerStream(PipeDirection.In,HandleInheritability.None);
        using var writer=new AnonymousPipeClientStream(PipeDirection.Out,input.GetClientHandleAsString());using var output=new FailAfterReady();using var cancellation=new CancellationTokenSource();
        var run=Program.RunAsync(input,output,Config(root.Root),NativeHostBoundaryTests.Origin,installation.Root,cancellation.Token);
        AiDesignRequest? r=null;
        try
        {
            (await NativeMessageCodec.WriteAsync(writer,Hello(root.Root),default)).IsSuccess.ShouldBeTrue();
            var channel=new FileAiDesignChannel(Config(root.Root),installation.Root);PrintFlow.Workflow.AiDesign.AiDesignBridgeReadiness? ready=null;
            var until=DateTime.UtcNow.AddSeconds(3);
            while(DateTime.UtcNow<until){var check=await channel.CheckAsync(default);if(check.Value.Available){ready=check.Value;break;}await Task.Delay(10);}
            ready.ShouldNotBeNull();var store=new FileAiDesignRequestStore(root.Root);r=await Queue(store,ready!.ConnectionId);
            (await channel.EnqueueAsync(r,default)).IsSuccess.ShouldBeTrue();
            (await run.WaitAsync(TimeSpan.FromSeconds(3))).ShouldBe(2);
            (await store.ReadAsync(r.RequestId,default)).Value.State.ShouldBe(AiDesignState.Interrupted);
            (await channel.CheckAsync(default)).Value.Available.ShouldBeFalse();
        }
        finally{cancellation.Cancel();writer.Dispose();await run.WaitAsync(TimeSpan.FromSeconds(3));}
    }
    private sealed class FailAfterReady:MemoryStream
    {
        private int _writes;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,CancellationToken cancellationToken=default)
        {if(Interlocked.Increment(ref _writes)>2)throw new IOException("Synthetic stdout failure");return base.WriteAsync(buffer,cancellationToken);}
    }
}
