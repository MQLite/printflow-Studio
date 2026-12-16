using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using PrintFlow.App.Composition;
using PrintFlow.App.Navigation;
using PrintFlow.App.ViewModels;
using PrintFlow.App.Views;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Configuration;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Integration.Ui;

[Collection(SqliteCollection.Name)]
public sealed class ExternalPrnUiTests
{
    [Theory]
    [InlineData("zh-CN", "生成 PRN")]
    [InlineData("en", "Generate PRN")]
    public void Home_window_binds_localized_export_and_history_actions(string culture, string generateLabel)
    {
        using TempWorkspace workspace = new();
        WpfRendering.OnStaThread(() =>
        {
            using OperatorCultureScope language = new(culture);
            var vm = new ExternalTiffDraftViewModel(new PrintFlow.Infrastructure.Prn.FileExternalTiffDraft(workspace.Root));
            var window = new ExternalTiffDraftWindow(vm);
            window.Measure(new Size(1080, 660));
            window.Arrange(new Rect(0, 0, 1080, 660));
            window.UpdateLayout();
            window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            var generate = (ReviewApprovalButton)window.FindName("Generate");
            generate.Content.ShouldBe(generateLabel);
            generate.Command.ShouldBeSameAs(vm.GenerateCommand);
            generate.IsEnabled.ShouldBeFalse();
            vm.ShowHistory = true;
            window.UpdateLayout();
            window.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
            var retry = (ReviewApprovalButton)window.FindName("Retry");
            retry.Command.ShouldBeSameAs(vm.RetryCommand);
            retry.IsEnabled.ShouldBeFalse();
            var inspect = (Button)window.FindName("Inspect");
            inspect.Command.ShouldBeSameAs(vm.InspectCommand);
            inspect.IsEnabled.ShouldBeFalse();
            var recover = (ReviewApprovalButton)window.FindName("Recover");
            recover.Command.ShouldBeSameAs(vm.RecoverCommand);
            recover.IsEnabled.ShouldBeFalse();
            var open = (Button)window.FindName("OpenFolder");
            open.Command.ShouldBeSameAs(vm.OpenFolderCommand);
            open.IsEnabled.ShouldBeFalse();
            window.DataContext = null;
            window.Close();
        });
    }

