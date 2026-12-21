using Microsoft.Extensions.Time.Testing;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Tests.Fixtures;

namespace PrintFlow.Tests.Unit.Automation;

public sealed class MaintopConnectionTests
{
    private static readonly ExternalProcessRef Process = new(17, @"D:\MainTop\DTP\dtpw.exe", DateTimeOffset.UnixEpoch);
    private static readonly ExternalWindowRef Main = new(new(10), 17, "蒙泰", "OGL_V30_Window",
        new(0, 0, 1200, 800), true, false, true);
    private static readonly ExternalWindowRef Palette = new(new(11), 17, "靠齐与分布", "#32770",
        new(49, 92, 260, 216), true, false, true) { OwnerHandle = Main.Handle };
    private readonly FakeWindowLocator locator = new();
    private readonly FakeTimeProvider clock = new(DateTimeOffset.UnixEpoch);
    private (int Clients, int Documents, bool CanCreate) workspace = (1, 1, true);
    private Action? onPause;
    private bool alignmentControls = true;

    private MaintopDocumentWindow.Connection Connection() => new(locator, (_, _) => workspace, _ => alignmentControls, clock, () =>
    {
        clock.Advance(TimeSpan.FromSeconds(1));
        onPause?.Invoke();
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Cold_launch_requires_two_verified_path_samples_for_the_same_process(bool reused)
    {
        locator.LaunchResult = Process with { ExecutablePath = @"D:\startup\dtpw.exe" };
        locator.LaunchedProcessNeverShowsWindow = true;
        int polls = 0;
        onPause = () =>
        {
            locator.ActivationRequests.ShouldBe(0);
            polls++;
            locator.RunningProcesses[0] = reused && polls > 1
                ? Process with { StartedUtc = Process.StartedUtc.AddSeconds(2) } : Process;
            locator.Replace(Process, Main);
        };
        var connection = Connection();
        if (reused)
        {
            Should.Throw<InvalidOperationException>(() => connection.WaitForMain(() => true, default));
            var context = new Dictionary<string, string>();
            connection.RecordFailure(context, null);
            context["launchPath"].ShouldBe(locator.LaunchResult.ExecutablePath);
            context["identityMismatch"].ShouldBe("StartedUtc");
            locator.ActivationRequests.ShouldBe(0);
        }
        else
        {
            connection.WaitForMain(() => true, default).Process.ShouldBe(Process);
            locator.ActivationRequests.ShouldBe(1);
        }
        polls.ShouldBe(2);
        locator.LaunchCount.ShouldBe(1);
    }

    [Fact]
    public void Settings_wait_for_the_exact_child_and_reject_ambiguous_peers_even_in_foreground()
    {
        var white = Palette with { Title = "白墨设定", OwnerHandle = new(20) };
        var surface = Palette with { Handle = new(21), ClassName = "OGL_V30_Window", Title = "" };
        nint Select(nint foreground, params ExternalWindowRef[] dialogs) =>
            MaintopDocumentWindow.SelectSettingsChild(dialogs, white.Title, 17, 10, 20, foreground);
        Select(21, white, surface).ShouldBe((nint)0);
        Select(11, surface, white).ShouldBe((nint)11);
        Select(21, surface).ShouldBe((nint)0);
        Should.Throw<InvalidOperationException>(() => Select(11, white, surface with { Title = "错误" }));
        Should.Throw<InvalidOperationException>(() => Select(11, white, surface with { OwnerHandle = new(22) }));
        Should.Throw<InvalidOperationException>(() => Select(11, white, white with { Handle = new(23) }));
    }

    [Fact]
    public void White_ink_dialog_is_reported_even_when_an_untitled_surface_is_first()
    {
        locator.Register(Process, Main with { IsEnabled = false });
        locator.OwnedDialogs.Add(Palette with { Title = "", ClassName = "OGL_V30_Window" });
        locator.OwnedDialogs.Add(Palette with { Title = "白墨设定", Handle = new(15) });
        var error = Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default));
        error.Message.ShouldContain("白墨设定");
        error.Message.ShouldContain("取消");
        locator.ActivationRequests.ShouldBe(0);
    }

