using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PrintFlow.App.ViewModels.AiDesign;
using PrintFlow.App.Views.AiDesign;
using PrintFlow.Domain.AiDesign;
using PrintFlow.Domain.AiDesign.Authoring;
using PrintFlow.Domain.Results;
using PrintFlow.Domain.Settings;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Workflow.AiDesign;
using PrintFlow.Workflow.Ports;
using AiUnit = PrintFlow.Domain.Results.Unit;

namespace PrintFlow.Tests.Integration.Ui;

[Collection(SqliteCollection.Name)]
public sealed class ChatGptWorkbenchTests
{
    private static readonly ChatGptSelection Sol = new("GPT-6.2 Sol", "Medium");
    private static readonly ChatGptSelection Astra = new("GPT-6.3 Astra", "Pro");
    private static readonly ChatGptSelection Additional = new("GPT-Next", "Deep");

    [Fact]
    public async Task A_checked_selection_can_be_saved_and_overridden_for_one_generation()
    {
        using var culture = new OperatorCultureScope("en-US");
        var settings = new PickerSettings();
        var submission = new GenerationSubmission();
        using var fixture = new PromptWorkbenchFixture(submission: submission, chatGptSettings: settings);
        var vm = fixture.Vm;
        await vm.OpenAsync(null, default);
        vm.GenerationOptions[0].Label.ShouldBe("ChatGPT");
        vm.GenerationChatGpt.Selection.ShouldBeNull();

        await vm.GenerationChatGpt.CheckCommand.ExecuteAsync(null);
        submission.Submissions.ShouldBeEmpty();
        submission.CheckedConversationIds.ShouldBe([null]);
        vm.GenerationChatGpt.Presets.ShouldBe([Sol, Astra]);
        vm.GenerationChatGpt.PresetCommand.Execute(Sol);
        await vm.GenerationChatGpt.SaveDefaultCommand!.ExecuteAsync(null);
        settings.Stored!.Key.ShouldBe(SettingKey.ChatGptDefaultSelection);
        vm.GenerationChatGpt.SavedDefaultLabel.ShouldBe("Default · GPT-6.2 Sol · Medium");

        using var reopened = new PromptWorkbenchFixture(submission: submission, chatGptSettings: settings);
        var next = reopened.Vm;
        await next.OpenAsync(null, default);
        next.GenerationChatGpt.Selection.ShouldBe(Sol);
        await next.GenerationChatGpt.CheckCommand.ExecuteAsync(null);
        next.GenerationChatGpt.Model = next.GenerationChatGpt.Models.Single(x => x.Value == Additional.Model);
        next.GenerationChatGpt.Selection.ShouldBe(Additional);
        next.Document = new([new AiTextPart(Guid.NewGuid(), "Draw a floral frame.")]);
        await next.AutoGenerateCommand.ExecuteAsync(null);
        submission.Submissions.ShouldBe([Additional]);
        next.GenerationChatGpt.Selection.ShouldBe(Sol);

        next.GenerationChatGpt.Model = next.GenerationChatGpt.Models.Single(x => x.Value is null);
        await next.AutoGenerateCommand.ExecuteAsync(null);
        submission.Submissions.ShouldBe([Additional, null]);
        next.GenerationChatGpt.Selection.ShouldBe(Sol);
    }

    [Fact]
    public async Task Picker_renders_dynamic_choices_and_connection_evidence_without_assuming_plugin_is_available()
    {
        using var culture = new OperatorCultureScope("zh-CN");
        var submission = new GenerationSubmission();
        using var fixture = new PromptWorkbenchFixture(submission: submission);
        var vm = fixture.Vm;
        await vm.OpenAsync(null, default);
        await vm.GenerationChatGpt.CheckCommand.ExecuteAsync(null);
        var picker = vm.GenerationChatGpt;
        picker.Checks.Single(x => x.Component == "Chrome 桥接").Status.ShouldBe("已就绪");
        picker.Checks.Single(x => x.Component == "PrintFlow Studio 插件").Status.ShouldBe("未核实");
        picker.Checks.Single(x => x.Component == "结果接收器").Status.ShouldBe("未配置");
        picker.PresetCommand.Execute(Astra);

        WpfRendering.RenderExpectingNoBindingErrors(() =>
        {
            var view = new ChatGptPickerView { DataContext = picker };
            ((Expander)view.FindName("PickerExpander")).IsExpanded = true;
            return view;
        }, new Size(650, 340), tree =>
        {
            var model = tree.OfType<ComboBox>().Single(x => AutomationProperties.GetAutomationId(x) == "ChatGpt.Model");
            var level = tree.OfType<ComboBox>().Single(x => AutomationProperties.GetAutomationId(x) == "ChatGpt.Level");
            model.SelectedItem.ShouldBe(picker.Model);
            level.SelectedItem.ShouldBe(Astra.Level);
            tree.OfType<Button>().Count(x => AutomationProperties.GetAutomationId(x) == "ChatGpt.Preset").ShouldBe(2);
            return 0;
        });

        submission.Report = submission.Report with { Options = [Sol], Plugin = true, Receiver = "Ready" };
        await picker.CheckCommand.ExecuteAsync(null);
        picker.Warning.ShouldNotBeNullOrWhiteSpace();
        picker.Selection.ShouldBe(Astra);
        picker.Checks.Single(x => x.Component == "PrintFlow Studio 插件").Status.ShouldBe("已确认");
        picker.Checks.Single(x => x.Component == "结果接收器").Status.ShouldContain("本地管道已连接");
        vm.AutoGenerateCommand.CanExecute(null).ShouldBeFalse();
        await vm.AutoGenerateCommand.ExecuteAsync(null);
        submission.Submissions.ShouldBeEmpty();
        submission.Report = submission.Report with { Options = [Sol, Astra] };
        await picker.CheckCommand.ExecuteAsync(null);
        picker.Warning.ShouldBeNull();
        // The menu can still change after checking and before the extension sends.
        submission.FailGeneration = true;
        await vm.AutoGenerateCommand.ExecuteAsync(null);
        vm.Error.ShouldBe("所选 ChatGPT 模型和推理级别不可用。请检查连接并选择可用选项。");
        submission.Submissions.ShouldBe([Astra]);
    }

