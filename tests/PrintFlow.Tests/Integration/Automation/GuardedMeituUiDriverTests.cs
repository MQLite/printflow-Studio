using Microsoft.Extensions.Time.Testing;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Adapters.Meitu;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Tests.Fixtures;

namespace PrintFlow.Tests.Integration.Automation;

// The `Unit` result type, aliased inside the namespace: `PrintFlow.Tests.Unit` is a namespace
// in this assembly, and an enclosing namespace wins over a compilation-unit alias.
using Unit = PrintFlow.Domain.Results.Unit;

/// <summary>
/// The rule the whole epic exists for: verify the target, then act — never act, then verify
/// (Epic 11300 Part A §3, §10, §19, §25).
/// </summary>
/// <remarks>
/// Every negative case here asserts on a <i>recorder</i> being empty rather than only on the
/// failure code. A failure code proves PrintFlow reported a problem; an empty recorder proves it
/// did not first send a keystroke into someone else's window and report the problem afterwards.
/// That distinction is the entire difference between this slice and the incident that motivated
/// it.
/// </remarks>
public sealed class GuardedMeituUiDriverTests
{
    private static readonly MeituAutomationOptions FastOptions = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(5),
        ActivationTimeout = TimeSpan.FromMilliseconds(60),
        DialogTimeout = TimeSpan.FromMilliseconds(60),
        AttachTimeout = TimeSpan.FromMilliseconds(60),
        LaunchTimeout = TimeSpan.FromMilliseconds(60),
        OpenConfirmationTimeout = TimeSpan.FromMilliseconds(60),
    };

    private sealed record Harness(
        GuardedMeituUiDriver Driver,
        FakeWindowLocator Locator,
        RecordingUiElementProvider Elements,
        RecordingInputSink Input,
        RecordingEvidenceSink Evidence,
        MeituTarget Target);

    private static Harness Build(bool meituInForeground, TimeProvider? clock = null)
    {
        FakeWindowLocator locator = new();
        RecordingUiElementProvider elements = new();
        RecordingInputSink input = new();
        RecordingEvidenceSink evidence = new();

        MeituTarget target = MeituFakes.Target();
        locator.Register(target.Process, target.Window);

        if (meituInForeground)
        {
            locator.PutInForeground(target.Window);
        }

        GuardedMeituUiDriver driver = new(
            locator, elements, input, evidence,
            new StubMeituBaselineProvider(MeituFakes.Baseline()),
            FastOptions,
            clock ?? TimeProvider.System);

        return new Harness(driver, locator, elements, input, evidence, target);
    }

    // -----------------------------------------------------------------------------
    // Correct target
    // -----------------------------------------------------------------------------

    [Fact]
    public async Task A_verified_foreground_Meitu_window_may_be_interacted_with()
    {
        Harness h = Build(meituInForeground: true);
        h.Elements.AddStartPageCard(h.Target.Window.Handle, "图片编辑");

        OperationResult<Unit> invoked = await h.Driver.InvokeKnownElementAsync(
            h.Target, KnownMeituElement.WelcomeOpenEntry, CancellationToken.None);

        invoked.IsSuccess.ShouldBeTrue();
        h.Elements.Invocations.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_late_welcome_card_is_resolved_again_and_invoked_once()
    {
        Harness h = Build(meituInForeground: true);
        int reads = 0;
        h.Elements.BeforeFindAll = (root, _) =>
        {
            if (++reads == 3) h.Elements.AddStartPageCard(root, "图 片编辑");
        };

        var result = await h.Driver.InvokeKnownElementAsync(
            h.Target, KnownMeituElement.WelcomeOpenEntry, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        reads.ShouldBe(3);
        h.Elements.Invocations.ShouldBe([MeituFakes.CardAutomationId]);
    }

    [Fact]
    public async Task A_permanently_missing_welcome_card_has_a_bounded_number_of_lookups()
    {
        Harness h = Build(meituInForeground: true);
        int reads = 0;
        h.Elements.BeforeFindAll = (_, _) => reads++;

        var result = await h.Driver.InvokeKnownElementAsync(
            h.Target, KnownMeituElement.WelcomeOpenEntry, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        reads.ShouldBeInRange(2, 5);
        h.Elements.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task Whitespace_equivalent_cards_are_ambiguous_and_are_never_retried()
    {
        Harness h = Build(meituInForeground: true);
        h.Elements.AddStartPageCard(h.Target.Window.Handle, "图片编辑");
        h.Elements.AddStartPageCard(h.Target.Window.Handle, " 图片编辑 ");
        int reads = 0;
        h.Elements.BeforeFindAll = (_, _) => reads++;

        var result = await h.Driver.InvokeKnownElementAsync(
            h.Target, KnownMeituElement.WelcomeOpenEntry, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Failure.Context["accepted"].ShouldBe("2");
        reads.ShouldBe(1);
        h.Elements.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_verified_foreground_Meitu_window_may_receive_a_named_shortcut()
    {
        Harness h = Build(meituInForeground: true);

        OperationResult<Unit> sent = await h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, CancellationToken.None);

        sent.IsSuccess.ShouldBeTrue();
        h.Input.Sends.ShouldHaveSingleItem();
        h.Input.Sends[0].Target.ShouldBe(h.Target.Window.Handle);
    }

    // -----------------------------------------------------------------------------
    // Wrong foreground process — the Explorer regression (§19)
    // -----------------------------------------------------------------------------

    [Fact]
    public async Task A_shortcut_waits_for_a_transient_empty_foreground_without_activating_or_resending()
    {
        Harness h = Build(meituInForeground: true);
        ForegroundIdentity empty = new(WindowHandle.None, 0, "(none)");
        int reads = 0;
        h.Locator.ForegroundReader = () => ++reads == 1 ? empty : h.Locator.Foreground;

        OperationResult<Unit> sent = await h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, CancellationToken.None);

        sent.IsSuccess.ShouldBeTrue();
        h.Input.Sends.ShouldHaveSingleItem();
        h.Locator.ActivationRequests.ShouldBe(0);
    }

    [Fact]
    public async Task A_nonempty_wrong_foreground_ends_the_wait_even_if_the_editor_returns()
    {
        Harness h = Build(meituInForeground: true);
        ForegroundIdentity empty = new(WindowHandle.None, 0, "(none)");
        ForegroundIdentity other = new(new WindowHandle(0xBEEF), h.Target.Process.ProcessId, "XiuXiu");
        int reads = 0;
        h.Locator.ForegroundReader = () => ++reads switch { 1 => empty, 2 => other, _ => h.Locator.Foreground };

        OperationResult<Unit> sent = await h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, CancellationToken.None);

        sent.Failure.Context["actualWindow"].ShouldBe(other.Handle.ToString());
        h.Input.Sends.ShouldBeEmpty();
        h.Locator.ActivationRequests.ShouldBe(0);
    }

    [Fact]
    public async Task A_shortcut_rechecks_process_liveness_after_an_empty_foreground()
    {
        Harness h = Build(meituInForeground: true);
        h.Locator.ForegroundReader = () =>
        {
            h.Locator.DeadProcessIds.Add(h.Target.Process.ProcessId);
            h.Locator.ForegroundReader = null;
            return new ForegroundIdentity(WindowHandle.None, 0, "(none)");
        };

        OperationResult<Unit> sent = await h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, CancellationToken.None);

        sent.Failure.Context["targetLoss"].ShouldBe("process-exited");
        h.Input.Sends.ShouldBeEmpty();
    }

    [Fact]
    public async Task Cancellation_interrupts_the_empty_foreground_wait_before_input()
    {
        Harness h = Build(meituInForeground: true);
        using CancellationTokenSource cancellation = new();
        h.Locator.ForegroundReader = () =>
        {
            cancellation.Cancel();
            return new ForegroundIdentity(WindowHandle.None, 0, "(none)");
        };

        await Should.ThrowAsync<OperationCanceledException>(() => h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, cancellation.Token));

        h.Input.Sends.ShouldBeEmpty();
        h.Locator.ActivationRequests.ShouldBe(0);
    }

    [Fact]
    public async Task A_foreground_that_stays_empty_stops_without_input()
    {
        Harness h = Build(meituInForeground: true);
        h.Locator.Foreground = new ForegroundIdentity(WindowHandle.None, 0, "(none)");

        OperationResult<Unit> sent = await h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));

        sent.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        h.Input.Sends.ShouldBeEmpty();
        h.Locator.ActivationRequests.ShouldBe(0);
    }

    [Fact]
    public async Task No_keystroke_is_sent_when_Explorer_holds_the_foreground()
    {
        Harness h = Build(meituInForeground: false);
        h.Locator.Foreground = new ForegroundIdentity(new WindowHandle(0xE1E1), 777, "explorer");

        OperationResult<Unit> sent = await h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, CancellationToken.None);

        sent.IsFailure.ShouldBeTrue();
        sent.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        sent.Failure.TechnicalDetail.ShouldContain("explorer");
        h.Input.Sends.ShouldBeEmpty();
    }

    [Fact]
    public async Task No_element_is_invoked_when_Explorer_holds_the_foreground()
    {
        Harness h = Build(meituInForeground: false);
        h.Locator.Foreground = new ForegroundIdentity(new WindowHandle(0xE1E1), 777, "explorer");
        h.Elements.AddStartPageCard(h.Target.Window.Handle, "图片编辑");

        OperationResult<Unit> invoked = await h.Driver.InvokeKnownElementAsync(
            h.Target, KnownMeituElement.WelcomeOpenEntry, CancellationToken.None);

        invoked.IsFailure.ShouldBeTrue();
        invoked.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        h.Elements.Invocations.ShouldBeEmpty();
    }

    /// <summary>
    /// The failure record says, in so many words, that nothing was sent.
    /// </summary>
    /// <remarks>
    /// Worth asserting because this is what an operator or an auditor reads after the fact. A
    /// <c>MeituTargetLost</c> that left it ambiguous whether a key had already gone somewhere
    /// would be a much less useful record than one that states it did not.
    /// </remarks>
    [Fact]
    public async Task The_target_lost_failure_records_that_no_input_was_sent()
    {
        Harness h = Build(meituInForeground: false);

        OperationResult<Unit> sent = await h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, CancellationToken.None);

        sent.Failure.Context["inputSent"].ShouldBe("false");
        sent.Failure.Context["actualProcess"].ShouldBe("explorer");
        sent.Failure.IsRetryable.ShouldBeTrue();
    }

    /// <summary>
    /// A handle reused by another process is not the window PrintFlow verified.
    /// </summary>
    /// <remarks>
    /// The subtle version of the same hazard: the foreground handle matches, so a check that
    /// compared handles alone would wave this through — but the window now belongs to a
    /// different process, which means the application behind it is a different application.
    /// </remarks>
    [Fact]
    public async Task No_input_is_sent_when_the_window_handle_now_belongs_to_another_process()
    {
        Harness h = Build(meituInForeground: true);
        h.Locator.Replace(
            h.Target.Process,
            MeituFakes.Window(handle: h.Target.Window.Handle.Value, owningProcessId: 31337, title: "Something else"));

        OperationResult<Unit> sent = await h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, CancellationToken.None);

        sent.IsFailure.ShouldBeTrue();
        sent.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        h.Input.Sends.ShouldBeEmpty();
    }

    [Fact]
    public async Task No_input_is_sent_when_the_Meitu_process_has_exited()
    {
        Harness h = Build(meituInForeground: true);
        h.Locator.DeadProcessIds.Add(h.Target.Process.ProcessId);

        OperationResult<Unit> sent = await h.Driver.SendVerifiedShortcutAsync(
            h.Target, KnownShortcut.OpenFile, CancellationToken.None);

        sent.IsFailure.ShouldBeTrue();
        sent.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        h.Input.Sends.ShouldBeEmpty();
    }

    // -----------------------------------------------------------------------------
    // Activation
    // -----------------------------------------------------------------------------

    [Fact]
    public async Task Activation_fails_closed_when_Windows_declines_to_change_the_foreground()
    {
        Harness h = Build(meituInForeground: false);
        h.Locator.RefuseActivation = true;

        OperationResult<MeituTarget> activated =
            await h.Driver.ActivateAsync(h.Target, CancellationToken.None);

        activated.IsFailure.ShouldBeTrue();
        activated.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        h.Locator.ActivationRequests.ShouldBeGreaterThan(0);
        h.Input.Sends.ShouldBeEmpty();
    }

    // -----------------------------------------------------------------------------
    // Opening a file
    // -----------------------------------------------------------------------------

    /// <summary>
    /// Puts the target window on the signed empty editor, which is where the picker comes from.
    /// </summary>
    /// <remarks>
    /// The start page has no picker of its own on Meitu 7.8.7.5 — invoking its card opens the
    /// editor as a second top-level window, and the editor's own control raises the dialog
    /// (Part B1 §7). These tests start from the editor so that what they exercise is the
    /// dialog handling rather than the window transition, which has its own tests.
    /// </remarks>
    private static void ShowEmptyEditor(Harness h)
    {
        h.Locator.Replace(
            h.Target.Process, h.Target.Window with { Title = MeituFakes.EditorTitle });
        h.Elements.SetTexts(h.Target.Window.Handle, [.. MeituFakes.EmptyEditorMarkers]);
        h.Elements.AddEditorOpenControl(h.Target.Window.Handle, h.Target.Process.ProcessId);
    }

    private sealed class EditorStartupClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now += TimeSpan.FromSeconds(5);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(0, 2)]
    public async Task Cold_editor_startup_recovers_an_ignored_card_once_within_the_launch_budget(
        int acceptedInvocation, int expectedInvocations)
    {
        Harness h = Build(meituInForeground: true);
        EditorStartupClock clock = new();
        MeituAutomationOptions options = FastOptions with
        {
            DialogTimeout = TimeSpan.FromSeconds(15),
            LaunchTimeout = TimeSpan.FromSeconds(60),
        };
        GuardedMeituUiDriver driver = new(h.Locator, h.Elements, h.Input, h.Evidence,
            new StubMeituBaselineProvider(MeituFakes.Baseline()), options, clock);
        ExternalWindowRef editor = MeituFakes.Window(handle: 0x3000, title: MeituFakes.EditorTitle);
        ExternalWindowRef picker = MeituFakes.Window(handle: 0x4000, title: "打开", className: "#32770");
        h.Elements.SetTexts(h.Target.Window.Handle, [.. MeituFakes.WelcomeMarkers]);
        h.Elements.AddStartPageCard(h.Target.Window.Handle, "图片编辑");
        h.Elements.SetTexts(editor.Handle, [.. MeituFakes.EmptyEditorMarkers]);
        h.Elements.AddEditorOpenControl(editor.Handle, h.Target.Process.ProcessId);
        h.Elements.AddDialogControl(picker.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(picker.Handle, "1", "Button");
        bool starting = false;
        int cardInvocations = 0;
        h.Elements.OnInvoke = id =>
        {
            if (id == MeituFakes.CardAutomationId)
            {
                cardInvocations++;
                starting = true;
            }
            if (id == "1") h.Elements.SetTexts(editor.Handle, [.. MeituFakes.EditorMarkers]);
        };
        h.Elements.OnReadTextSnapshot = _ =>
        {
            if (!starting) return;
            clock.Advance();
            if (cardInvocations == acceptedInvocation &&
                clock.GetUtcNow() >= DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(20))
            {
                starting = false;
                h.Locator.Replace(h.Target.Process, editor, picker);
            }
        };

        var opened = await driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        cardInvocations.ShouldBe(expectedInvocations);
        opened.IsSuccess.ShouldBe(acceptedInvocation != 0,
            opened.IsFailure ? opened.Failure.TechnicalDetail : string.Empty);
        if (acceptedInvocation != 0)
        {
            opened.Value.Window.Handle.ShouldBe(editor.Handle);
            h.Elements.ValueWrites.ShouldHaveSingleItem();
        }
        else
        {
            h.Elements.ValueWrites.ShouldBeEmpty();
            h.Elements.Invocations.ShouldAllBe(id => id == MeituFakes.CardAutomationId);
            opened.Failure.TechnicalDetail.ShouldContain("within 60 s");
            clock.GetUtcNow().ShouldBe(DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(60));
        }
    }

    [Theory]
    [InlineData("modal")]
    [InlineData("extra window")]
    [InlineData("foreground lost")]
    public async Task Cold_start_does_not_repeat_the_card_after_a_window_change(string change)
    {
        Harness h = Build(meituInForeground: true);
        EditorStartupClock clock = new();
        var driver = new GuardedMeituUiDriver(h.Locator, h.Elements, h.Input, h.Evidence,
            new StubMeituBaselineProvider(MeituFakes.Baseline()),
            FastOptions with { LaunchTimeout = TimeSpan.FromSeconds(60) }, clock);
        h.Elements.SetTexts(h.Target.Window.Handle, [.. MeituFakes.WelcomeMarkers]);
        h.Elements.AddStartPageCard(h.Target.Window.Handle, "图片编辑");
        ExternalWindowRef other = MeituFakes.Window(handle: 0x4000, title: "Other");
        h.Elements.OnInvoke = _ =>
        {
            if (change == "modal") h.Locator.OwnedDialogs.Add(other);
            if (change == "extra window") h.Locator.Replace(h.Target.Process, h.Target.Window, other);
            if (change == "foreground lost") h.Locator.PutInForeground(other);
        };
        h.Elements.OnReadTextSnapshot = _ =>
        {
            if (h.Elements.Invocations.Count == 0) return;
            clock.Advance();
            if (clock.GetUtcNow() >= DateTimeOffset.UnixEpoch + TimeSpan.FromSeconds(15))
            {
                h.Locator.OwnedDialogs.Clear();
                h.Locator.Replace(h.Target.Process, h.Target.Window);
                h.Locator.PutInForeground(h.Target.Window);
            }
        };

        var opened = await driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        h.Elements.Invocations.ShouldBe(new[] { MeituFakes.CardAutomationId });
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task Opening_a_working_copy_writes_the_path_into_a_dialog_owned_by_the_verified_process()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
        h.Elements.OnInvoke = description =>
        {
            if (description == "1")
            {
                h.Elements.SetTexts(editor.Handle, [.. MeituFakes.EditorMarkers]);
            }
        };

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsSuccess.ShouldBeTrue();
        h.Elements.ValueWrites.ShouldHaveSingleItem();
        h.Elements.ValueWrites[0].Value.ShouldBe(@"C:\Temp\printflow\working.png");

        // The window handed back is the one the file went into, because that is the window a
        // caller must confirm against (§13).
        opened.Value.Window.Title.ShouldBe(MeituFakes.EditorTitle);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Retained_Enhancement_is_cleared_on_the_empty_editor_before_opening_any_file(bool clears)
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);
        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef picker = MeituFakes.Window(handle: 0x2000, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, picker);
        h.Elements.SetTexts(editor.Handle,
            [.. MeituFakes.EmptyEditorMarkers, .. MeituFakes.CompletionMarkers]);
        h.Elements.AddEnhancementAction(editor.Handle, processId: editor.OwningProcessId);
        h.Elements.AddDialogControl(picker.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(picker.Handle, "1", "Button");
        h.Elements.OnInvoke = id =>
        {
            if (id == MeituFakes.ModuleAutomationId && clears)
                h.Elements.SetTexts(editor.Handle, [.. MeituFakes.EmptyEditorMarkers]);
            if (id == "1") h.Elements.SetTexts(editor.Handle, [.. MeituFakes.EditorMarkers]);
        };

        var opened = await h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\working.png", CancellationToken.None);

        opened.IsSuccess.ShouldBe(clears, opened.IsFailure ? opened.Failure.TechnicalDetail : "");
        h.Elements.Invocations.Count(id => id == MeituFakes.ModuleAutomationId).ShouldBe(1);
        if (clears)
            h.Elements.Invocations.IndexOf(MeituFakes.ModuleAutomationId).ShouldBeLessThan(
                h.Elements.Invocations.IndexOf("MainWindow.OpenMaskWidget.backgroundWidget.openWidget.widget_2.openButton"));
        else
            h.Elements.ValueWrites.ShouldBeEmpty();
    }

    /// <summary>
    /// Meitu may replace its editor top-level window while committing an Open. The target
    /// returned to the caller must be the signed successor, not the destroyed pre-open handle.
    /// </summary>
    [Fact]
    public async Task Opening_a_working_copy_rebinds_to_the_single_signed_successor_editor()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        ExternalWindowRef loaded = MeituFakes.Window(
            handle: 0x3000, owningProcessId: h.Target.Process.ProcessId, title: MeituFakes.EditorTitle);
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
        h.Elements.SetTexts(loaded.Handle, [.. MeituFakes.EditorMarkers]);
        bool opening = false;
        int postOpenEditorReads = 0;
        h.Elements.OnInvoke = description =>
        {
            if (description == "1")
            {
                opening = true;
            }
        };
        h.Locator.OnRefresh = handle =>
        {
            if (opening && handle == editor.Handle && ++postOpenEditorReads == 2)
            {
                h.Locator.Replace(h.Target.Process, loaded);
                h.Locator.PutInForeground(loaded);
            }
        };

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsSuccess.ShouldBeTrue(opened.IsFailure ? opened.Failure.TechnicalDetail : string.Empty);
        opened.Value.Process.ShouldBe(h.Target.Process);
        opened.Value.Window.Handle.ShouldBe(loaded.Handle);
        postOpenEditorReads.ShouldBe(2);
    }

    [Fact]
    public async Task Opening_a_working_copy_refuses_two_signed_successor_editors()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        ExternalWindowRef first = MeituFakes.Window(
            handle: 0x3000, owningProcessId: h.Target.Process.ProcessId, title: MeituFakes.EditorTitle);
        ExternalWindowRef second = MeituFakes.Window(
            handle: 0x4000, owningProcessId: h.Target.Process.ProcessId, title: MeituFakes.EditorTitle);
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
        h.Elements.SetTexts(first.Handle, [.. MeituFakes.EditorMarkers]);
        h.Elements.SetTexts(second.Handle, [.. MeituFakes.EditorMarkers]);
        h.Elements.OnInvoke = description =>
        {
            if (description == "1")
            {
                h.Locator.Replace(h.Target.Process, first, second);
                h.Locator.PutInForeground(first);
            }
        };

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.Code.ShouldBe(FailureCode.MeituUnknownState);
        opened.Failure.Context["candidateCount"].ShouldBe("2");
    }

    [Fact]
    public async Task Opening_a_working_copy_rebinds_to_one_signed_busy_successor_for_observation()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        ExternalWindowRef busy = MeituFakes.Window(
            handle: 0x3000, owningProcessId: h.Target.Process.ProcessId, title: MeituFakes.EditorTitle);
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
        h.Elements.SetTexts(busy.Handle, MeituFakes.BusyTexts());
        h.Elements.OnInvoke = description =>
        {
            if (description == "1")
            {
                h.Locator.Replace(h.Target.Process, busy);
                h.Locator.PutInForeground(busy);
            }
        };

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsSuccess.ShouldBeTrue(opened.IsFailure ? opened.Failure.TechnicalDetail : string.Empty);
        opened.Value.Window.Handle.ShouldBe(busy.Handle);
    }

    [Fact]
    public async Task Opening_a_working_copy_never_binds_a_signed_lookalike_owned_by_another_process()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        ExternalWindowRef impostor = MeituFakes.Window(
            handle: 0x3000, owningProcessId: 5150, title: MeituFakes.EditorTitle);
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
        h.Elements.SetTexts(impostor.Handle, [.. MeituFakes.EditorMarkers]);
        h.Elements.OnInvoke = description =>
        {
            if (description == "1")
            {
                h.Locator.Replace(h.Target.Process, impostor);
                h.Locator.Foreground = new ForegroundIdentity(impostor.Handle, 5150, "impostor");
            }
        };

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.Code.ShouldBe(FailureCode.MeituOpenInputFailed);
        opened.Failure.Context["candidateCount"].ShouldBe("0");
    }

    /// <summary>
    /// A dialog belonging to some other process is never written to.
    /// </summary>
    /// <remarks>
    /// This is the file-dialog form of the Explorer regression: a Save As box in another
    /// application looks exactly like the one PrintFlow is waiting for, and typing a path into it
    /// would be the same class of accident. Ownership by the verified Meitu process is what
    /// separates the two, so the test hands the fake a perfectly convincing common dialog owned
    /// by someone else.
    /// </remarks>
    [Fact]
    public async Task A_file_dialog_belonging_to_another_process_is_never_typed_into()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalProcessRef impostor = MeituFakes.Process(id: 5150);
        ExternalWindowRef decoy = MeituFakes.Window(
            handle: 0x3000, owningProcessId: impostor.ProcessId, title: "打开", className: "#32770");
        h.Locator.Register(impostor, decoy);

        // The decoy is furnished with a perfectly usable file-name field, so the only thing
        // standing between PrintFlow and typing into it is the ownership check.
        h.Elements.AddDialogControl(decoy.Handle, "1148", "Edit", processId: impostor.ProcessId);

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.Code.ShouldBe(FailureCode.MeituOpenInputFailed);
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    // -----------------------------------------------------------------------------
    // Cancellation
    // -----------------------------------------------------------------------------

    [Fact]
    public async Task Cancellation_exits_without_sending_anything()
    {
        Harness h = Build(meituInForeground: true);
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            h.Driver.SendVerifiedShortcutAsync(h.Target, KnownShortcut.OpenFile, cancelled.Token));

        h.Input.Sends.ShouldBeEmpty();
        h.Elements.Invocations.ShouldBeEmpty();
    }

    // -----------------------------------------------------------------------------
    // Element naming
    // -----------------------------------------------------------------------------

    /// <summary>
    /// The driver refuses to look for a control the signed evidence does not name.
    /// </summary>
    /// <remarks>
    /// <c>WelcomeOpenEntryName</c> is configurable, which without this check would be a back door
    /// for pointing the automation at any label at all. Requiring the configured value to appear
    /// in the verified baseline keeps configuration a <i>selection from</i> signed evidence
    /// rather than an addition to it (§2).
    /// </remarks>
    [Fact]
    public void An_element_name_absent_from_the_signed_markers_is_never_searched_for()
    {
        FakeWindowLocator locator = new();
        RecordingUiElementProvider elements = new();
        MeituTarget target = MeituFakes.Target();
        locator.Register(target.Process, target.Window);
        locator.PutInForeground(target.Window);

        GuardedMeituUiDriver driver = new(
            locator, elements, new RecordingInputSink(), new RecordingEvidenceSink(),
            new StubMeituBaselineProvider(MeituFakes.Baseline()),
            FastOptions with { WelcomeOpenEntryName = "删除全部" },
            TimeProvider.System);

        OperationResult<UiElementRef> found =
            driver.FindKnownElement(target, KnownMeituElement.WelcomeOpenEntry);

        found.IsFailure.ShouldBeTrue();
        found.Failure.Code.ShouldBe(FailureCode.MeituUnknownState);
    }

    // -----------------------------------------------------------------------------
    // Evidence the chain does not carry (§10, §23)
    // -----------------------------------------------------------------------------

    private static Harness BuildWith(MeituBaseline baseline, bool meituInForeground = true)
    {
        FakeWindowLocator locator = new();
        RecordingUiElementProvider elements = new();
        RecordingInputSink input = new();
        RecordingEvidenceSink evidence = new();

        MeituTarget target = MeituFakes.Target();
        locator.Register(target.Process, target.Window);
        if (meituInForeground)
        {
            locator.PutInForeground(target.Window);
        }

        GuardedMeituUiDriver driver = new(
            locator, elements, input, evidence,
            new StubMeituBaselineProvider(baseline), FastOptions, TimeProvider.System);

        return new Harness(driver, locator, elements, input, evidence, target);
    }

    /// <summary>
    /// With no signed card structure, nothing on the start page is invoked.
    /// </summary>
    /// <remarks>
    /// The fail-closed direction of §10 stated as behaviour rather than as a comment: an
    /// evidence file that is not in the verified chain does not make PrintFlow fall back to a
    /// weaker rule, it makes PrintFlow decline. The card is present and perfectly valid; the
    /// only thing missing is the evidence that says what a card looks like.
    /// </remarks>
    [Fact]
    public async Task Without_a_signed_card_structure_the_start_page_entry_is_never_invoked()
    {
        Harness h = BuildWith(MeituFakes.BaselineWithout(card: true));
        h.Elements.AddStartPageCard(h.Target.Window.Handle, "图片编辑");

        OperationResult<Unit> invoked = await h.Driver.InvokeKnownElementAsync(
            h.Target, KnownMeituElement.WelcomeOpenEntry, CancellationToken.None);

        invoked.IsFailure.ShouldBeTrue();
        invoked.Failure.Code.ShouldBe(FailureCode.MeituUnknownState);
        h.Elements.Invocations.ShouldBeEmpty();
        h.Input.Sends.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_a_signed_picker_signature_nothing_is_written_or_invoked()
    {
        Harness h = BuildWith(MeituFakes.BaselineWithout(fileDialog: true));
        ShowEmptyEditor(h);

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.Code.ShouldBe(FailureCode.MeituUnknownState);
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_a_signed_empty_editor_the_open_sequence_never_starts()
    {
        Harness h = BuildWith(MeituFakes.BaselineWithout(editorEmpty: true));
        ShowEmptyEditor(h);

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        h.Elements.Invocations.ShouldBeEmpty();
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    // -----------------------------------------------------------------------------
    // The picker (§12, §21)
    // -----------------------------------------------------------------------------

    /// <summary>
    /// A picker that never appears leaves the field unwritten.
    /// </summary>
    [Fact]
    public async Task A_picker_that_never_appears_is_a_failure_with_nothing_typed()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.Code.ShouldBe(FailureCode.MeituOpenInputFailed);
        opened.Failure.TechnicalDetail.ShouldContain("nothing was typed");
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_picker_with_no_file_name_field_is_never_confirmed()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);

        // Only the Open button exists. A path that cannot be delivered must not be followed by
        // pressing Open anyway: that would open whatever the picker already had selected.
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Elements.Invocations.ShouldNotContain("1");
    }

    [Fact]
    public async Task Picker_waits_for_Open_button_before_writing_the_working_path()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);
        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(handle: 0x2000, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        int fieldReads = 0;
        h.Elements.OnDescribe = element =>
        {
            if (element.RootWindow == dialog.Handle && element.Name == "1148" && ++fieldReads == 2)
            {
                h.Elements.ValueWrites.ShouldBeEmpty();
                h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
            }
        };
        h.Elements.OnInvoke = id =>
        {
            if (id == "1") h.Elements.SetTexts(editor.Handle, [.. MeituFakes.EditorMarkers]);
        };

        var opened = await h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\working.png", CancellationToken.None);

        opened.IsSuccess.ShouldBeTrue(opened.IsFailure ? opened.Failure.TechnicalDetail : string.Empty);
        h.Elements.ValueWrites.ShouldHaveSingleItem();
        h.Elements.Invocations.Count(id => id == "1").ShouldBe(1);
    }

    [Fact]
    public async Task Picker_requires_two_ready_observations_separated_by_a_poll_before_writing()
    {
        FakeTimeProvider clock = new();
        var (h, _) = ReadyPicker(clock);
        var opening = h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\working.jpg", CancellationToken.None);

        h.Elements.ValueWrites.ShouldBeEmpty();
        clock.Advance(FastOptions.PollInterval);
        var opened = await opening.WaitAsync(TimeSpan.FromSeconds(2));

        opened.IsSuccess.ShouldBeTrue();
        h.Elements.ValueWrites.ShouldHaveSingleItem();
        h.Elements.Invocations.Count(id => id == "1").ShouldBe(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Picker_never_writes_if_cancelled_or_timed_out_between_ready_samples(bool cancel)
    {
        FakeTimeProvider clock = new();
        var (h, _) = ReadyPicker(clock);
        using CancellationTokenSource stop = new();
        var opening = h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\working.jpg", stop.Token);

        if (cancel)
        {
            stop.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => opening.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        else
        {
            clock.Advance(FastOptions.DialogTimeout);
            var opened = await opening.WaitAsync(TimeSpan.FromSeconds(2));
            opened.Failure.Code.ShouldBe(FailureCode.MeituOpenInputFailed);
        }

        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Elements.Invocations.ShouldNotContain("1");
    }

    [Theory]
    [InlineData("search")]
    [InlineData("list-item")]
    public async Task Picker_restarts_the_stability_check_when_a_read_is_lost(string failure)
    {
        var (h, dialog) = ReadyPicker();
        var item = h.Elements.Add(dialog.Handle, new UiElementIdentity(
            "ListItem", "1", "unrelated.pdf", "UIItem", dialog.OwningProcessId, [],
            new UiBounds(0, 0, 120, 30), true, false));
        int searches = 0;
        h.Elements.FindAllFailure = (root, query) =>
        {
            if (root != dialog.Handle || query.AutomationId != "1" || h.Elements.ValueWrites.Count != 0) return null;
            searches++;
            return searches == 2 && failure == "search"
                ? OperationFailure.Create(FailureCode.MeituTargetLost, "Window disappeared while searching.")
                : null;
        };
        h.Elements.DescribeFailure = element =>
            element.Native == item && searches == 2 && failure == "list-item"
                ? OperationFailure.Create(FailureCode.MeituTargetLost, "unrelated.pdf disappeared before it could be read.")
                : null;

        var opened = await h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\working.jpg", CancellationToken.None);

        opened.IsSuccess.ShouldBeTrue(opened.IsFailure ? opened.Failure.TechnicalDetail : string.Empty);
        searches.ShouldBe(4);
        h.Elements.ValueWrites.ShouldHaveSingleItem();
        h.Elements.Invocations.Count(id => id == "1").ShouldBe(1);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("value")]
    [InlineData("changed-path")]
    [InlineData("replacement")]
    [InlineData("foreground")]
    public async Task Picker_rechecks_identity_and_path_after_a_lost_read_without_rewriting(string scenario)
    {
        var (h, dialog) = ReadyPicker();
        bool failed = false;
        h.Elements.FindAllFailure = (root, query) =>
        {
            if (scenario != "search" || failed || root != dialog.Handle ||
                query.AutomationId != "1" || h.Elements.ValueWrites.Count == 0) return null;
            failed = true;
            return OperationFailure.Create(FailureCode.MeituTargetLost, "Button search failed.");
        };
        h.Elements.GetValueFailure = id =>
        {
            if (failed || id != "1148") return null;
            failed = true;
            if (scenario == "changed-path") h.Elements.SetReadValue(id, @"C:\Temp\other.jpg");
            if (scenario == "replacement")
                h.Locator.Replace(h.Target.Process, h.Target.Window, dialog with { Handle = new WindowHandle(0x3000) });
            if (scenario == "foreground")
                h.Locator.PutInForeground(MeituFakes.Window(handle: 0x3000, owningProcessId: 9999));
            return OperationFailure.Create(FailureCode.MeituTargetLost, "Field disappeared before read-back.");
        };

        var opened = await h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\working.jpg", CancellationToken.None);

        failed.ShouldBeTrue();
        h.Elements.ValueWrites.ShouldHaveSingleItem();
        bool recoverable = scenario is "search" or "value";
        opened.IsSuccess.ShouldBe(recoverable);
        h.Elements.Invocations.Count(id => id == "1").ShouldBe(recoverable ? 1 : 0);
        if (scenario == "changed-path") opened.Failure.TechnicalDetail.ShouldContain("other.jpg");
        if (scenario is "replacement" or "foreground") opened.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
    }

    [Fact]
    public async Task Picker_stops_retrying_a_persistent_search_failure_without_writing()
    {
        var (h, dialog) = ReadyPicker();
        int searches = 0;
        h.Elements.FindAllFailure = (root, query) =>
        {
            if (root != dialog.Handle || query.AutomationId != "1") return null;
            searches++;
            return OperationFailure.Create(FailureCode.MeituTargetLost, "Button search failed.");
        };

        var opened = await h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\working.jpg", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        opened.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        searches.ShouldBeGreaterThan(1);
        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Elements.Invocations.ShouldNotContain("1");
    }

    private static (Harness Harness, ExternalWindowRef Dialog) ReadyPicker(TimeProvider? clock = null)
    {
        Harness h = Build(meituInForeground: true, clock);
        ShowEmptyEditor(h);
        var editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        var dialog = MeituFakes.Window(handle: 0x2000, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
        h.Elements.OnInvoke = id =>
        {
            if (id == "1") h.Elements.SetTexts(editor.Handle, [.. MeituFakes.EditorMarkers]);
        };
        return (h, dialog);
    }

    [Fact]
    public async Task Picker_rechecks_the_path_after_an_empty_foreground_before_confirming()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);
        var editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        var dialog = MeituFakes.Window(handle: 0x2000, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
        bool switched = false;
        h.Locator.ForegroundReader = () =>
        {
            if (!switched && h.Elements.ValueReads.Contains("1148"))
            {
                switched = true;
                h.Elements.SetReadValue("1148", @"C:\Temp\other.png");
                return new ForegroundIdentity(WindowHandle.None, 0, "(none)");
            }
            return h.Locator.Foreground;
        };

        var opened = await h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\working.png", CancellationToken.None);

        switched.ShouldBeTrue();
        opened.IsFailure.ShouldBeTrue();
        opened.Failure.TechnicalDetail.ShouldContain("other.png");
        h.Elements.Invocations.ShouldNotContain("1");
        h.Elements.ValueWrites.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_replacement_picker_is_not_used_while_waiting_for_controls()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);
        var editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        var first = MeituFakes.Window(handle: 0x2000, title: "打开", className: "#32770");
        var replacement = first with { Handle = new WindowHandle(0x3000) };
        h.Locator.Replace(h.Target.Process, editor, first);
        h.Elements.AddDialogControl(first.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(replacement.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(replacement.Handle, "1", "Button");
        h.Elements.OnDescribe = element =>
        {
            if (element.RootWindow == first.Handle)
                h.Locator.Replace(h.Target.Process, editor, replacement);
        };

        var opened = await h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Elements.Invocations.ShouldNotContain("1");
    }

    [Fact]
    public async Task A_picker_with_no_Open_control_is_never_confirmed()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Elements.Invocations.ShouldNotContain("1");
    }

    /// <summary>
    /// A file-name field that silently drops the write is never followed by Open.
    /// </summary>
    /// <remarks>
    /// The read-back exists for this case. If the write is lost and Open is pressed regardless,
    /// the picker acts on whatever it already had selected — which, in a dialog that opens in the
    /// operator's last-used folder, is a file PrintFlow did not choose and may not open at all
    /// (§12).
    /// </remarks>
    [Fact]
    public async Task A_file_name_field_that_does_not_take_the_write_stops_before_Open()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
        h.Elements.SilentlyDropValueWrites = true;

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.TechnicalDetail.ShouldContain("Open was not invoked");
        h.Elements.Invocations.ShouldNotContain("1");
    }

    /// <summary>
    /// A picker control belonging to another process is never used.
    /// </summary>
    /// <remarks>
    /// Distinct from the owned-window check: here the window is Meitu's but the control inside it
    /// reports a different process. That should be impossible, which is exactly why it is
    /// checked — if it happens, the assumption the lookup rested on has already broken.
    /// </remarks>
    [Fact]
    public async Task A_picker_control_reporting_another_process_is_never_written_to()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit", processId: 9999);
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    /// <summary>
    /// Two controls sharing the picker's file-name id are never chosen between.
    /// </summary>
    /// <remarks>
    /// Not hypothetical: in a Windows common dialog the file-name Edit is nested inside a
    /// ComboBox and <b>both</b> report automation id 1148. The control type separates them, and
    /// this test pins that a second control of the <i>same</i> type would stop the sequence
    /// rather than have one picked.
    /// </remarks>
    [Theory]
    [InlineData("1148", "Edit")]
    [InlineData("1", "Button")]
    public async Task Two_picker_controls_with_the_signed_identity_stop_the_sequence(string duplicateId, string type)
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");
        h.Elements.AddDialogControl(dialog.Handle, duplicateId, type);

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.TechnicalDetail.ShouldContain("2 control(s)");
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task Cancellation_during_the_open_sequence_writes_nothing()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() =>
            h.Driver.OpenWorkingCopyAsync(h.Target, @"C:\Temp\printflow\working.png", cancelled.Token));

        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Elements.Invocations.ShouldBeEmpty();
    }

    /// <summary>
    /// An unrecognised screen never starts the open sequence.
    /// </summary>
    [Fact]
    public async Task An_unrecognised_screen_never_starts_the_open_sequence()
    {
        Harness h = Build(meituInForeground: true);
        h.Elements.SetTexts(h.Target.Window.Handle, "某个未知界面");

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        opened.Failure.Code.ShouldBe(FailureCode.MeituUnknownState);
        h.Elements.Invocations.ShouldBeEmpty();
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    /// <summary>
    /// The foreground moving away mid-sequence stops it with nothing written.
    /// </summary>
    [Fact]
    public async Task The_foreground_moving_to_Explorer_mid_sequence_writes_nothing()
    {
        Harness h = Build(meituInForeground: true);
        ShowEmptyEditor(h);

        h.Elements.OnInvoke = _ =>
            h.Locator.Foreground = new ForegroundIdentity(new WindowHandle(0xE1E1), 777, "explorer");

        ExternalWindowRef editor = h.Target.Window with { Title = MeituFakes.EditorTitle };
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x2000, owningProcessId: h.Target.Process.ProcessId, title: "打开", className: "#32770");
        h.Locator.Replace(h.Target.Process, editor, dialog);
        h.Elements.AddDialogControl(dialog.Handle, "1148", "Edit");
        h.Elements.AddDialogControl(dialog.Handle, "1", "Button");

        OperationResult<MeituTarget> opened = await h.Driver.OpenWorkingCopyAsync(
            h.Target, @"C:\Temp\printflow\working.png", CancellationToken.None);

        opened.IsFailure.ShouldBeTrue();
        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Input.Sends.ShouldBeEmpty();
    }

    // -----------------------------------------------------------------------------
    // Save-dialog document identity (Epic 11300 B1.1)
    // -----------------------------------------------------------------------------

    [Fact]
    public async Task Exact_Save_identity_is_accepted_and_only_Cancel_is_invoked_in_the_dialog()
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, ExternalWindowRef dialog) = ShowLoadedEditorAndIdentityDialog(h);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", "PF_IDENTITY_A_副本");

        OperationResult<MeituStateSnapshot> confirmed = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        confirmed.IsSuccess.ShouldBeTrue();
        confirmed.Value.State.ShouldBe(MeituStartingState.KnownEditorWithExpectedWorkingCopy);
        h.Elements.Invocations.ShouldContain("MainWindow.editorPage.saveButton");
        h.Elements.Invocations.ShouldContain("MainWindow.titleFrame.closeButton");
        h.Elements.Invocations.ShouldNotContain("MainWindow.SaveMaskWidget.saveButton");
        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Locator.Refresh(dialog.Handle).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Identity_probe_waits_out_one_transient_markerless_editor_read_before_Save()
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, _) = ShowLoadedEditorAndIdentityDialog(h);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", "PF_IDENTITY_A_副本");
        int editorReads = 0;
        h.Elements.OnReadTextSnapshot = handle =>
        {
            if (handle == editor.Window.Handle)
            {
                h.Elements.SetTexts(
                    handle,
                    ++editorReads == 1 ? [] : [.. MeituFakes.EditorMarkers]);
            }
        };

        OperationResult<MeituStateSnapshot> confirmed = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        confirmed.IsSuccess.ShouldBeTrue(confirmed.IsFailure ? confirmed.Failure.TechnicalDetail : string.Empty);
        editorReads.ShouldBeGreaterThan(1);
        h.Elements.Invocations.ShouldContain("MainWindow.editorPage.saveButton");
        h.Elements.Invocations.ShouldContain("MainWindow.titleFrame.closeButton");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Identity_probe_activates_its_owned_Save_dialog_when_the_editor_keeps_foreground(bool activatesDuringDiscovery)
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, ExternalWindowRef dialog) = ShowLoadedEditorAndIdentityDialog(h);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", "PF_IDENTITY_A_副本");
        var originalInvoke = h.Elements.OnInvoke;
        h.Elements.OnInvoke = invoked =>
        {
            originalInvoke?.Invoke(invoked);
            if (invoked.EndsWith(".saveButton", StringComparison.Ordinal))
                h.Locator.PutInForeground(editor.Window);
        };
        if (activatesDuringDiscovery)
            h.Elements.OnDescribe = element =>
            {
                if (element.RootWindow == dialog.Handle) h.Locator.PutInForeground(dialog);
            };

        var result = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Failure.TechnicalDetail : string.Empty);
        h.Elements.ValueReads.ShouldContain("MainWindow.wName.fileNameEdit");
        h.Elements.Invocations.ShouldContain("MainWindow.titleFrame.closeButton");
        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Locator.Refresh(dialog.Handle).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unsolicited_pending_Save_is_not_reinterpreted_as_document_identity(bool exact)
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, ExternalWindowRef dialog) = ShowLoadedEditorAndIdentityDialog(h);
        h.Locator.OwnedDialogs.Add(dialog);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", exact ? "PF_IDENTITY_A_副本" : "customer-document_副本");

        var result = await h.Driver.ConfirmWorkingCopyIdentityAsync(editor, "PF_IDENTITY_A.png", CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        h.Elements.Invocations.ShouldNotContain("MainWindow.editorPage.saveButton");
        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Elements.Invocations.ShouldBeEmpty();
        h.Elements.ValueReads.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("other-owner")]
    [InlineData("other-foreground")]
    [InlineData("other-foreground-during-discovery")]
    [InlineData("activation-refused")]
    public async Task Save_activation_refuses_unproved_ownership_foreground_or_activation(string failure)
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, ExternalWindowRef dialog) = ShowLoadedEditorAndIdentityDialog(h);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", "PF_IDENTITY_A_副本");
        if (failure == "other-foreground-during-discovery")
            h.Elements.OnDescribe = element =>
            {
                if (element.RootWindow == dialog.Handle)
                    h.Locator.Foreground = new ForegroundIdentity(new WindowHandle(0xEEEE), editor.Process.ProcessId, "XiuXiu");
            };
        h.Elements.OnInvoke = invoked =>
        {
            if (!invoked.EndsWith(".saveButton", StringComparison.Ordinal)) return;
            h.Locator.OwnedDialogs.Add(failure == "other-owner"
                ? dialog with { OwnerHandle = new WindowHandle(0xEEEE) } : dialog);
            h.Locator.PutInForeground(editor.Window);
            if (failure == "other-foreground")
                h.Locator.Foreground = new ForegroundIdentity(new WindowHandle(0xEEEE), editor.Process.ProcessId, "XiuXiu");
            h.Locator.RefuseActivation = failure == "activation-refused";
        };

        var result = await h.Driver.ConfirmWorkingCopyIdentityAsync(editor, "PF_IDENTITY_A.png", CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        h.Elements.ValueReads.ShouldBeEmpty();
        h.Elements.ValueWrites.ShouldBeEmpty();
        h.Elements.Invocations.ShouldBe(new[] { "MainWindow.editorPage.saveButton" });
    }

    [Fact]
    public async Task Cancelled_identity_dialog_cancellation_invokes_nothing()
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, ExternalWindowRef dialog) = ShowLoadedEditorAndIdentityDialog(h);
        h.Locator.OwnedDialogs.Add(dialog);
        h.Locator.PutInForeground(dialog);
        using CancellationTokenSource cancelled = new();
        cancelled.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => h.Driver.CancelIdentityDialogAsync(
            editor, dialog, MeituFakes.Baseline().DocumentIdentity!, cancelled.Token));

        h.Elements.Invocations.ShouldBeEmpty();
        h.Elements.ValueReads.ShouldBeEmpty();
    }

    [Fact]
    public async Task Save_activation_reacquires_a_replaced_dialog_and_its_controls()
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, ExternalWindowRef dialog) = ShowLoadedEditorAndIdentityDialog(h);
        ExternalWindowRef successor = dialog with { Handle = new WindowHandle(0x6001) };
        h.Elements.AddIdentityDialogControl(successor.Handle, "MainWindow.wName.fileNameEdit", "", "Edit", "QLineEdit",
            UiPatternKind.Value, editor.Process.ProcessId);
        h.Elements.AddIdentityDialogControl(successor.Handle, "MainWindow.titleFrame.closeButton", "\uE0E6", "Button", "IconFontButton",
            UiPatternKind.Invoke, editor.Process.ProcessId);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", "PF_IDENTITY_A_副本");
        h.Elements.OnInvoke = invoked =>
        {
            if (invoked.EndsWith(".saveButton", StringComparison.Ordinal))
            {
                h.Locator.OwnedDialogs.Add(dialog);
                h.Locator.PutInForeground(editor.Window);
            }
            else if (invoked.EndsWith(".titleFrame.closeButton", StringComparison.Ordinal))
            {
                h.Locator.OwnedDialogs.Remove(successor);
                h.Locator.PutInForeground(editor.Window);
            }
        };
        h.Locator.OnActivate = activated =>
        {
            if (activated.Handle != dialog.Handle) return;
            h.Locator.OwnedDialogs.Remove(dialog);
            h.Locator.OwnedDialogs.Add(successor);
            h.Locator.PutInForeground(successor);
        };

        var result = await h.Driver.ConfirmWorkingCopyIdentityAsync(editor, "PF_IDENTITY_A.png", CancellationToken.None);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Failure.TechnicalDetail : string.Empty);
        h.Locator.Refresh(successor.Handle).IsFailure.ShouldBeTrue();
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task Observed_B_cannot_validate_expected_A_and_the_dialog_is_still_cancelled()
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, _) = ShowLoadedEditorAndIdentityDialog(h);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", "PF_IDENTITY_B_副本");

        OperationResult<MeituStateSnapshot> confirmed = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        confirmed.IsFailure.ShouldBeTrue();
        confirmed.Failure.Code.ShouldBe(FailureCode.MeituUnknownState);
        h.Elements.Invocations.ShouldContain("MainWindow.titleFrame.closeButton");
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("\uE0E6")]
    [InlineData("\uE0EA")]
    [InlineData("\uE0EF")]
    public async Task Save_identity_probe_cancels_with_each_observed_close_icon(string closeIcon)
    {
        const string closePath = ".SaveMaskWidget.widgetRight.titleFrame.closeButton";
        MeituBaseline baseline = MeituFakes.Baseline();
        baseline = baseline with
        {
            DocumentIdentity = baseline.DocumentIdentity! with
            {
                CancelControl = new MeituControlSignature(
                    "\uE0E6", closePath, "Button", "proui::IconFontButton", UiPatternKind.Invoke),
            },
        };
        Harness h = BuildWith(baseline);
        (MeituTarget editor, ExternalWindowRef dialog) = ShowLoadedEditorAndIdentityDialog(h);
        h.Elements.Remove(dialog.Handle, "MainWindow.titleFrame.closeButton");
        string closeId = "MainWindow.MaskDialog.MaskCenterWidget" + closePath;
        h.Elements.AddIdentityDialogControl(dialog.Handle, closeId, closeIcon,
            "Button", "proui::IconFontButton", UiPatternKind.Invoke, editor.Process.ProcessId);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", "PF_IDENTITY_A_副本");

        var result = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Failure.TechnicalDetail : string.Empty);
        h.Locator.Refresh(dialog.Handle).IsFailure.ShouldBeTrue();
        h.Elements.Invocations.ShouldBe(new[] { "MainWindow.editorPage.saveButton", closeId });
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task Exact_Save_identity_is_accepted_from_the_signed_cutout_result_screen()
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, _) = ShowLoadedEditorAndIdentityDialog(h);
        h.Elements.SetTexts(editor.Window.Handle, [.. MeituFakes.BackgroundCompletedTexts()]);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", "PF_IDENTITY_A_副本");

        OperationResult<MeituStateSnapshot> confirmed = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        confirmed.IsSuccess.ShouldBeTrue(confirmed.IsFailure ? confirmed.Failure.TechnicalDetail : string.Empty);
        confirmed.Value.State.ShouldBe(MeituStartingState.KnownEditorWithExpectedWorkingCopy);
        h.Elements.Invocations.ShouldContain("MainWindow.editorPage.saveButton");
        h.Elements.Invocations.ShouldContain("MainWindow.titleFrame.closeButton");
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task Unrelated_Save_identity_is_refused_from_the_signed_cutout_result_screen()
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, _) = ShowLoadedEditorAndIdentityDialog(h);
        h.Elements.SetTexts(editor.Window.Handle, [.. MeituFakes.BackgroundCompletedTexts()]);
        h.Elements.SetReadValue("MainWindow.wName.fileNameEdit", "OTHER_IMAGE_副本");

        OperationResult<MeituStateSnapshot> confirmed = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        confirmed.IsFailure.ShouldBeTrue();
        confirmed.Failure.Context["observedIdentity"].ShouldBe("OTHER_IMAGE_副本");
        h.Elements.Invocations.ShouldContain("MainWindow.titleFrame.closeButton");
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_wrong_owner_Save_dialog_is_never_read_or_cancelled()
    {
        Harness h = Build(meituInForeground: true);
        MeituTarget editor = ShowLoadedEditor(h);
        ExternalWindowRef wrongOwner = MeituFakes.Window(
            handle: 0x6000, owningProcessId: 9999, title: "Form", className: "QtSaveDialog");
        h.Elements.AddIdentityDialogControl(
            wrongOwner.Handle, "MainWindow.wName.fileNameEdit", "", "Edit", "QLineEdit", UiPatternKind.Value, 9999);
        h.Elements.OnInvoke = invoked =>
        {
            if (invoked.EndsWith(".saveButton", StringComparison.Ordinal))
            {
                h.Locator.OwnedDialogs.Add(wrongOwner);
                h.Locator.PutInForeground(wrongOwner);
            }
        };

        OperationResult<MeituStateSnapshot> confirmed = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        confirmed.IsFailure.ShouldBeTrue();
        h.Elements.ValueReads.ShouldBeEmpty();
        h.Elements.Invocations.ShouldNotContain("MainWindow.titleFrame.closeButton");
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task Duplicate_identity_value_controls_fail_closed_then_use_only_signed_Cancel()
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, ExternalWindowRef dialog) = ShowLoadedEditorAndIdentityDialog(
            h, fileNameControlCount: 2);

        OperationResult<MeituStateSnapshot> confirmed = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        confirmed.IsFailure.ShouldBeTrue();
        confirmed.Failure.TechnicalDetail.ShouldContain("matched 2 elements");
        h.Elements.ValueReads.ShouldBeEmpty();
        h.Elements.Invocations.ShouldContain("MainWindow.titleFrame.closeButton");
        h.Locator.Refresh(dialog.Handle).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task A_missing_identity_value_control_fails_closed_then_uses_only_signed_Cancel()
    {
        Harness h = Build(meituInForeground: true);
        (MeituTarget editor, _) = ShowLoadedEditorAndIdentityDialog(h, fileNameControlCount: 0);

        OperationResult<MeituStateSnapshot> confirmed = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        confirmed.IsFailure.ShouldBeTrue();
        h.Elements.ValueReads.ShouldBeEmpty();
        h.Elements.Invocations.ShouldContain("MainWindow.titleFrame.closeButton");
        h.Elements.ValueWrites.ShouldBeEmpty();
    }

    [Fact]
    public async Task Target_lost_immediately_before_Save_records_no_input_sent()
    {
        Harness h = Build(meituInForeground: true);
        MeituTarget editor = ShowLoadedEditor(h);
        h.Elements.OnReadTextSnapshot = _ =>
            h.Locator.Foreground = new ForegroundIdentity(new WindowHandle(0xE1E1), 777, "explorer");

        OperationResult<MeituStateSnapshot> confirmed = await h.Driver.ConfirmWorkingCopyIdentityAsync(
            editor, "PF_IDENTITY_A.png", CancellationToken.None);

        confirmed.IsFailure.ShouldBeTrue();
        confirmed.Failure.Code.ShouldBe(FailureCode.MeituTargetLost);
        confirmed.Failure.Context["inputSent"].ShouldBe("false");
        h.Elements.Invocations.ShouldBeEmpty();
        h.Elements.ValueReads.ShouldBeEmpty();
    }

    private static MeituTarget ShowLoadedEditor(Harness h)
    {
        ExternalWindowRef editorWindow = h.Target.Window with { Title = MeituFakes.EditorTitle };
        h.Locator.Replace(h.Target.Process, editorWindow);
        h.Locator.PutInForeground(editorWindow);
        h.Elements.SetTexts(editorWindow.Handle, [.. MeituFakes.EditorMarkers]);
        h.Elements.AddEditorSaveControl(editorWindow.Handle, h.Target.Process.ProcessId);
        return h.Target with { Window = editorWindow };
    }

    private static (MeituTarget Editor, ExternalWindowRef Dialog) ShowLoadedEditorAndIdentityDialog(
        Harness h, int fileNameControlCount = 1)
    {
        MeituTarget editor = ShowLoadedEditor(h);
        ExternalWindowRef dialog = MeituFakes.Window(
            handle: 0x6000,
            owningProcessId: h.Target.Process.ProcessId,
            title: "Form",
            className: "QtSaveDialog") with { OwnerHandle = editor.Window.Handle };

        for (int index = 0; index < fileNameControlCount; index++)
        {
            h.Elements.AddIdentityDialogControl(
                dialog.Handle, "MainWindow.wName.fileNameEdit", "", "Edit", "QLineEdit",
                UiPatternKind.Value, h.Target.Process.ProcessId);
        }

        h.Elements.AddIdentityDialogControl(
            dialog.Handle, "MainWindow.titleFrame.closeButton", "\uE0E6", "Button", "IconFontButton",
            UiPatternKind.Invoke, h.Target.Process.ProcessId);

        h.Elements.OnInvoke = invoked =>
        {
            if (invoked.EndsWith(".saveButton", StringComparison.Ordinal))
            {
                h.Locator.OwnedDialogs.Add(dialog);
                h.Locator.PutInForeground(dialog);
            }
            else if (invoked.EndsWith(".titleFrame.closeButton", StringComparison.Ordinal))
            {
                h.Locator.OwnedDialogs.Remove(dialog);
                h.Locator.PutInForeground(editor.Window);
            }
        };

        return (editor, dialog);
    }
}