    [Fact]
    public void Focus_recovery_refuses_same_title_on_another_process_handle_owner_or_disabled_dialog()
    {
        MaintopDocumentWindow.VerifyRecoveryTarget(Process, Palette, Palette);
        foreach (var changed in new[] { Palette with { OwningProcessId = 999 }, Palette with { Handle = new(45) },
            Palette with { OwnerHandle = new(45) }, Palette with { IsEnabled = false }, Palette with { Title = "错误" },
            Palette with { ClassName = "Other" } })
            Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.VerifyRecoveryTarget(Process, Palette, changed));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void Existing_workspace_does_not_require_an_open_document(int documents)
    {
        locator.Register(Process, Main);
        workspace = (1, documents, true);
        Connection().WaitForMain(() => true, default).Main.ShouldBe(Main);
        locator.LaunchCount.ShouldBe(0);
        locator.ActivationRequests.ShouldBe(1);
    }

    [Fact]
    public async Task Cold_start_reports_progress_until_the_empty_workspace_and_new_command_are_ready()
    {
        locator.LaunchResult = Process;
        locator.LaunchedProcessNeverShowsWindow = true;
        workspace = (0, 0, false);
        int polls = 0;
        onPause = () =>
        {
            if (++polls == 1) locator.Replace(Process, Main);
            if (polls == 2) workspace = (1, 0, false);
            if (polls == 3) workspace = (1, 0, true);
        };
        var progress = new DesktopOperationProgress();
        var result = await progress.TrackAsync("Maintop", "Prn", () =>
            Task.FromResult(OperationResult.Ok(Connection().WaitForMain(() => true, default).Main)));
        result.Value.ShouldBe(Main);
        progress.Current!.Steps.Select(s => s.Key).ShouldBe(["Check", "MaintopMain", "MaintopWorkspace"]);
        progress.Current.Steps[^1].Argument.ShouldBe("2");
        polls.ShouldBe(3);
        locator.LaunchCount.ShouldBe(1);
    }