    [Fact]
    public void Delivery_instructions_only_apply_to_an_outstanding_ChatGPT_conversation()
    {
        using var culture = new OperatorCultureScope("zh-CN");
        var pending = WorkResultCardTests.TaskFor(null, WorkTaskStage.AwaitingReturn) with { WorkConversationId = Guid.NewGuid() };
        new WorkTaskRow(pending).DeliveryHint.ShouldNotBeNull().ShouldContain("没有回执");
        new WorkTaskRow(pending with { WorkConversationId = null }).DeliveryHint.ShouldBeNull();
        new WorkTaskRow(pending with { Stage = WorkTaskStage.AwaitingVerification }).DeliveryHint.ShouldBeNull();
        new WorkTaskRow(pending with { Provider = AiDesignProvider.OpenAiApi }).DeliveryHint.ShouldBeNull();
    }

    [Theory]
    [InlineData(WorkTaskFailure.ComposerChanged, "草稿")]
    [InlineData(WorkTaskFailure.SourceUnavailable, "原对话")]
    [InlineData(WorkTaskFailure.AttachmentsUnavailable, "附件上传")]
    public void History_explains_how_to_resolve_each_page_failure(WorkTaskFailure failure, string expected)
    {
        using var culture = new OperatorCultureScope("zh-CN");
        var failed = WorkResultCardTests.TaskFor(null, WorkTaskStage.NeedsAttention) with { Failure = failure };
        new WorkTaskRow(failed).Problem.ShouldNotBeNull().ShouldContain(expected);
    }

    [Fact]
    public void Task_history_displays_requested_and_confirmed_model_separately()
    {
        using var culture = new OperatorCultureScope("en-US");
        var snapshot = WorkResultCardTests.TaskFor(null, WorkTaskStage.Imported);
        var row = new WorkTaskRow(snapshot with { RequestedModel = Sol, ObservedModel = Astra });
        row.Provider.ShouldBe("ChatGPT");
        row.HasModelDetails.ShouldBeTrue();
        row.RequestedModel.ShouldBe("Requested · GPT-6.2 Sol · Medium");
        row.ObservedModel.ShouldBe("Confirmed · GPT-6.3 Astra · Pro");
        new WorkTaskRow(snapshot).HasModelDetails.ShouldBeFalse();
        new WorkTaskRow(snapshot with { Provider = AiDesignProvider.OpenAiApi }).HasModelDetails.ShouldBeFalse();
    }

    private sealed class GenerationSubmission : IAiDesignTextSubmission
    {
        public ChatGptDiagnostics Report { get; set; } = new("Unified", true, true, true, null, "NotConfigured", Sol, [Sol, Astra, Additional]);
        public List<ChatGptSelection?> Submissions { get; } = [];
        public List<Guid?> CheckedConversationIds { get; } = [];
        public bool FailGeneration { get; set; }

        public Task<OperationResult<ChatGptDiagnostics>> CheckChatGptAsync(Guid? conversationId, CancellationToken ct)
        {
            CheckedConversationIds.Add(conversationId);
            return Task.FromResult(OperationResult.Ok(Report));
        }

        public Task<OperationResult<AiDesignWorkSubmission>> SubmitAsync(AiAuthoringDraft draft, ChatGptSelection? selection, CancellationToken ct)
        {
            Submissions.Add(selection);
            return Task.FromResult(FailGeneration
                ? OperationResult.Fail<AiDesignWorkSubmission>(FailureCode.AdapterUnavailable, "WorkModelUnavailable")
                : OperationResult.Ok(new AiDesignWorkSubmission(Guid.NewGuid(), Guid.NewGuid(), null)));
        }

        public Task<OperationResult<AiDesignWorkSubmission>> SubmitAsync(AiAuthoringDraft draft, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<OperationResult<AiUnit>> StopReceivingAsync(Guid requestId, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class PickerSettings : ISettingsRepository
    {
        public SettingEntry? Stored { get; private set; }

        public Task<OperationResult<SettingEntry?>> ReadAsync(SettingKey key, CancellationToken ct) =>
            Task.FromResult(OperationResult.Ok<SettingEntry?>(Stored?.Key == key ? Stored : null));

        public Task<OperationResult<AiUnit>> UpsertAsync(IReadOnlyList<SettingEntry> entries, CancellationToken ct)
        {
            Stored = entries.Single();
            return Task.FromResult(OperationResult.Ok());
        }

        public Task<OperationResult<IReadOnlyList<SettingEntry>>> ReadAllAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
