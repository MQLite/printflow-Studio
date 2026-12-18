using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using PrintFlow.Domain.Files;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Results;
using PrintFlow.Infrastructure.Adapters.Magick;
using PrintFlow.Infrastructure.Adapters.Photoshop;
using PrintFlow.Infrastructure.Automation;
using PrintFlow.Infrastructure.Configuration;
using PrintFlow.Infrastructure.Delivery;
using PrintFlow.Infrastructure.Prn;
using PrintFlow.Infrastructure.Sqlite;
using PrintFlow.Infrastructure.Workspace;
using PrintFlow.Tests.Fixtures;
using PrintFlow.Tests.Integration.Automation;
using PrintFlow.Workflow.Prn;
using Xunit.Abstractions;

namespace PrintFlow.Tests.Smoke;

public sealed class RoundedArtworkWorkstationSmoke(ITestOutputHelper log)
{
    [Fact]
    public async Task Photoshop_and_Magick_readback_for_all_three_white_ink_branches()
    {
        if (Environment.GetEnvironmentVariable("PRINTFLOW_ROUNDED_PHOTOSHOP_SMOKE") != "1") return;
        var (configuration, root) = Setup("tiff");
        var workspace = new FileWorkspace(root);
        var (path, preset) = Preset(configuration);
        var local = new MagickProductionTiffProcessor(workspace, path, preset.ManifestSha256);
        var photoshop = PhotoshopAutomationComposition.CreateProductionProcessor(
            path, preset.ManifestSha256, workspace, Path.Combine(root, "Evidence"), TimeProvider.System);
        log.WriteLine(root);
        await using var lease = await WorkstationAutomationLeaseScope.AcquireDefaultAsync();
        var failures = new List<string>();
        Sha256? fixtureHash = null;
        foreach (var branch in Enum.GetValues<WhiteUnderbaseBranch>())
        {
            int[]? baseline = null;
            foreach (bool adobe in new[] { false, true })
            {
                string backend = adobe ? "Photoshop" : "Magick";
                var request = RoundedArtworkFixture.Create(workspace, preset, branch, $"{backend}-{branch}");
                var generated = adobe ? await photoshop.GenerateAsync(request, default) : await local.GenerateAsync(request, default);
                string input = workspace.ResolveAbsolute(request.ApprovedInput);
                Hash(input).ShouldBe(request.Preparation.SourceSha256);
                fixtureHash ??= request.Preparation.SourceSha256;
                request.Preparation.SourceSha256.ShouldBe(fixtureHash.Value);
                string tiff = workspace.ResolveAbsolute(request.ExpectedOutput);
                object evidence;
                if (generated.IsFailure)
                {
                    failures.Add($"{backend}/{branch}: {generated.Failure.TechnicalDetail}");
                    evidence = generated.Failure;
                }
                else
                {
                    var inspection = new ProductionTiffInspector().InspectForReview(tiff).Value;
                    using var file = File.OpenRead(tiff);
                    var points = new[] { (25, 25), (140, 20), (55, 55), (635, 25), (330, 240), (330, 26), (420, 180) };
                    var samples = points.Select(p => new { p.Item1, p.Item2, Inks = RoundedArtworkTests
                        .ReadSample(file, inspection.Raster, p.Item1, p.Item2).Select(b => (int)b).ToArray() }).ToArray();
                    generated.Value.ValidatedImageSha256.ShouldBe(Hash(tiff));
                    samples[0].Inks.ShouldBe([0, 0, 0, 0, 255]);
                    samples[4].Inks.ShouldBe(samples[0].Inks);
                    samples[1].Inks[4].ShouldBe((int)branch == 0 ? 0 : 255);
                    Math.Abs(samples[2].Inks[4] - new[] { 0, 4, 255 }[(int)branch]).ShouldBeLessThanOrEqualTo(2);
                    samples[3].Inks[0].ShouldBeGreaterThan(220);
                    samples[3].Inks[4].ShouldBe(0);
                    samples[5].Inks[4].ShouldBeInRange(125, 129);
                    samples[6].Inks[1].ShouldBeGreaterThan(220);
                    int[] inks = samples.SelectMany(sample => sample.Inks).ToArray();
                    baseline ??= inks;
                    inks.Zip(baseline).Max(pair => Math.Abs(pair.First - pair.Second)).ShouldBeLessThanOrEqualTo(3);
                    evidence = new { Input = input, InputSha256 = Hash(input), request.ArtworkCorners, branch,
                        Path = tiff, Sha256 = Hash(tiff), inspection.Facts, Samples = samples };
                }
                WriteEvidence(Path.Combine(Path.GetDirectoryName(tiff)!, "readback.json"), evidence);
            }
        }
        failures.ShouldBeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task MainTop_FILE_publishes_and_preserves_rounded_and_unselected_corners_in_five_planes()
    {
        if (Environment.GetEnvironmentVariable("PRINTFLOW_ROUNDED_MAINTOP_SMOKE") != "1") return;
        var (configuration, root) = Setup("prn");
        log.WriteLine(root);
        var workspace = new FileWorkspace(root);
        var (path, preset) = Preset(configuration);
        var request = RoundedArtworkFixture.Create(workspace, preset, WhiteUnderbaseBranch.W1_1px, "FileOutput");
        var local = new MagickProductionTiffProcessor(workspace, path, preset.ManifestSha256);
        Success(await local.GenerateAsync(request, default));
        var factory = new SqliteConnectionFactory(Path.Combine(root, "qa.db"));
        using (var connection = factory.Open())
            Success(MigrationRunner.Migrate(connection));
        var repository = new SqlitePrnJobRepository(factory);
        string jobRoot = Path.Combine(root, "PrnJobs");
        var draft = new FileExternalTiffDraft(Path.Combine(root, "Draft"));
        var external = new ExternalPrnJobs(repository, draft, jobRoot);
        var inputs = new FilePrnJobInputs(workspace, new WindowsDeliveryFileSystem(), jobRoot);
        var jobs = new PrnJobService(repository, new(new SqliteSessionRepository(factory), inputs), external);
        var leases = new SqliteWorkstationAutomationLeaseManager();
        var exporter = new MaintopPrnExporter(jobs, repository, leases, jobRoot,
            evidenceSink: new GdiWindowEvidenceSink(Path.Combine(root, "Evidence"), TimeProvider.System));
        var publication = new PrnPublicationService(repository, jobs, exporter, leases, jobRoot, [jobRoot]);
        var driver = new PrnPreset("HS 3200 DTF", DriverProfile: "V720x2400 8 Pass");
        draft.Import([workspace.ResolveAbsolute(request.ExpectedOutput)]).ShouldBeEmpty();
        var input = draft.Read().Single();
        draft.Confirm(input.Id, 1, input.WidthMm!.Value, input.HeightMm!.Value);
        var confirmed = draft.Read();
        var rotation = TiffRotation.QuarterTurn;
        var plan = Success(await PrnLayoutPlanner.PlanExternalAsync(confirmed, driver, rotation));
        string destination = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Published")).FullName, "rounded.prn");
        var submitted = Success(await external.SubmitAsync(Guid.NewGuid(), new(confirmed, driver, rotation, plan), destination, default));
        var attempt = Success(await publication.ExportAsync(submitted.RequestId, destination, default));
        var history = Success(await repository.FindHistoryByRequestAsync(submitted.RequestId, default))!;
        WriteEvidence(Path.Combine(root, "history.json"), history);
        attempt.Outcome.ShouldBe(PrnAttemptOutcome.Exported, attempt.Detail);
        var final = attempt.FinalFile.ShouldNotBeNull();
        final.Path.ShouldBe(destination);
        final.ByteLength.ShouldBe(new FileInfo(destination).Length);
        final.Sha256.ShouldBe(Hash(destination));
        history.Progress.Attempts.Single().FinalFile.ShouldBe(final);

        string ripPath = Directory.EnumerateFiles(jobRoot, "rip.json", SearchOption.AllDirectories).Single();
        var report = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(ripPath));
        var rip = report.Deserialize<PrnExportEvidence>().ShouldNotBeNull();
        rip.OutputRoute.ShouldBe("FILE");
        rip.Settings.Device.ShouldBe(driver.Name);
        rip.Settings.Resolution.ShouldBe(driver.DriverProfile);
        rip.Settings.Mirrored.ShouldBeTrue();
        report.GetProperty("StagedFile").GetProperty("Sha256").GetProperty("Value").GetString().ShouldBe(final.Sha256.Value);
        using var file = File.OpenRead(destination);
        using var reader = new BinaryReader(file);
        int[] header = Enumerable.Range(0, 12).Select(_ => reader.ReadInt32()).ToArray();
        int stride = header[3], rows = header[4];
        header[7].ShouldBe(5);
        stride.ShouldBe(rip.Raster.BytesPerPlaneRow);
        rows.ShouldBe(rip.Raster.Rows);
        file.Length.ShouldBe(48L + 5L * stride * rows);
        var placement = rip.Layout.Objects.Single();
        placement.RotationDegrees.ShouldBe(90);
        var samples = new List<Probe>();
        foreach (var (sx, sy, hasInk) in new[] { (26, 26, false), (633, 453, false),
            (633, 26, true), (26, 453, true), (85, 85, true), (330, 240, false) })
        {
            double xMm = placement.XMm + (sy + .5) * 25.4 / 300;
            double yMm = placement.YMm - (sx + .5) * 25.4 / 300;
            int x = (int)Math.Floor((rip.Layout.PageWidthMm - xMm) * 720 / 25.4);
            int y = (int)Math.Floor(yMm * 2400 / 25.4);
            x.ShouldBeInRange(4, header[5] - 5);
            y.ShouldBeInRange(2, rows - 3);
            int[] nonzero = new int[5];
            for (int ink = 0; ink < 5; ink++)
            for (int dy = -2; dy <= 2; dy++)
            {
                file.Position = 48L + ((y + dy) * 5L + ink) * stride + x / 4 - 1;
                nonzero[ink] += reader.ReadBytes(3).Count(b => b != 0);
            }
            bool pass = hasInk ? nonzero[4] > 0 && nonzero.Take(4).Sum() > 0 : nonzero.Sum() == 0;
            samples.Add(new(sx, sy, x, y, hasInk, nonzero, pass));
        }
        WriteEvidence(Path.Combine(root, "samples.json"), new { request.ArtworkCorners,
            SourceSha256 = request.Preparation.SourceSha256, TiffSha256 = input.Sha256, Final = final, Rip = report, Samples = samples });
        foreach (var sample in samples)
            sample.Pass.ShouldBeTrue(JsonSerializer.Serialize(sample));
    }