    [Fact]
    public void New_document_waits_for_a_named_dialog_without_accepting_the_untitled_startup_window()
    {
        const string title = "建立新文件";
        MaintopDocumentWindow.MatchesDialog(title, "OGL_V30_Window", "").ShouldBeFalse();
        MaintopDocumentWindow.MatchesDialog(title, "#32770", "").ShouldBeFalse();
        MaintopDocumentWindow.MatchesDialog(title, "#32770", title).ShouldBeTrue();
        Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.MatchesDialog(title, "#32770", "打印"));
        Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.MatchesDialog(title, "Other", title));
        Should.Throw<InvalidOperationException>(() => MaintopDocumentWindow.MatchesDialog("指定打印文件名", "#32770", ""));
    }

    [Fact]
    public void Alignment_palette_can_stay_open()
    {
        locator.Register(Process, Main);
        locator.OwnedDialogs.Add(Palette);
        Connection().WaitForMain(() => true, default).Main.ShouldBe(Main);
        locator.OwnedDialogs.ShouldHaveSingleItem().ShouldBe(Palette);
    }

    [Fact]
    public void Print_dialog_beside_palette_blocks_activation_and_reports_the_actual_blocker()
    {
        locator.Register(Process, Main with { IsEnabled = false });
        locator.OwnedDialogs.Add(Palette);
        locator.OwnedDialogs.Add(Palette with { Handle = new(12), Title = "打印" });
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("打印");
        locator.ActivationRequests.ShouldBe(0);
    }

    [Theory]
    [InlineData("wrong owner")]
    [InlineData("wrong process")]
    [InlineData("wrong class")]
    [InlineData("wrong controls")]
    [InlineData("unknown dialog")]
    [InlineData("disabled main")]
    public void Only_a_verified_modeless_palette_is_allowed(string scenario)
    {
        locator.Register(Process, Main with { IsEnabled = scenario != "disabled main" });
        alignmentControls = scenario != "wrong controls";
        locator.OwnedDialogs.Add(scenario switch
        {
            "wrong owner" => Palette with { OwnerHandle = new(99) },
            "wrong process" => Palette with { OwningProcessId = 99 },
            "wrong class" => Palette with { ClassName = "Other" },
            "unknown dialog" => Palette with { Title = "保存文件" },
            _ => Palette
        });
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default));
        locator.ActivationRequests.ShouldBe(0);
    }

    [Fact]
    public void Activation_does_not_bypass_a_new_dialog()
    {
        locator.Register(Process, Main);
        locator.OnActivate = _ => locator.OwnedDialogs.Add(Palette with { Title = "另存为" });
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("另存为");
        locator.ActivationRequests.ShouldBe(1);
    }

    [Fact]
    public void A_single_replacement_is_verified_without_launching_or_reusing_the_old_window()
    {
        var next = Process with { ProcessId = 21, StartedUtc = Process.StartedUtc.AddSeconds(1) };
        var nextRoot = Main with { OwningProcessId = 21, Handle = new(22) };
        locator.Register(Process);
        onPause = () =>
        {
            locator.DeadProcessIds.Add(Process.ProcessId);
            locator.RunningProcesses.Clear();
            locator.Register(next, nextRoot);
        };
        var result = Connection().WaitForMain(() => true, default);
        result.Process.ShouldBe(next);
        result.Main.ShouldBe(nextRoot);
        locator.LaunchCount.ShouldBe(0);
        locator.ActivationRequests.ShouldBe(1);
    }

    [Fact]
    public void Exit_after_activation_never_hands_off_to_a_replacement_window()
    {
        locator.Register(Process, Main);
        locator.OnActivate = _ =>
        {
            locator.DeadProcessIds.Add(Process.ProcessId);
            locator.RunningProcesses.Clear();
            locator.Register(Process with { ProcessId = 21 }, Main with { OwningProcessId = 21, Handle = new(22) });
        };
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("退出");
        locator.ActivationRequests.ShouldBe(1);
    }

    [Fact]
    public void Process_exit_is_bounded_and_does_not_relaunch()
    {
        locator.Register(Process);
        onPause = () => locator.DeadProcessIds.Add(Process.ProcessId);
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("退出");
        locator.LaunchCount.ShouldBe(0);
        locator.ActivationRequests.ShouldBe(0);
        clock.GetUtcNow().ShouldBeLessThan(DateTimeOffset.UnixEpoch.AddSeconds(10));
    }

    [Fact]
    public void Multiple_processes_or_clients_are_never_guessed()
    {
        locator.Register(Process, Main);
        locator.RunningProcesses.Add(Process with { ProcessId = 42 });
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("多个蒙泰进程");
        locator.RunningProcesses.RemoveAt(1);
        workspace = (2, 1, true);
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("多个工作区");
        locator.ActivationRequests.ShouldBe(0);
    }

    [Fact]
    public void Foreground_refusal_is_bounded_and_does_not_repeatedly_steal_focus()
    {
        locator.Register(Process, Main);
        locator.RefuseActivation = true;
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("前台");
        locator.ActivationRequests.ShouldBe(1);
    }

    [Fact]
    public void Cancellation_and_lease_loss_stop_polling_before_activation()
    {
        locator.Register(Process);
        using var cancellation = new CancellationTokenSource();
        onPause = cancellation.Cancel;
        Should.Throw<OperationCanceledException>(() => Connection().WaitForMain(() => true, cancellation.Token));
        bool active = true;
        onPause = () => active = false;
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => active, default));
        locator.ActivationRequests.ShouldBe(0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Workspace_timeout_reports_structure_and_scopes_evidence_to_the_main_window(bool captureFails)
    {
        locator.Register(Process, Main);
        workspace = (0, 0, false);
        var connection = Connection();
        var evidence = new RecordingEvidenceSink { Fails = captureFails };
        var context = new Dictionary<string, string>();
        Should.Throw<TimeoutException>(() => connection.WaitForMain(() => true, default))
            .Message.ShouldContain("工作区");
        connection.RecordFailure(context, evidence);
        context["workspace"].ShouldContain("MDIClient=0");
        context["process"].ShouldContain("17");
        context["windows"].ShouldContain("OGL_V30_Window");
        evidence.Captures.ShouldHaveSingleItem().WindowTitle.ShouldBe(Main.Title);
        context.ContainsKey("screenshotPath").ShouldBe(!captureFails);
        context.ContainsKey("captureFailure").ShouldBe(captureFails);
    }

    [Fact]
    public void No_capture_after_window_ownership_changes()
    {
        locator.Register(Process, Main);
        locator.OwnedDialogs.Add(Palette with { Title = "打印" });
        var connection = Connection();
        Should.Throw<InvalidOperationException>(() => connection.WaitForMain(() => true, default));
        locator.OwnedDialogs[0] = locator.OwnedDialogs[0] with { OwningProcessId = 99 };
        var evidence = new RecordingEvidenceSink();
        connection.RecordFailure([], evidence);
        evidence.Captures.ShouldBeEmpty();
    }

    [Fact]
    public void Startup_dialog_before_a_workspace_is_reported_immediately()
    {
        locator.Register(Process, Palette with { Title = "恢复文件", OwnerHandle = WindowHandle.None });
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("恢复文件");
        locator.ActivationRequests.ShouldBe(0);
    }

    [Fact]
    public void Two_startup_processes_must_settle_to_one_before_activation()
    {
        locator.Register(Process, Main);
        locator.RunningProcesses.Add(Process with { ProcessId = 42 });
        onPause = () =>
        {
            locator.ActivationRequests.ShouldBe(0);
            locator.RunningProcesses.RemoveAt(1);
        };
        Connection().WaitForMain(() => true, default).Main.ShouldBe(Main);
        locator.ActivationRequests.ShouldBe(1);
        locator.LaunchCount.ShouldBe(0);
    }

    [Fact]
    public void Missing_process_after_activation_times_out_without_relaunching()
    {
        locator.Register(Process, Main);
        locator.OnActivate = _ => locator.RunningProcesses.Clear();
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("无法核实");
        clock.GetUtcNow().ShouldBe(DateTimeOffset.UnixEpoch.AddSeconds(2));
        locator.ActivationRequests.ShouldBe(1);
        locator.LaunchCount.ShouldBe(0);
    }

    [Fact]
    public void A_missing_snapshot_after_activation_can_recover_only_the_same_process()
    {
        locator.Register(Process, Main);
        locator.OnActivate = _ => locator.RunningProcesses.Clear();
        onPause = () => locator.RunningProcesses.Add(Process with { ExecutablePath = Process.ExecutablePath.ToUpperInvariant() });
        Connection().WaitForMain(() => true, default).Process.ShouldBe(Process);
        locator.ActivationRequests.ShouldBe(1);
        locator.LaunchCount.ShouldBe(0);
    }

    [Fact]
    public void A_reused_pid_during_handoff_is_refused_with_both_start_times()
    {
        locator.Register(Process, Main);
        locator.OnActivate = _ => locator.RunningProcesses[0] = Process with { StartedUtc = Process.StartedUtc.AddSeconds(1) };
        var connection = Connection();
        Should.Throw<InvalidOperationException>(() => connection.WaitForMain(() => true, default));
        var context = new Dictionary<string, string>();
        connection.RecordFailure(context, null);
        context["process"].ShouldContain("00:00:00");
        context["observedProcesses"].ShouldContain("00:00:01");
        locator.ActivationRequests.ShouldBe(1);
    }

    [Fact]
    public void A_changed_root_after_activation_cannot_be_adopted()
    {
        locator.Register(Process, Main);
        locator.OnActivate = _ => locator.Replace(Process, Main with { Handle = new(100) });
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("主窗口已变化");
        locator.ActivationRequests.ShouldBe(1);
    }

    [Fact]
    public void A_second_process_exit_stops_even_if_another_instance_is_available()
    {
        locator.Register(Process);
        int pid = Process.ProcessId;
        onPause = () =>
        {
            locator.DeadProcessIds.Add(pid);
            locator.RunningProcesses.Clear();
            locator.Register(Process with { ProcessId = ++pid });
        };
        Should.Throw<InvalidOperationException>(() => Connection().WaitForMain(() => true, default))
            .Message.ShouldContain("退出");
        pid.ShouldBe(Process.ProcessId + 2);
        locator.ActivationRequests.ShouldBe(0);
    }

    [Fact]
    public void No_visible_window_times_out_without_photographing_the_desktop()
    {
        locator.Register(Process);
        var connection = Connection();
        var evidence = new RecordingEvidenceSink();
        Should.Throw<TimeoutException>(() => connection.WaitForMain(() => true, default))
            .Message.ShouldContain("主窗口");
        var context = new Dictionary<string, string>();
        connection.RecordFailure(context, evidence);
        context["waitStage"].ShouldBe("MaintopMain");
        clock.GetUtcNow().ShouldBe(DateTimeOffset.UnixEpoch.AddSeconds(90));
        evidence.Captures.ShouldBeEmpty();
    }
}
