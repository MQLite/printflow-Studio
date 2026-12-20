using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using PrintFlow.App.Controls;
using PrintFlow.App.ViewModels;
using PrintFlow.App.Views;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Sessions;
using PrintFlow.Tests.Fixtures;

namespace PrintFlow.Tests.Integration.Ui;

[Collection(SqliteCollection.Name)]
public sealed class GuidedProcessingPrintTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Corner_flow_keeps_a_visible_next_action(bool round)
    {
        using OperatorCultureScope culture = new("zh-CN");
        using SessionServiceHarness h = new();
        string destination = FinalSaveFixtures.NewFolder("corners");
        try
        {
            var (preset, processor) = h.CreateLocalTiffBackend();
            var workflow = h.CreateService(preset: preset, localProductionTiff: processor);
            var source = h.Workspace.CreateSourceFile("portrait.png", SyntheticImages.Png(480, 660));
            var imported = (await workflow.ImportAsync(WorkflowType.GeneratePrintTiff, source,
                "design", "tester", default)).Value;
            var model = await GuidedCompletionSaveTests.Open(h, workflow, FinalSaveFixtures.Delivery(h),
                new GuidedCompletionSaveTests.Picker(destination), imported);
            await model.ConfirmOriginalCommand.ExecuteAsync(null);
            await model.UsePresetCommand.ExecuteAsync(model.SizePresets.Single(p => p.Preset == SizePreset.A5));
            model.SelectedWhiteUnderbaseChoice = model.WhiteUnderbaseChoices[1];
            await model.SelectWhiteUnderbaseCommand.ExecuteAsync(null);
            await model.ContinueWithSizeCommand.ExecuteAsync(null);
            await model.SelectProductionTiffBackendCommand.ExecuteAsync(ProductionTiffBackend.MagickNet);
            model.IsMagickNetTiffSelected.ShouldBeTrue();
            await model.PreviewsLoaded;
            await model.FinalSaveFactsLoaded;
            model.ShowsArtworkCorners.ShouldBeTrue();
            WpfRendering.RenderExpectingNoBindingErrors(() => new SessionScreenView { DataContext = model },
                new Size(984, 661), tree =>
                {
                    var bar = GuidedSessionShellTests.Find<GuidedActionPanel>(tree, "Session.ActionBar");
                    var previous = SynchronizationContext.Current;
                    try
                    {
                        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                        if (round)
                        {
                            model.CornerRoundingEnabled = true;
                            Wait(model.CornerPreviewLoaded);
                            model.CanConfirmArtworkCorners.ShouldBeTrue(model.CornerRadiusHint);
                            model.NextStepText.ShouldContain(model.CornerConfirmLabel);
                            Right("Session.RunStep", enabled: false);
                            Wait(model.ConfirmArtworkCornersCommand.ExecuteAsync(null));
                            Wait(model.CornerPreviewLoaded);
                            Wait(model.PreviewsLoaded);
                            Wait(model.FinalSaveFactsLoaded);
                            model.CornerRoundingEnabled.ShouldBeTrue();
                        }
                        Right("Session.RunStep");
                        Wait(model.RunStepCommand.ExecuteAsync(null));
                        Wait(model.PreviewsLoaded);
                        Wait(model.FinalSaveFactsLoaded);
                        model.GuidedPage.ShouldBe(GuidedSessionPage.Review, model.Notice);
                        model.SaveFileNameText.ShouldBe("design_A5_135mm_CMYK_W.tif");
                        GuidedSessionProjectionTests.Shown(GuidedSessionShellTests.Find<Button>(tree, "Session.Approve"))
                            .ShouldBeTrue();
                        Right("Session.FinalSave.ConfirmAndSave", enabled: false);
                        model.ChangeLocationCommand.Execute(null);
                        Right("Session.FinalSave.ConfirmAndSave");
                        var suggested = model.SaveFileNameText;
                        model.SaveFileNameText = "";
                        Right("Session.FinalSave.ConfirmAndSave", enabled: false);
                        model.SaveFileNameText = suggested;
                        Right("Session.FinalSave.ConfirmAndSave");
                        Wait(model.ConfirmAndSaveCommand.ExecuteAsync(null));
                        Wait(model.FinalSaveFactsLoaded);
                        model.CanComplete.ShouldBeTrue(model.FinalSaveAlert);
                        System.IO.File.Exists(System.IO.Path.Combine(destination, model.SaveFileNameText)).ShouldBeTrue();
                        Right("Session.Complete");
                        Wait(model.CompleteCommand.ExecuteAsync(null));
                        Wait(model.FinalSaveFactsLoaded);
                        Right("Session.AddAnotherSize");
                        return true;
                    }
                    finally { SynchronizationContext.SetSynchronizationContext(previous); }

                    void Right(string id, bool enabled = true)
                    {
                        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
                        tree.Root.UpdateLayout();
                        var button = GuidedSessionShellTests.Find<Button>(tree, id);
                        GuidedSessionProjectionTests.Shown(button).ShouldBeTrue(id);
                        button.IsEnabled.ShouldBe(enabled, id);
                        GuidedSessionShellTests.Bounds(button, bar).Right.ShouldBeGreaterThan(bar.ActualWidth - 30, id);
                        bar.PrimaryCommand.ShouldBeSameAs(button.Command, id);
                    }
                });
        }
        finally { FinalSaveFixtures.Remove(destination); }

        static void Wait(Task task)
        {
            var bounded = task.WaitAsync(TimeSpan.FromSeconds(15));
            DispatcherFrame frame = new();
            _ = bounded.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            bounded.GetAwaiter().GetResult();
        }
    }

    [Fact]
    public async Task Rounded_artwork_preview_tracks_the_latest_edit_without_selecting_white_ink()
    {
        using OperatorCultureScope culture = new("zh-CN");
        using HomeScreenHarness harness = new();
        var model = await PrintSizeGuidanceSetup.AtDimensionsAsync(harness, 660, 480);
        model.WidthMmText = "280";
        model.HeightMmText = "200";
        await model.SetMaximumBoundsCommand.ExecuteAsync(null);
        model.ShowsArtworkCorners.ShouldBeTrue();
        model.KeepOriginalCorners.ShouldBeTrue();
        model.CornerRoundingEnabled = true;
        model.CornerRadiusText.ShouldBe("10");
        model.CornerRadiusText = "NaN";
        await model.CornerPreviewLoaded;
        model.CanConfirmArtworkCorners.ShouldBeFalse();
        model.CornerRadiusText = "200";
        await model.CornerPreviewLoaded;
        model.CanConfirmArtworkCorners.ShouldBeFalse();
        model.SetCornerPresetCommand.Execute("3");
        model.CornerRadiusText = "5.75";
        model.CornerBottomRight = false;
        model.CornerPreviewRegion = 1;
        model.CornerPreviewMode = 2;
        await model.CornerPreviewLoaded;
        model.CornerPreviewPng.IsEmpty.ShouldBeFalse(model.CornerRadiusHint);
        model.CornerSliderRadius.ShouldBe(5.75);
        model.CanConfirmArtworkCorners.ShouldBeTrue();
        await model.ConfirmArtworkCornersCommand.ExecuteAsync(null);
        await model.CornerPreviewLoaded;
        model.SelectedWhiteUnderbaseChoice.ShouldBeNull();
        var persisted = (await harness.Sessions.LoadAsync(model.Id, default)).Value;
        persisted.ArtworkCorners!.Settings.ShouldBe(new ArtworkCornerSettings(true, 5.75,
            ArtworkCorners.All & ~ArtworkCorners.BottomRight));
        model.SelectedWhiteUnderbaseChoice = model.WhiteUnderbaseChoices[1];
        await model.SelectWhiteUnderbaseCommand.ExecuteAsync(null);
        await model.CornerPreviewLoaded;
        model.CanRunStep.ShouldBeTrue();
        model.ResetArtworkCornersCommand.Execute(null);
        model.KeepOriginalCorners.ShouldBeTrue();
        model.CanRunStep.ShouldBeFalse();
        await model.ConfirmArtworkCornersCommand.ExecuteAsync(null);
        model.CanRunStep.ShouldBeTrue();

        // Bind only after the asynchronous edits. The rendering helper owns a separate STA.
        model.CornerRoundingEnabled = true;
        await model.CornerPreviewLoaded;
        WpfRendering.RenderExpectingNoBindingErrors(() => new SessionScreenView { DataContext = model },
            new Size(984, 661), tree =>
            {
                var panel = GuidedSessionShellTests.Find<Border>(tree, "Session.ArtworkCorners");
                GuidedSessionProjectionTests.Shown(panel).ShouldBeTrue();
                return true;
            });
    }

    [Theory]
    [InlineData(WorkflowType.GeneratePrintTiff, 0)]
    [InlineData(WorkflowType.GeneratePrintTiff, 1)]
    [InlineData(WorkflowType.GeneratePrintTiff, 2)]
    [InlineData(WorkflowType.PrepareCustomerDesign, 0)]
    [InlineData(WorkflowType.PrepareCustomerDesign, 1)]
    [InlineData(WorkflowType.PrepareCustomerDesign, 2)]
    public async Task Both_Tiff_routes_require_explicit_white_ink_and_show_current_preflight_summary(WorkflowType route, int branch)
    {
        using OperatorCultureScope culture = new("zh-CN");
        using HomeScreenHarness h = new();
        var model = await GuidedSessionProjectionTests.Open(h, route);
        await model.ConfirmOriginalCommand.ExecuteAsync(null);
        if (route == WorkflowType.PrepareCustomerDesign)
        {
            await model.SkipCommand.ExecuteAsync(null);
            await model.SkipCommand.ExecuteAsync(null);
            await model.RunStepCommand.ExecuteAsync(null);
            await model.ApproveCommand.ExecuteAsync(null);
        }
        model.WidthMmText = "200"; model.HeightMmText = "150";
        await model.SetMaximumBoundsCommand.ExecuteAsync(null);
        model.GuidedPage.ShouldBe(GuidedSessionPage.WhiteInk);
        model.SelectedWhiteUnderbaseChoice.ShouldBeNull();
        model.CanRunStep.ShouldBeFalse();
        model.WhiteUnderbaseChoices.Count.ShouldBe(3);
        model.SelectedWhiteUnderbaseChoice = model.WhiteUnderbaseChoices[branch];
        await model.SelectWhiteUnderbaseCommand.ExecuteAsync(null);
        model.GuidedPage.ShouldBe(GuidedSessionPage.Preflight);
        WpfRendering.RenderExpectingNoBindingErrors(() => new SessionScreenView { DataContext = model }, new Size(984, 661), tree =>
        {
            var options = GuidedSessionShellTests.Find<ListBox>(tree, "Session.WhiteUnderbaseChoices");
            GuidedSessionProjectionTests.Shown(options).ShouldBeTrue();
            options.Items.Count.ShouldBe(3);
            options.SelectedItem.ShouldBeSameAs(model.WhiteUnderbaseChoices[branch]);
            return true;
        });
        var result = Summary(model);
        result.GetValueOrDefault("Session.PrintSummary.Requested").ShouldNotBeNullOrWhiteSpace();
        result.GetValueOrDefault("Session.PrintSummary.Actual")!.ShouldContain("毫米");
        result.GetValueOrDefault("Session.PrintSummary.Pixels")!.ShouldContain("像素");
        result.GetValueOrDefault("Session.PrintSummary.WhiteInk")!.ShouldContain(branch + " 像素");
        result.GetValueOrDefault("Session.PrintSummary.Contract")!.ShouldContain("300 PPI");
        (await h.Sessions.LoadAsync(model.Id, default)).Value.WhiteUnderbaseBranch.ShouldBe(model.WhiteUnderbaseChoices[branch].Branch);
    }

    [Fact]
    public async Task Readable_size_summary_preserves_raw_custom_input_and_does_not_authorise_enlargement()
    {
        using OperatorCultureScope culture = new("zh-CN");
        using HomeScreenHarness h = new();
        var model = await PrintSizeGuidanceSetup.AtDimensionsAsync(h, 40, 20);
        model.ChooseCustomSizeCommand.Execute(null);
        model.SelectedTargetEdgeChoice = model.TargetEdgeChoices.Single(c => c.Edge == TargetEdge.Width);
        model.CustomMillimetresText = "123.456789";
        await model.PreflightLoaded;
        model.Preflight!.RequiresEnlargement.ShouldBeTrue();
        model.Preflight.EnlargementAuthorised.ShouldBeFalse();
        var before = model.Preflight;
        var result = Summary(model);
        result.GetValueOrDefault("Session.PrintSummary.Requested")!.ShouldContain("123.46");
        result.GetValueOrDefault("Session.PrintSummary.Actual")!.ShouldNotMatch(@"\d+\.\d{3}");
        result.GetValueOrDefault("Session.PrintSummary.Risk").ShouldNotBeNullOrWhiteSpace();
        model.CustomMillimetresText.ShouldBe("123.456789");
        model.Preflight.ShouldBe(before);
        model.HasUsableEnlargementAuthority.ShouldBeFalse();
    }

    [Fact]
    public async Task Invalid_input_has_no_stale_print_summary_and_cannot_continue()
    {
        using HomeScreenHarness h = new();
        var model = await PrintSizeGuidanceSetup.AtDimensionsAsync(h);
        model.ChooseCustomSizeCommand.Execute(null);
        model.CustomMillimetresText = "invalid";
        await model.PreflightLoaded;
        model.HasCustomSizeInputHint.ShouldBeTrue();
        model.Preflight.ShouldBeNull();
        var enabled = WpfRendering.RenderExpectingNoBindingErrors(() => new SessionScreenView { DataContext = model }, new Size(1280, 720),
            tree => GuidedSessionShellTests.Find<Button>(tree, "Session.PrintDimensions.ConfirmSize").IsEnabled);
        enabled.Facts.ShouldBeFalse("an invalid size must not offer a continue action");
        Summary(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task Asset_route_never_exposes_print_or_white_ink_summary()
    {
        using HomeScreenHarness h = new();
        var model = await GuidedSessionProjectionTests.Open(h, WorkflowType.PrepareAsset);
        Summary(model).ShouldBeEmpty();
    }

    internal static Dictionary<string, string> Summary(SessionViewModel model) =>
        WpfRendering.RenderExpectingNoBindingErrors(() => new SessionScreenView { DataContext = model }, new Size(1280, 720), tree =>
            tree.OfType<TextBlock>().Where(t => AutomationProperties.GetAutomationId(t).StartsWith("Session.PrintSummary.") && GuidedSessionProjectionTests.Shown(t))
                .ToDictionary(AutomationProperties.GetAutomationId, t => t.Text)).Facts;
}
