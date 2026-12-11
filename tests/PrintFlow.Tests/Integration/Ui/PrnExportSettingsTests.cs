using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using PrintFlow.App.Composition;
using PrintFlow.App.Navigation;
using PrintFlow.App.ViewModels;
using PrintFlow.App.Views;
using PrintFlow.Domain.Settings;
using PrintFlow.Infrastructure.Configuration;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;

namespace PrintFlow.Tests.Integration.Ui;

[Collection(SqliteCollection.Name)]
public sealed class PrnExportSettingsTests
{
    [Fact]
    public async Task Home_opens_each_layout_with_a_fresh_copy_of_the_saved_settings()
    {
        using TempApplication application = new();
        using TempWorkspace output = new();
        var database = new SqliteConnectionFactory(application.DatabasePath);
        using (var connection = database.Open()) MigrationRunner.Migrate(connection).IsSuccess.ShouldBeTrue();
        using var services = ServiceRegistration.BuildServiceProvider(
            PrintFlowConfiguration.LoadFromFile(application.ConfigurationFilePath), application.WorkspaceRoot, database,
            collection => collection.AddSingleton<IDeliveryFolderPicker>(new Picker { Next = output.Root }));
        var settings = services.GetRequiredService<SettingsViewModel>();
        var home = services.GetRequiredService<HomeViewModel>();
        var create = home.CreateTiffDraft.ShouldNotBeNull();
        var first = create();
        await first.LoadAsync();
        await first.ExportOptions!.BrowseCommand.ExecuteAsync(null);
        first.ExportOptions.Folder.ShouldBe(output.Root);
        settings.PrnExport.ShouldNotBeNull().Folder.ShouldBeEmpty();
        var next = create();
        await next.LoadAsync();
        next.ExportOptions!.Folder.ShouldBeEmpty();
    }

    [Fact]
    public void Workstation_selector_shows_the_unverified_engine_disabled() => WpfRendering.OnStaThread(() =>
    {
        using TempWorkspace workspace = new();
        var options = new PrnExportOptionsViewModel(new Picker(), new PrnExportFolder(workspace.Root, []),
            PrnDeviceProfile.Workstation);
        var view = new PrnExportOptionsView { DataContext = options };
        view.Measure(new Size(600, 150));
        view.Arrange(new Rect(0, 0, 600, 150));
        view.UpdateLayout();
        view.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { }));
        var combo = (ComboBox)view.FindName("Method");
        combo.SelectedValue.ShouldBe(PrnGenerationMethod.Maintop);
        var openSource = (ComboBoxItem)combo.Items[1];
        openSource.IsEnabled.ShouldBeFalse();
        openSource.Content.ToString()!.ShouldContain("HS 3200 DTF");
    });

    [Fact]
    public async Task Unwritable_folder_explains_the_failure_and_blocks_the_settings_batch_until_reselected()
    {
        using SettingsScreenHarness harness = new();
        using TempWorkspace workspace = new();
        var denied = Directory.CreateDirectory(Path.Combine(workspace.Root, "denied"));
        var security = denied.GetAccessControl();
        using var identity = WindowsIdentity.GetCurrent();
        var rule = new FileSystemAccessRule(identity.User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
        security.AddAccessRule(rule);
        denied.SetAccessControl(security);
        var checker = new PrnExportFolder(workspace.Root, [denied.Parent!.CreateSubdirectory("managed").FullName]);
        checker.Check(denied.FullName).Code.ShouldBe(DeliveryCode.DestinationNotWritable);
        checker.Check(Path.Combine(workspace.Root, "managed")).Code.ShouldBe(DeliveryCode.ProtectedDestination);
        var picker = new Picker { Next = denied.FullName };
        var options = new PrnExportOptionsViewModel(picker, checker, PrnDeviceProfile.Workstation);
        var screen = harness.Create(prnExport: options);
        await screen.OpenAsync(default);
        screen.LogRetentionDays = "42";
        await options.BrowseCommand.ExecuteAsync(null);
        await screen.ApplyCommand.ExecuteAsync(null);
        options.FolderError.ShouldNotBeNullOrEmpty();
        (await harness.Settings.ReadAsync(SettingKey.LogRetentionDays, default)).Value.ShouldBeNull();
        picker.Next = workspace.Root;
        await options.BrowseCommand.ExecuteAsync(null);
        await screen.ApplyCommand.ExecuteAsync(null);
        (await harness.Settings.ReadAsync(SettingKey.PrnExportFolder, default)).Value!.Value.ShouldBe(workspace.Root);
        Directory.GetFiles(workspace.Root).ShouldBeEmpty();
    }

    [Fact]
    public async Task New_jobs_restore_defaults_after_restart_and_keep_overrides_local()
    {
        using SettingsScreenHarness harness = new();
        using TempWorkspace workspace = new();
        var saved = Directory.CreateDirectory(Path.Combine(workspace.Root, "saved")).FullName;
        var once = Directory.CreateDirectory(Path.Combine(workspace.Root, "once")).FullName;
        var draftRoot = Directory.CreateDirectory(Path.Combine(workspace.Root, "draft")).FullName;
        var checker = new PrnExportFolder(draftRoot, [draftRoot]);
        var picker = new Picker { Next = saved };
        PrnExportOptionsViewModel Options() => new(picker, checker, new("test printer", true));
        var preferences = Options();
        var screen = harness.Create(prnExport: preferences);
        await screen.OpenAsync(default);
        preferences.Method.ShouldBe(PrnGenerationMethod.Maintop);
        await preferences.BrowseCommand.ExecuteAsync(null);
        preferences.Method = PrnGenerationMethod.OpenSource;
        await screen.ApplyCommand.ExecuteAsync(null);
        harness.Restart();

        var draft = new FileExternalTiffDraft(draftRoot);
        var job = new ExternalTiffDraftViewModel(draft, harness.Settings, Options());
        await job.LoadAsync();
        job.ExportOptions!.Folder.ShouldBe(saved);
        job.ExportOptions.Method.ShouldBe(PrnGenerationMethod.OpenSource);
        picker.Next = once;
        await job.ExportOptions.BrowseCommand.ExecuteAsync(null);
        job.ExportOptions.Folder.ShouldBe(once);
        job.ExportOptions.Method = PrnGenerationMethod.Maintop;
        await job.LoadAsync();
        job.ExportOptions.Folder.ShouldBe(saved);
        job.ExportOptions.Method.ShouldBe(PrnGenerationMethod.OpenSource);

        var current = new PrnExportOptionsViewModel(picker, checker, PrnDeviceProfile.Workstation);
        var next = new ExternalTiffDraftViewModel(draft, harness.Settings, current);
        Directory.Delete(saved);
        await next.LoadAsync();
        current.Method.ShouldBe(PrnGenerationMethod.Maintop);
        current.Method = PrnGenerationMethod.OpenSource;
        current.Method.ShouldBe(PrnGenerationMethod.Maintop);
        current.FolderError.ShouldNotBeNullOrEmpty();
        await current.BrowseCommand.ExecuteAsync(null);
        current.FolderError.ShouldBeNullOrEmpty();
        current.Folder.ShouldBe(once);
        (await harness.Settings.ReadAsync(SettingKey.PrnExportFolder, default)).Value!.Value.ShouldBe(saved);
    }

    private sealed class Picker : IDeliveryFolderPicker
    {
        internal string? Next { get; set; }
        public string? PickFolder(string dialogTitle, string? initialFolder) => Next;
    }
}