    private sealed record Probe(int SourceX, int SourceY, int X, int Y, bool HasInk, int[] Nonzero, bool Pass);

    private static (PrintFlowConfiguration, string Root) Setup(string label)
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "PrintFlowStudio.sln")))
            current = current.Parent;
        var configuration = PrintFlowConfiguration.LoadFromFile(Path.Combine(current!.FullName, "appsettings.json"));
        var root = Directory.CreateDirectory(Path.Combine(configuration.Workspace.Root, "QA", "SCRUM-11325",
            $"{label}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}"));
        return (configuration, root.FullName);
    }

    private static (string, ProductionPresetRef) Preset(PrintFlowConfiguration configuration) =>
        (Path.Combine(configuration.Workspace.Root, configuration.Preset.Path),
            new(configuration.Preset.Id, configuration.Preset.Version, Sha256.Parse(configuration.Preset.ExpectedSha256)));

    private static Sha256 Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Sha256.FromBytes(SHA256.HashData(stream));
    }

    private static void WriteEvidence(string path, object report) =>
        File.WriteAllText(path, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));

    private static T Success<T>(OperationResult<T> result)
    {
        result.IsSuccess.ShouldBeTrue(result.IsFailure ? result.Failure.TechnicalDetail : "");
        return result.Value;
    }
}
