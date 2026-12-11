using PrintFlow.Infrastructure.Adapters.Meitu;
using PrintFlow.Tests.Fixtures;

namespace PrintFlow.Tests.Unit.Automation;

public sealed class MeituSpacedMarkerTests
{
    private static MeituObservation Spaced(string title, IEnumerable<string> captions) =>
        new(title, [.. captions.Select(caption => string.Join("　", caption.ToCharArray()))],
            [], true, null, null);

    [Fact]
    public void Welcome_captions_can_wrap_while_the_window_title_stays_exact()
    {
        var observation = Spaced("美图秀秀", MeituFakes.WelcomeMarkers);
        MeituStateClassifier.Classify(MeituFakes.Baseline(), observation).State
            .ShouldBe(MeituStartingState.KnownWelcome);
        MeituStateClassifier.Classify(MeituFakes.Baseline(), observation with { WindowTitle = "美图 秀秀" })
            .State.ShouldBe(MeituStartingState.Unknown);
    }

    [Fact]
    public void Loaded_surface_accepts_whitespace_in_controls_but_preserves_filename_identity()
    {
        var identity = MeituFakes.DocumentIdentity();
        MeituDocumentIdentityRule.MatchesLoadedEditor(identity, Spaced(MeituFakes.EditorTitle,
            MeituFakes.EditorMarkers)).ShouldBeTrue();
        MeituDocumentIdentityRule.MatchesExpectedWorkingCopy(identity, "a b.png", "ab_副本").ShouldBeFalse();
    }

    [Fact]
    public void Busy_markers_still_block_actions_in_both_modules_when_the_progress_text_wraps()
    {
        var baseline = MeituFakes.Baseline();
        foreach (var markers in new[] { MeituFakes.BusyMarkers, MeituFakes.BackgroundBusyMarkers })
        {
            MeituStateClassifier.Classify(baseline, Spaced(MeituFakes.EditorTitle, markers))
                .State.ShouldBe(MeituStartingState.Busy);
        }
    }
}
