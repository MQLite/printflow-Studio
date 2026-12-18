using Microsoft.Extensions.DependencyInjection;
using PrintFlow.App.Localisation;
using PrintFlow.App.Navigation;
using PrintFlow.App.Settings;
using PrintFlow.App.Startup;
using PrintFlow.App.ViewModels;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Ids;
using PrintFlow.Infrastructure.Adapters.Fake;
using PrintFlow.Infrastructure.Adapters.Magick;
using PrintFlow.Infrastructure.Adapters.Meitu;
using PrintFlow.Infrastructure.Adapters.OpenAI;
using PrintFlow.Infrastructure.Adapters.Photoshop;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Infrastructure.Configuration;
using PrintFlow.Infrastructure.Diagnostics;
using PrintFlow.Infrastructure.Gate;
using PrintFlow.Infrastructure.Imaging;
using PrintFlow.Infrastructure.Preset;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Infrastructure.Verification;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Workflow.Engine;
using PrintFlow.Workflow.Delivery;
using PrintFlow.Workflow.Prn;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Workflow.Ports;
using PrintFlow.Workflow.Services;
using PrintFlow.App.ViewModels.AiDesign;
using PrintFlow.Workflow.AiDesign;
using PrintFlow.Workflow.AiDesign.Authoring;
using PrintFlow.Infrastructure.AiDesign;
using PrintFlow.Infrastructure.AiDesign.Authoring;
using PrintFlow.Infrastructure.AiDesign.Memorial;
using PrintFlow.Workflow.AiDesign.Memorial;

namespace PrintFlow.App.Composition;

/// <summary>
/// The composition root: the only place in <c>PrintFlow.App</c> permitted to see
/// <c>PrintFlow.Infrastructure</c>.
/// </summary>
/// <remarks>
/// Registration only. Configuration loading, directory creation, database migration, preset
/// verification and crash recovery are the ordered startup <i>sequence</i> and belong to
/// <see cref="ApplicationStartup"/> (Epic 11100 Part 3C1 §4) — keeping them out of here is what
/// makes "recovery runs exactly once, from the primary instance" checkable rather than hoped for.
/// An architecture test asserts that no type outside this namespace references an Infrastructure
/// type.
/// </remarks>
public static class ServiceRegistration
{
    /// <summary>
    /// Registers everything the shell needs, against an already-migrated database.
    /// </summary>
    /// <param name="configuration">The loaded <c>appsettings.json</c>.</param>
    /// <param name="workspaceRootAbsolute">The resolved, already-created workspace root.</param>
    /// <param name="connectionFactory">A factory for the already-migrated database.</param>
    /// <param name="overrides">
    /// Applied last, so a test can substitute one registration without rebuilding the graph by
    /// hand. Nothing in the application passes it.
    /// </param>
    public static ServiceProvider BuildServiceProvider(
        PrintFlowConfiguration configuration,
        string workspaceRootAbsolute,
        SqliteConnectionFactory connectionFactory,
        Action<IServiceCollection>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceRootAbsolute);
        ArgumentNullException.ThrowIfNull(connectionFactory);

        string presetManifestPath =
            System.IO.Path.Combine(workspaceRootAbsolute, configuration.Preset.Path);
        Sha256 expectedPresetHash = Sha256.Parse(configuration.Preset.ExpectedSha256);
        WorkstationPresetProvider presetProvider = new(
            presetManifestPath, configuration.Preset.Id, configuration.Preset.Version, expectedPresetHash);

        ServiceCollection services = new();

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<DesktopOperationProgress>();
        services.AddSingleton<IIdGenerator>(SystemIdGenerator.Instance);
        services.AddSingleton<IWorkflowEngine>(WorkflowEngine.Instance);
        services.AddSingleton<IWorkstationPresetProvider>(presetProvider);
        services.AddSingleton<IFileInspector, WicFileInspector>();
        services.AddSingleton<IWebpRasterPreparer, WebpRasterPreparer>();
        services.AddSingleton<IManualResultImporter, WicManualResultImporter>();
        services.AddSingleton<IPdfPreparationProcessor, PrintFlow.Infrastructure.Imaging.WindowsPdfPreparationProcessor>();
        services.AddSingleton<IWorkspace>(new FileWorkspace(workspaceRootAbsolute));

