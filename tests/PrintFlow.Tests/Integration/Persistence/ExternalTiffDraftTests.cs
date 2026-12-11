using System.IO;
using System.Security.Cryptography;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Tests.Fixtures;

namespace PrintFlow.Tests.Integration.Persistence;

public sealed class ExternalTiffDraftTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("PrintFlowDraft-").FullName;
    private FileExternalTiffDraft Open() => new(Path.Combine(_root, "draft"));

    [Fact]
    public void Same_named_inputs_survive_partial_failure_append_and_reopen_without_the_originals()
    {
        string a = Sample("a", 12), b = Sample("b", 20);
        string broken = Path.Combine(_root, "broken.tif");
        File.WriteAllText(broken, "not a TIFF");
        var draft = Open();
        draft.Import([a]).ShouldBeEmpty();
        var failures = draft.Import([broken, b]);
        failures.Single().SourcePath.ShouldBe(broken);
        var rows = draft.Read();
        rows.Select(r => r.SourcePath).ShouldBe([a, b]);
        rows[0].Sha256.ShouldNotBe(rows[1].Sha256);
        rows[0].WidthMm!.Value.ShouldBe(12 * 25.4 / 300, .000001);
        draft.Confirm(rows[0].Id, 3, 135.5, 80.25);
        Directory.Move(Path.GetDirectoryName(a)!, Path.Combine(_root, "moved-a"));
        File.Delete(b);

        var restarted = Open();
        var saved = restarted.Read();
        saved[0].Copies.ShouldBe(3);
        saved[0].Confirmed.ShouldBeTrue();
        saved[0].WidthMm.ShouldBe(135.5);
        saved[0].HeightMm.ShouldBe(80.25);
        foreach (var item in saved)
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(restarted.InputPath(item.Id)))).ShouldBe(item.Sha256);
        restarted.Remove(saved[0].Id);
        Open().Read().Single().ShouldBe(saved[1]);
        File.Exists(restarted.InputPath(saved[0].Id)).ShouldBeFalse();
    }

    [Fact]
    public void Multipage_rejection_identifies_the_file_and_leaves_the_draft_empty()
    {
        string source = Sample("pages", 10, multipage: true);
        var draft = Open();
        var failure = draft.Import([source]).Single();
        failure.SourcePath.ShouldBe(source);
        failure.PageCount.ShouldBe(2);
        draft.Read().ShouldBeEmpty();
        File.Exists(source).ShouldBeTrue();
    }

    [Fact]
    public void Interrupted_append_recovers_only_the_tracked_copy_and_keeps_the_saved_draft()
    {
        string source = Sample("source", 8);
        var store = Open();
        store.Import([source]).ShouldBeEmpty();
        var saved = store.Read().Single();
        Guid pending = Guid.NewGuid(), unrelated = Guid.NewGuid();
        File.Copy(source, store.InputPath(pending));
        File.Copy(source, store.InputPath(unrelated));
        File.WriteAllBytes(Path.Combine(_root, "draft", "draft.lock"), pending.ToByteArray());

        Open().Read().Single().ShouldBe(saved);
        File.Exists(store.InputPath(pending)).ShouldBeFalse();
        File.Exists(store.InputPath(unrelated)).ShouldBeTrue();
        new FileInfo(Path.Combine(_root, "draft", "draft.lock")).Length.ShouldBe(0);
    }

    private string Sample(string folder, int width, bool multipage = false)
    {
        string path = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, folder)).FullName, "art.tif");
        ProductionTiffFixture.WriteAt(path, new(PixelWidth: width, IncludePyramidIfd: multipage));
        return path;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