    [Fact]
    public async Task Home_generates_once_then_reopens_and_retries_the_frozen_request()
    {
        using TempApplication application = new();
        using TempWorkspace output = new();
        var database = new SqliteConnectionFactory(application.DatabasePath);
        using (var db = database.Open()) MigrationRunner.Migrate(db).IsSuccess.ShouldBeTrue();
        var publisher = new RecordingPublisher(new SqlitePrnJobRepository(database));
        var picker = new Picker();
        var shell = new Shell();
        using var services = ServiceRegistration.BuildServiceProvider(
            PrintFlowConfiguration.LoadFromFile(application.ConfigurationFilePath), application.WorkspaceRoot, database,
            overrides =>
            {
                overrides.AddSingleton<IPrnPublicationService>(publisher);
                overrides.AddSingleton<IDeliveryFolderPicker>(picker);
                overrides.AddSingleton<ICorrectionFolderShell>(shell);
            });
        var create = services.GetRequiredService<HomeViewModel>().CreateTiffDraft.ShouldNotBeNull();
        var vm = create();
        await vm.LoadAsync();
        var source = ProductionTiffFixture.Write(output.Root, new(PixelWidth: 120, PixelHeight: 60));
        await vm.ImportAsync([source]);
        var line = vm.Lines.Single();
        line.Copies = "2";
        await vm.ConfirmCommand.ExecuteAsync(line);
        await vm.PreviewCommand.ExecuteAsync(null);
        vm.CanGenerate.ShouldBeFalse();
        await vm.GenerateCommand.ExecuteAsync(null);
        publisher.Calls.ShouldBeEmpty();
        await vm.ConfirmLayoutCommand.ExecuteAsync(null);
        var confirmed = vm.ConfirmedLayout.ShouldNotBeNull();
        vm.CanGenerate.ShouldBeTrue();
        // Cancelling the folder picker leaves the confirmation available for the next click.
        await vm.GenerateCommand.ExecuteAsync(null);
        vm.CanGenerate.ShouldBeTrue();
        publisher.Calls.ShouldBeEmpty();
        picker.Folder = Directory.CreateDirectory(Path.Combine(output.Root, "first")).FullName;
        var draft = services.GetRequiredService<IExternalTiffDraft>();
        draft.Confirm(line.Item.Id, 3, line.Item.WidthMm!.Value, line.Item.HeightMm!.Value);
        await vm.GenerateCommand.ExecuteAsync(null);
        publisher.Calls.ShouldBeEmpty();
        vm.Message.ShouldContain("changed");
        draft.Confirm(line.Item.Id, 2, line.Item.WidthMm.Value, line.Item.HeightMm.Value);
        picker.Folder = output.Root;
        await vm.ExportOptions!.BrowseCommand.ExecuteAsync(null);
        string preview = vm.TargetPreview;
        vm.PrnFileName = "订单A";
        vm.TargetPreview.ShouldBe(Path.Combine(output.Root, "订单A.prn"));
        vm.PrnFileName = " ";
        vm.TargetPreview.ShouldBe(preview);
        var generate = vm.GenerateCommand.ExecuteAsync(null);
        try
        {
            await publisher.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            vm.Publishing.ShouldBeTrue();
            vm.CanGenerate.ShouldBeFalse();
            await vm.GenerateCommand.ExecuteAsync(null);
        }
        finally { publisher.Resume.TrySetResult(); }
        await generate;
        vm.CanGenerate.ShouldBeFalse();
        vm.ShowHistory.ShouldBeTrue();
        var first = vm.History.Single();
        var failed = first.Item.Progress.Attempts.Single();
        var request = first.Item.Job.RequestId;
        var target = Path.Combine(output.Root, DateTime.Now.ToString("ddMMyyyy", System.Globalization.CultureInfo.InvariantCulture) + "#1.prn");
        vm.RecordedTarget.ShouldBe(target);
        publisher.Calls.Single().ShouldBe((request, target, (Guid?)null));
        first.Label.ShouldContain(line.Item.FileName);
        first.Label.ShouldContain(Path.GetFileName(target));
        first.Item.Job.External!.Confirmed.Layout.Placements.ShouldBe(confirmed.Layout.Placements);
        first.Item.Job.Preset.DriverProfile.ShouldBe("V720x2400 8 Pass");
        vm.CanRetry.ShouldBeTrue();
        vm.CanOpenFolder.ShouldBeFalse();

        // Reopen through Home, discard the original draft line, and change the output selection.
        var reopened = create();
        await reopened.LoadAsync();
        await reopened.RemoveCommand.ExecuteAsync(reopened.Lines.Single());
        reopened.ExportOptions!.Folder = Path.Combine(output.Root, "other");
        reopened.SelectedJob!.Item.Job.RequestId.ShouldBe(request);
        reopened.CanRetry.ShouldBeTrue();
        await reopened.RetryCommand.ExecuteAsync(null);
        publisher.Calls.Last().ShouldBe((request, target, (Guid?)failed.AttemptId));
        reopened.RecordedTarget.ShouldBe(target);
        reopened.History.Single().Item.Progress.Attempts.Count.ShouldBe(2);
        reopened.CanRetry.ShouldBeFalse();
        reopened.CanOpenFolder.ShouldBeTrue();
        reopened.OpenFolderCommand.Execute(null);
        shell.Selected.ShouldBe(target);
    }

    private sealed class Picker : IDeliveryFolderPicker
    {
        public string? Folder { get; set; }
        public string? PickFolder(string dialogTitle, string? initialFolder) => Folder;
    }

    private sealed class Shell : ICorrectionFolderShell
    {
        public string? Selected { get; private set; }
        public ShellDispatchResult Open(string absoluteFolder, string? preferredFileName, string? fallbackFileName)
        {
            Selected = Path.Combine(absoluteFolder, preferredFileName!);
            return new(true);
        }
    }

    private sealed class RecordingPublisher(SqlitePrnJobRepository repository) : IPrnPublicationService
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<(Guid Request, string Target, Guid? RetryAfter)> Calls { get; } = [];

        public async Task<OperationResult<PrnExportAttempt>> ExportAsync(Guid requestId, string finalPath,
            CancellationToken token, Guid? retryAfter = null)
        {
            Calls.Add((requestId, finalPath, retryAfter));
            Started.TrySetResult();
            await Resume.Task;
            var job = (await repository.FindByRequestAsync(requestId, token)).Value!;
            var attempt = retryAfter.HasValue
                ? new PrnExportAttempt(Guid.NewGuid(), PrnAttemptOutcome.Exported, "synthetic",
                    new(finalPath, 1, Sha256.FromBytes(SHA256.HashData(new byte[] { 1 }))), null)
                : new PrnExportAttempt(Guid.NewGuid(), PrnAttemptOutcome.Failed, "synthetic", null,
                    "Workstation busy", PrnAttemptFailure.WorkstationUnavailable);
            var saved = await repository.RecordAttemptAsync(job.JobId, attempt, token);
            saved.IsSuccess.ShouldBeTrue(saved.ToString());
            return attempt;
        }

        public Task<OperationResult<PrintFlow.Domain.Results.Unit>> RecoverPendingAsync(CancellationToken token) => throw new NotSupportedException();
    }
}