        // Registered unconditionally, outside RegisterAdapters: deterministic trimming drives
        // no external application, so it has no Fake/Production duality to choose between and
        // nothing about it is gated on the workstation environment (Epic 11200 Part B §17).
        services.AddSingleton<ITrimProcessor, DeterministicAlphaTrimProcessor>();
        services.AddSingleton<IImageProcessingBackend>(provider => new LocalEnhancementBackend(
            provider.GetRequiredService<IWorkspace>(),
            System.IO.Path.Combine(AppContext.BaseDirectory, "Models", LocalEnhancementBackend.ModelFileName)));
        services.AddSingleton<IImageProcessingBackend>(provider => new LocalBackgroundMatteBackend(
            provider.GetRequiredService<IWorkspace>(),
            System.IO.Path.Combine(AppContext.BaseDirectory, "Models", LocalBackgroundMatteBackend.ModelFileName)));

        services.AddSingleton<IOpenAiImageCredentials, WindowsOpenAiImageCredentials>();
        services.AddSingleton<IImageProcessingBackend>(provider => new OpenAiImageBackend(
            provider.GetRequiredService<IWorkspace>(),
            provider.GetRequiredService<IOpenAiImageCredentials>(),
            configuration.OpenAiImages?.Model ?? OpenAiImageBackend.DefaultModel));
        services.AddSingleton<IOpenAiUploadPrompt, SystemOpenAiUploadPrompt>();

        // The manual-crop counterpart, registered on exactly the same terms and for the same
        // reasons: in-process pixel work, no external application, no environment gate. It is
        // the fallback the operator reaches only after the automatic trim has refused
        // (Epic 11200 Part C2 §9).
        services.AddSingleton<IManualCropProcessor, WicManualCropProcessor>();

