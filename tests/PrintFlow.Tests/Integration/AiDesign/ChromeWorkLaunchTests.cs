using System.IO;
using PrintFlow.Infrastructure.AiDesign;
using PrintFlow.NativeHost;
using PrintFlow.Tests.Fixtures;

namespace PrintFlow.Tests.Integration.AiDesign;

public sealed class ChromeWorkLaunchTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mismatched_live_worker_is_reloaded_once_and_reverified_before_submission(bool updated)
    {
        using TempWorkspace files = new();
        using TempWorkspace installation = new();
        var config = new AiDesignBridgeConfiguration(1, "1.0.0", NativeHostBoundaryTests.Origin, files.Root,
            files.Root, AiDesignBridgeConfiguration.TextSubmissionTrialContract, "Default");
        string executable = files.CreateSourceFile("chrome.exe", [1]);
        List<string> launches = [];
        NativeHostSession? session = null;
        async Task<bool> Start(System.Diagnostics.ProcessStartInfo launch)
        {
            string url = launch.ArgumentList[1];
            launches.Add(url);
            if (url.Contains("refresh.html#"))
            {
                await session!.DisposeAsync();
                session = null;
                return true;
            }
            session = new NativeHostSession(config, config.ExtensionOrigin, installation.Root);
            var hello = NativeMessageCodecTests.Message(payload: new { hostVersion = config.HostVersion, workspaceIdentity = "",
                workContractHash = config.VerifiedWorkContractHash, launchNonce = url.Split('#')[1],
                extensionVersion = updated && launches.Count == 3 ? AiDesignBridgeConfiguration.WorkExtensionVersion : "1.0.0" });
            return (await session.HandleAsync(hello, default)).IsSuccess;
        }
        try
        {
            var result = await ChromeWorkTextSubmission.LaunchVerifiedAsync(config, executable, false, null,
                default, installation.Root, Start);
            launches.Count.ShouldBe(3);
            launches[1].ShouldBe(config.ExtensionOrigin + "refresh.html#" + launches[0].Split('#')[1] + "?version=1.0.1");
            launches[2].ShouldNotBe(launches[0]);
            if (updated)
            {
                result.Error.ShouldBeNull();
                result.Nonce.ShouldBe(launches[2].Split('#')[1]);
            }
            else result.Error.ShouldBe("WorkExtensionVersionMismatch");
        }
        finally { if (session is not null) await session.DisposeAsync(); }
    }

    [Fact]
    public void Cold_launch_targets_only_the_registered_extension_and_named_profile()
    {
        using TempWorkspace files = new();
        var configuration = new AiDesignBridgeConfiguration(1, "1.0.0", NativeHostBoundaryTests.Origin,
            files.Root, files.Root, AiDesignBridgeConfiguration.TextSubmissionTrialContract, "Profile 2");
        string executable = files.CreateSourceFile("chrome.exe", [1]);
        const string nonce = "0123456789ABCDEF0123456789ABCDEF";
        var launch = ChromeWorkTextSubmission.CreateLaunchInfo(configuration, executable, nonce);
        launch.IsSuccess.ShouldBeTrue();
        launch.Value.FileName.ShouldBe(executable);
        launch.Value.UseShellExecute.ShouldBeFalse();
        launch.Value.ArgumentList.ShouldBe(new[]
        {
            "--profile-directory=Profile 2",
            NativeHostBoundaryTests.Origin + "connect.html#" + nonce
        });
        var check = ChromeWorkTextSubmission.CreateLaunchInfo(configuration, executable, nonce, diagnostics: true);
        check.Value.ArgumentList.ShouldNotContain("--new-window");
        check.Value.ArgumentList[^1].ShouldBe(NativeHostBoundaryTests.Origin + "connect.html#" + nonce + "?check=1");
        var conversation = Guid.NewGuid();
        var sourceCheck = ChromeWorkTextSubmission.CreateLaunchInfo(configuration, executable, nonce, diagnostics: true, conversation);
        sourceCheck.Value.ArgumentList[^1].ShouldBe(NativeHostBoundaryTests.Origin + "connect.html#" + nonce + "?check=" + conversation.ToString("D"));
        ChromeWorkTextSubmission.CreateLaunchInfo(configuration with { ChromeProfileDirectory = "..\\Other" }, executable, nonce)
            .IsFailure.ShouldBeTrue();
        ChromeWorkTextSubmission.CreateLaunchInfo(configuration with { VerifiedWorkContractHash = null }, executable, nonce)
            .IsFailure.ShouldBeTrue();
    }
}