        services.AddSingleton<IRecycleBin, RecycleBin>();
        services.AddSingleton<IWorkstationAutomationLeaseManager>(
            _ => new SqliteWorkstationAutomationLeaseManager());
        RegisterEnvironmentGate(services, configuration, workspaceRootAbsolute, presetManifestPath,
            expectedPresetHash, connectionFactory);
        services.AddSingleton<ISessionRepository>(new SqliteSessionRepository(connectionFactory));
        services.AddSingleton<IDeliveryRepository>(new SqliteDeliveryRepository(connectionFactory));
        services.AddSingleton<IDeliveryFileSystem, PrintFlow.Infrastructure.Delivery.WindowsDeliveryFileSystem>();
        services.AddSingleton(new SqlitePrnJobRepository(connectionFactory));
        services.AddSingleton<IExternalTiffDraft>(new FileExternalTiffDraft(
            System.IO.Path.Combine(workspaceRootAbsolute, "ExternalTiffDraft")));
        services.AddSingleton<IPrnJobRepository>(p => p.GetRequiredService<SqlitePrnJobRepository>());
        services.AddSingleton<IExternalPrnJobs>(p => new ExternalPrnJobs(p.GetRequiredService<SqlitePrnJobRepository>(),
            p.GetRequiredService<IExternalTiffDraft>(), System.IO.Path.Combine(workspaceRootAbsolute, "PrnJobs"),
            [workspaceRootAbsolute, System.IO.Path.GetDirectoryName(connectionFactory.DatabasePath)!]));
        services.AddSingleton(PrnDeviceProfile.Workstation);
        services.AddSingleton<IPrnExportFolder>(new PrnExportFolder(workspaceRootAbsolute,
            [workspaceRootAbsolute, System.IO.Path.GetDirectoryName(connectionFactory.DatabasePath)!]));
        services.AddTransient<PrnExportOptionsViewModel>();
        services.AddTransient<ExternalTiffDraftViewModel>();
        services.AddSingleton<Func<ExternalTiffDraftViewModel>>(p => p.GetRequiredService<ExternalTiffDraftViewModel>);
        services.AddSingleton<IPrnJobInputFiles>(provider => new FilePrnJobInputs(
            provider.GetRequiredService<IWorkspace>(), provider.GetRequiredService<IDeliveryFileSystem>(),
            System.IO.Path.Combine(workspaceRootAbsolute, "PrnJobs")));
        services.AddSingleton<PrnInputResolver>();
        services.AddSingleton<PrnJobService>();
        services.AddSingleton<IAutomationEvidenceSink>(provider => new GdiWindowEvidenceSink(
            System.IO.Path.Combine(workspaceRootAbsolute, EvidenceFolderName), provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IMaintopPrnExporter>(p => new MaintopPrnExporter(
            p.GetRequiredService<PrnJobService>(), p.GetRequiredService<IPrnJobRepository>(),
            p.GetRequiredService<IWorkstationAutomationLeaseManager>(), System.IO.Path.Combine(workspaceRootAbsolute, "PrnJobs"),
            p.GetRequiredService<DesktopOperationProgress>(), p.GetRequiredService<IAutomationEvidenceSink>()));
        services.AddSingleton<IPrnPublicationService>(p => new PrnPublicationService(
            p.GetRequiredService<SqlitePrnJobRepository>(), p.GetRequiredService<PrnJobService>(),
            p.GetRequiredService<IMaintopPrnExporter>(), p.GetRequiredService<IWorkstationAutomationLeaseManager>(),
            System.IO.Path.Combine(workspaceRootAbsolute, "PrnJobs"),
            [workspaceRootAbsolute, System.IO.Path.GetDirectoryName(connectionFactory.DatabasePath)!]));
        services.AddSingleton(provider => new ManualHandoffCopyService(
            provider.GetRequiredService<ISessionRepository>(), provider.GetRequiredService<IWorkspace>(),
            provider.GetRequiredService<IDeliveryFileSystem>(),
            [workspaceRootAbsolute, System.IO.Path.GetDirectoryName(connectionFactory.DatabasePath)!]));
        services.AddSingleton<IApprovedArtifactDeliveryService>(provider =>
            new ApprovedArtifactDeliveryService(
                provider.GetRequiredService<ISessionRepository>(),
                provider.GetRequiredService<IDeliveryRepository>(),
                provider.GetRequiredService<IWorkspace>(),
                provider.GetRequiredService<IDeliveryFileSystem>(),
                [workspaceRootAbsolute,
                 System.IO.Path.GetDirectoryName(connectionFactory.DatabasePath)!,
                 System.IO.Path.Combine(workspaceRootAbsolute, EvidenceFolderName)],
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ITiffReviewDecoder>()));
        // SCRUM-11145: the final-save coordinator consumes the lawful approval entries and the
        // delivery authority above; the shell port selects only a live verified delivered file.
        services.AddSingleton<IDeliveredFileShell, PrintFlow.Infrastructure.Delivery.WindowsDeliveredFileShell>();

        // SCRUM-11148: colleague-correction packages live in the managed session workspace, and the
        // folder port is separate from delivered-file selection (no lease, no delivery wording).
        services.AddSingleton<ICorrectionPackageStore>(provider =>
            new PrintFlow.Infrastructure.Workspace.FileCorrectionPackageStore(provider.GetRequiredService<IWorkspace>()));
        services.AddSingleton<ICorrectionFolderShell, PrintFlow.Infrastructure.Workspace.WindowsCorrectionFolderShell>();
        services.AddSingleton(provider => new FinalSaveCoordinator(
            provider.GetRequiredService<ISessionService>(),
            provider.GetRequiredService<IApprovedArtifactDeliveryService>(),
            settings: provider.GetRequiredService<ISettingsRepository>()));

        // The settings store the same migrated database already carries (Jira 11108; MVP design
        // §17.6). Registered beside the session repository and against the same connection
        // factory, so a persisted setting and a persisted session are the same database's facts.
        //
        // SCRUM-11118 made the precedence decision this registration deferred: a persisted row
        // is authoritative for the three operator preferences (UI language, default trim safety
        // margin, log retention), falling back to appsettings.json and then to the Product
        // constant. The four production facts on the Settings list — production DPI, the
        // workstation preset, the accepted output root and the Photoshop colour settings — are
        // owned by the verified preset, are displayed read-only, and no row is ever written for
        // them.
        services.AddSingleton<ISettingsRepository>(new SqliteSettingsRepository(connectionFactory));

        string evidenceRoot = System.IO.Path.Combine(workspaceRootAbsolute, EvidenceFolderName);
        LocalDiagnosticLocations diagnosticLocations = new(connectionFactory.DatabasePath, evidenceRoot);
        services.AddSingleton(diagnosticLocations);
        services.AddSingleton<IDiagnosticRetentionRepository>(
            new SqliteDiagnosticRetentionRepository(connectionFactory, workspaceRootAbsolute));
        services.AddSingleton<IDiagnosticFileStore>(new LocalDiagnosticFileStore(evidenceRoot));
        services.AddSingleton(new DiagnosticRetentionOptions(
            evidenceRoot,
            configuration.Logging?.RetentionDays ?? SettingsDefaults.FallbackLogRetentionDays,
            SettingsDefaults.FallbackLogRetentionDays,
            SettingsDefaults.MaximumLogRetentionDays));
        services.AddSingleton<IDiagnosticRetentionService, DiagnosticRetentionService>();
        services.AddSingleton(new DiagnosticPackageStorageLocations(
            diagnosticLocations.LocalLogLocation,
            diagnosticLocations.ScreenshotLocation));
        services.AddSingleton(new DiagnosticPackageApplicationInfo(
            "PrintFlow Studio",
            typeof(ServiceRegistration).Assembly.GetName().Version?.ToString() ?? "Unavailable"));
        services.AddSingleton(new LocalDiagnosticPackageEvidence(evidenceRoot));
        services.AddSingleton<IDiagnosticPackageEvidenceInspector>(provider =>
            provider.GetRequiredService<LocalDiagnosticPackageEvidence>());
        services.AddSingleton<IDiagnosticPackageWriter>(provider => new DiagnosticPackageArchiveWriter(
            provider.GetRequiredService<LocalDiagnosticPackageEvidence>(),
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PrintFlowStudio", "DiagnosticPackages")));

        // The configured rung of that precedence, taken once from the configuration this method
        // was handed rather than re-read anywhere later.
        services.AddSingleton(new SettingsDefaults(configuration.Logging is { } logging
            ? logging.RetentionDays
            : SettingsDefaults.FallbackLogRetentionDays));

        // The one runtime culture authority (SCRUM-11119). A singleton, because the UI culture
        // it owns is process-wide; ApplicationStartup restores the persisted choice from it
        // before the shell is shown, and Settings is the only thing that changes it.
        services.AddSingleton<ILocalisationService, LocalisationService>();

        RegisterAdapters(
            services,
            configuration.Adapters is { } adapters ? adapters.Mode : null,
            workspaceRootAbsolute,
            presetManifestPath,
            expectedPresetHash);

        // The read-only image seam (Epic 11200 Part C1 §3). Registered beside the session
        // service rather than inside it: previews change nothing, and a screen that could only
        // reach them through the command service would blur that.
        services.AddSingleton<WicImagePreviewDecoder>();
        services.AddSingleton<IImagePreviewDecoder>(provider =>
            provider.GetRequiredService<WicImagePreviewDecoder>());
        services.AddSingleton<IDiagnosticImagePreviewDecoder>(provider =>
            provider.GetRequiredService<WicImagePreviewDecoder>());
        services.AddSingleton<IArtefactPreviewService, ArtefactPreviewService>();

        services.AddSingleton<ISessionService, SessionService>();
        services.AddSingleton<IDiagnosticPackageService, DiagnosticPackageService>();

        // The specialist production-TIFF review seam (SCRUM-11104 §14, §43). A second read-only
        // seam rather than a wider first one: the general review surface compares artefacts, and
        // teaching it to read separated CMYK and a Photoshop spot channel would make every
        // ordinary preview carry a TIFF parser it never uses.
        services.AddSingleton<ITiffReviewDecoder, ProductionTiffReviewDecoder>();
        services.AddSingleton<IProductionTiffReviewService, ProductionTiffReviewService>();

        // Composed here, invoked only by ApplicationStartup — once, behind the single-instance
        // guard and after migrations. Nothing else in the graph may call RecoverAsync.
        services.AddSingleton<IProcessLiveness, SystemProcessLiveness>();
        services.AddSingleton<IStartupRecoveryService, StartupRecoveryService>();

        services.AddSingleton<StartupStatusAccessor>();

        // The latest readiness observation of this run, recorded by the screens that already
        // read the diagnostics seam and shown on Home (SCRUM-11152). In memory for one process
        // only: a restart starts it empty, and no gate or workflow reads it.
        services.AddSingleton<ReadinessObservationAccessor>();
        services.AddSingleton<IEnvironmentReadinessObservations>(p => p.GetRequiredService<ReadinessObservationAccessor>());

        // Navigation is a singleton because "which screen is current" is one fact per window;
        // the screens themselves are transient so each visit starts from a clean view model
        // and cannot carry the previous session's state forward.
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<IAiDesignNavigation>(p => (NavigationService)p.GetRequiredService<INavigationService>());
        services.AddSingleton<IAiAuthoringDraftStore>(_ => new FileAiAuthoringDraftStore(workspaceRootAbsolute));
        services.AddSingleton<IAiTemplateLibraryStore>(_ => new FileAiTemplateLibraryStore(workspaceRootAbsolute, System.Globalization.CultureInfo.CurrentUICulture.Name));
        services.AddSingleton<AiTemplateCatalog>();
        services.AddSingleton<IAiDesignAttachments>(_ => new FileAiDesignAttachments(workspaceRootAbsolute));
        services.AddSingleton<AiAuthoringModule>();
        services.AddSingleton<IAiAuthoringAssetPreview>(_ => new FileAiAuthoringAssetPreview(workspaceRootAbsolute));
        services.AddSingleton(_ => new VerifiedAiAttachmentReader(workspaceRootAbsolute));
        services.AddSingleton(_ => new WpfMemorialTextLayout());
        services.AddSingleton<IMemorialTextLayout>(p => p.GetRequiredService<WpfMemorialTextLayout>());
        services.AddSingleton(_ => new FileMemorialRenderStore(workspaceRootAbsolute));
        services.AddSingleton<IMemorialRenderStore>(p => p.GetRequiredService<FileMemorialRenderStore>());
        services.AddSingleton<IMemorialRenderer, WpfMemorialRenderer>();
        services.AddSingleton<IMemorialRenderPreview, FileMemorialRenderPreview>();
        services.AddSingleton<MemorialCompositionModule>();
        services.AddSingleton<IAiAuthoringAssetFork>(_ => new FileAiAuthoringAssetFork(workspaceRootAbsolute));
        services.AddSingleton(p => new MemorialVersionModule(p.GetRequiredService<IAiAuthoringDraftStore>(),
            p.GetRequiredService<IAiAuthoringAssetFork>(), System.Globalization.CultureInfo.CurrentUICulture.Name));
        services.AddSingleton<IMemorialReviewStore>(_ => new FileMemorialReviewStore(workspaceRootAbsolute));
        services.AddSingleton<MemorialReviewChecklist>();
        services.AddSingleton<IMemorialMaterialExporter>(p => new FileMemorialMaterialExporter(
            p.GetRequiredService<IMemorialRenderStore>(), p.GetRequiredService<IMemorialReviewStore>(),
            p.GetRequiredService<IAiAuthoringDraftStore>(), [workspaceRootAbsolute, System.IO.Path.GetDirectoryName(presetManifestPath)!]));
        services.AddSingleton<IAiDesignPngSavePicker, SaveAiDesignPngDialog>();
        services.AddSingleton<AiMemorialServices>();
        services.AddSingleton<IAiPromptClipboard, SystemAiPromptClipboard>();
        services.AddSingleton<IAiDraftLeavePrompt, SystemAiDraftLeavePrompt>();
        services.AddSingleton<IWorkConversationLauncher, WorkConversationLauncher>();
        services.AddSingleton<WorkTaskTracker>();
        services.AddSingleton<IWorkResultProgressReader>(p => p.GetRequiredService<WorkTaskTracker>());
        services.AddSingleton(new FileAiDesignRequestStore(workspaceRootAbsolute));
        services.AddSingleton<IWorkTaskQuery>(p => new FileWorkTaskQuery(p.GetRequiredService<FileAiDesignRequestStore>(),
            p.GetRequiredService<ISessionService>(), p.GetRequiredService<IWorkResultProgressReader>()));
        services.AddSingleton(p => new LoopbackWorkResultImport(workspaceRootAbsolute,
            p.GetRequiredService<IFileInspector>(), p.GetRequiredService<ISessionService>(), p.GetRequiredService<WorkTaskTracker>()));
        services.AddSingleton<IAiDesignWorkResultImport>(p => p.GetRequiredService<LoopbackWorkResultImport>());
        services.AddSingleton<IAiDesignTextSubmission>(p => new ChromeWorkTextSubmission(workspaceRootAbsolute,
            p.GetRequiredService<LoopbackWorkResultImport>(), p.GetRequiredService<WorkTaskTracker>()));
        services.AddSingleton<IAiDesignApiConsent, SystemOpenAiUploadPrompt>();
        services.AddSingleton<IAiDesignApiGeneration>(p => new OpenAiDesignGeneration(workspaceRootAbsolute,
            p.GetRequiredService<IOpenAiImageCredentials>(), configuration.OpenAiImages?.Model ?? OpenAiImageBackend.DefaultModel,
            p.GetRequiredService<IFileInspector>(), p.GetRequiredService<ISessionService>(),
            configuration.OpenAiDesignCloud is { } cloud ? cloud.Endpoint ?? "" : null));
        services.AddSingleton<ICloudDesignPdfExport, CloudDesignPdfExport>();
        services.AddSingleton<ICloudDesignPdfSavePicker, SaveCloudDesignPdfDialog>();
        services.AddTransient<AiPromptWorkbenchViewModel>();
        services.AddTransient<AiWorkTasksViewModel>();
        services.AddSingleton<IFilePicker, OpenFileDialogPicker>();
        services.AddSingleton<IManualHandoffCopyPicker, SaveManualHandoffCopyDialog>();
        services.AddSingleton<IDiagnosticPackageDestinationPicker, SaveDiagnosticPackageDialog>();
        services.AddSingleton<IDeliveryFolderPicker, OpenFolderDialogPicker>();
        services.AddSingleton<ShellViewModel>();
        services.AddTransient<HomeViewModel>();
        services.AddTransient<WorkflowSelectionViewModel>();
        services.AddTransient<PrnLayoutViewModel>();
        services.AddTransient<SessionViewModel>();
        services.AddTransient<ErrorDetailsViewModel>();

        // The operator surface onto workstation readiness (Epic 11500 Part C §3). It resolves
        // IEnvironmentDiagnostics — the same object the gate is — and nothing else that could
        // reach the workstation. Passive refresh and the explicitly labelled bounded live check
        // share that authority; the shell still has no route to authorisation.
        services.AddTransient<EnvironmentReadinessViewModel>();

        // Settings (SCRUM-11118). Transient like every other screen, so each visit reads the
        // persisted preferences and takes its own passive workstation reading rather than
        // showing what was true when it was last opened. It resolves the settings repository,
        // the culture authority and the same IEnvironmentDiagnostics the readiness screen reads
        // — and nothing that could change a workstation, a preset or a colour space.
        services.AddTransient<SettingsViewModel>();

        overrides?.Invoke(services);

        return services.BuildServiceProvider();
    }

    /// <summary>
    /// Wires optional workstation diagnostics without making them a processing prerequisite.
    /// </summary>
    /// <remarks>
    /// Every accepted value comes from the configuration this method was handed — the already
    /// resolved workspace root, and the preset id, version, path and expected digest that
    /// <see cref="BuildServiceProvider"/> parsed once for
    /// <see cref="IWorkstationPresetProvider"/>. Nothing here re-reads <c>appsettings.json</c> or
    /// re-parses a hash, so a configured installation cannot end up with a preset provider and a
    /// verifier that disagree about which preset it is running.
    /// <para>
    /// <b>Registration only, and nothing is verified here.</b> Constructing the verifier reads no
    /// file; the manifest, the evidence chain, the binaries and the session are read on the first
    /// diagnostic request. Processing does not require a matching historical workstation report.
    /// </para>
    /// <para>
    /// Both interfaces share one instance. Its reports remain factual, while its processing
    /// methods skip workstation verification and leave runtime checks to the selected adapter.
    /// </para>
    /// </remarks>
    private static void RegisterEnvironmentGate(
        ServiceCollection services,
        PrintFlowConfiguration configuration,
        string workspaceRootAbsolute,
        string presetManifestPath,
        Sha256 expectedPresetHash,
        SqliteConnectionFactory connectionFactory)
    {
        // The narrow fact readers are composed by ProductionWorkstationVerifier.ForWorkstation
        // rather than registered here, because Part A §18 keeps them internal to Infrastructure
        // on purpose: between them they expose exactly the machine facts the preset names, and
        // publishing them so the composition root could name them would widen that surface for
        // no gain the graph does not already have. What matters — that the verifier reads the
        // machine through those two readers and through no shell, script or caller-chosen
        // registry path — is asserted by the verification boundary tests.
        services.AddSingleton<IProductionWorkstationVerifier>(provider =>
            ProductionWorkstationVerifier.ForWorkstation(
                presetManifestPath,
                configuration.Preset.Id,
                configuration.Preset.Version,
                expectedPresetHash,
                workspaceRootAbsolute,
                provider.GetRequiredService<IWorkspace>(),
                provider.GetRequiredService<IWorkstationAutomationLeaseManager>(),
                System.IO.Path.Combine(workspaceRootAbsolute, EvidenceFolderName),
                provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<DesktopOperationProgress>()));

        services.AddSingleton(provider => new VerifiedEnvironmentGate(
            provider.GetRequiredService<IProductionWorkstationVerifier>(),
            provider.GetRequiredService<IEnvironmentReadinessObservations>(),
            requireEnvironmentVerification: false));
        services.AddSingleton<IEnvironmentGate>(p => p.GetRequiredService<VerifiedEnvironmentGate>());
        services.AddSingleton<IEnvironmentDiagnostics>(p => p.GetRequiredService<VerifiedEnvironmentGate>());
    }

    /// <summary>
    /// Chooses, from the one configured mode, which pair of adapters the workflow will drive
    /// (Epic 11500 Part D §2).
    /// </summary>
    /// <remarks>
    /// <b>One mode decides both processors.</b> There is no per-adapter selection and no hybrid:
    /// the accepted preset describes one production workstation, the gate asks one question about
    /// it (Part B §13), and a composition that could run a real Photoshop against a fake Meitu
    /// would make that single answer a lie. Both branches therefore register both ports, and
    /// there is no arrangement of configuration that registers one of each.
    /// <para>
    /// Production adapters validate their executable, current interface and document when the
    /// corresponding step runs. Optional environment diagnostics do not grant or withhold entry.
    /// </para>
    /// <para>
    /// <b>Nothing is launched, read or hashed here.</b> Both compositions assemble Win32 locators,
    /// input sinks and preset-backed baseline providers, and every one of them is inert until an
    /// operation runs: the baseline providers read the signed manifest lazily, the evidence sink
    /// creates its directory only when it captures, and no constructor starts a process or sends
    /// an input. The accepted executables and the canonical Action are re-verified by the adapters
    /// at operation time, immediately before they are used, and not by this method (§8).
    /// </para>
    /// <para>
    /// <b>No fallback, in either direction.</b> An unknown, absent or empty mode throws rather
    /// than defaulting, and the Production branch has no path that substitutes a fake — including
    /// when Production initialisation fails. A workstation configured for Production must never
    /// quietly run against doubles, and one configured for Fake must never reach a real
    /// application.
    /// </para>
    /// </remarks>
    private static void RegisterAdapters(
        ServiceCollection services,
        string? adapterMode,
        string workspaceRootAbsolute,
        string presetManifestPath,
        Sha256 expectedPresetHash)
    {
        switch (adapterMode)
        {
            case "Fake":
                services.AddSingleton<IMeituProcessor, FakeMeituProcessor>();
                services.AddSingleton<IPhotoshopOutputProcessor, FakePhotoshopOutputProcessor>();
                break;

            case "Production":
                // Failure captures live beside the workspace rather than inside a session: they
                // are diagnostic material about this workstation, and keeping them out of
                // Sessions\ is what stops one being promoted, hashed into a Revision, or deleted
                // with the session that happened to be running. The directory is created on first
                // capture, so a Production installation that never fails never grows one.
                string evidenceDirectory =
                    System.IO.Path.Combine(workspaceRootAbsolute, EvidenceFolderName);

                // The accepted adapters from Epics 11300 and 11400, composed through the same
                // factories the controlled workstation smokes have used since those epics — so
                // what the application now registers is the object graph that was accepted there,
                // not a second implementation assembled here to look like it.
                services.AddSingleton<IMeituProcessor>(provider =>
                    MeituAutomationComposition.CreateProductionProcessor(
                        presetManifestPath,
                        expectedPresetHash,
                        provider.GetRequiredService<IWorkspace>(),
                        evidenceDirectory,
                        provider.GetRequiredService<TimeProvider>(), progress: provider.GetRequiredService<DesktopOperationProgress>()));

                services.AddSingleton<IPhotoshopOutputProcessor>(provider =>
                    PhotoshopAutomationComposition.CreateProductionProcessor(
                        presetManifestPath,
                        expectedPresetHash,
                        provider.GetRequiredService<IWorkspace>(),
                        evidenceDirectory,
                        provider.GetRequiredService<TimeProvider>(), progress: provider.GetRequiredService<DesktopOperationProgress>()));
                services.AddSingleton<ILocalProductionTiffProcessor>(provider => new MagickProductionTiffProcessor(
                    provider.GetRequiredService<IWorkspace>(),
                    presetManifestPath, expectedPresetHash));
                services.AddSingleton<IPhotoshopBackgroundEditor>(provider => new PhotoshopBackgroundEditor(
                    provider.GetRequiredService<IWorkspace>(),
                    provider.GetRequiredService<IWorkstationAutomationLeaseManager>(),
                    presetManifestPath, expectedPresetHash, provider.GetRequiredService<DesktopOperationProgress>()));
                break;

            default:
                throw new NotSupportedException(
                    $"Unknown Adapters:Mode '{adapterMode ?? "(absent)"}'. Expected 'Fake' or 'Production'.");
        }
    }

    /// <summary>Where a Production adapter writes a failure capture, beside the workspace areas.</summary>
    private const string EvidenceFolderName = "Evidence";
}
