using System.Globalization;
using PrintFlow.Domain.Ids;
using PrintFlow.Domain.Outputs;
using PrintFlow.Domain.Results;
using static PrintFlow.Workflow.Prn.PrnMillimetres;

namespace PrintFlow.Workflow.Prn;

public sealed record PrnLayoutInput(ReviewId ReviewId, string FileName, int Copies, double WidthMm, double HeightMm)
{
    internal bool IsExternalTiff { get; private init; }

    public static PrnLayoutInput From(PrnJobMember m) => new(m.ReviewId, m.Source.FileName, m.Copies, m.WidthMm, m.HeightMm);
    public static PrnLayoutInput From(ExternalTiffItem item)
    {
        // Keep the operator's entries in the draft. Plan and verify MainTop against the unscaled canvas.
        double width = item.WidthMm ?? 0, height = item.HeightMm ?? 0;
        if (item.Canvas is { } canvas && canvas.Matches(width, height))
        {
            width = PrintDimensions.MillimetresFromPixels((int)canvas.PixelWidth);
            height = PrintDimensions.MillimetresFromPixels((int)canvas.PixelHeight);
        }
        return new(new(item.Id), item.FileName, item.Copies, width, height) { IsExternalTiff = true };
    }
}

public static partial class PrnLayoutPlanner
{
    /// <summary>Lay out all requested sample copies from the approved full canvases on a worker thread.</summary>
    public static Task<OperationResult<PrnLayout>> PlanSampleAsync(IReadOnlyList<PrnJobMember> members,
        PrnPreset preset, CancellationToken cancellationToken = default) =>
        Task.Run(() => PlanSample(members, preset, cancellationToken), cancellationToken);

    private static OperationResult<PrnLayout> PlanSample(IReadOnlyList<PrnJobMember> members, PrnPreset preset,
        CancellationToken token, bool workstation = false, bool centerRows = true) =>
        PlanSample(members.Select(PrnLayoutInput.From).OrderBy(m => m.ReviewId.Value).ToArray(),
            preset, token, workstation, centerRows, TiffRotation.Automatic);

    public static Task<OperationResult<PrnLayout>> PlanExternalAsync(IReadOnlyList<ExternalTiffItem> inputs,
        PrnPreset preset, TiffRotation rotation, CancellationToken token = default) => Task.Run<OperationResult<PrnLayout>>(() =>
    {
        if (!Enum.IsDefined(rotation) || preset.GapMm < 10 || inputs.Any(i => !i.Confirmed))
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Confirm all TIFFs and allow at least 10 mm clearance.");
        // Import order and freshly assigned draft IDs must not decide which canvas goes first.
        var members = inputs.OrderBy(i => i.SourcePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Sha256, StringComparer.Ordinal).ThenBy(i => i.Id)
            .Select(PrnLayoutInput.From).OrderByDescending(m => m.WidthMm * m.HeightMm)
            .ThenByDescending(m => m.WidthMm).ThenByDescending(m => m.HeightMm).ToArray();
        var layout = PlanSample(members, preset, token, workstation: true, centerRows: true, rotation);
        if (layout.IsFailure) return layout;
        return PrnLayoutValidator.ValidateWorkstationPlan(members, preset, layout.Value, token);
    }, token);

    private static OperationResult<PrnLayout> PlanSample(IReadOnlyList<PrnLayoutInput> members, PrnPreset preset,
        CancellationToken token, bool workstation, bool centerRows, TiffRotation rotation)
    {
        if (members.Count == 0 || !Positive(preset.WidthMm) || !double.IsFinite(preset.GapMm) || preset.GapMm < 0)
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Invalid sample page, gap or empty member list.");

        try
        {
            decimal page = Millimetres(preset.WidthMm), gap = Millimetres(preset.GapMm);
            List<SampleItem> items = [];
            HashSet<ReviewId> reviews = [];
            long count = 0;
            foreach (var member in members)
            {
                token.ThrowIfCancellationRequested();
                if (!Positive(member.WidthMm) || !Positive(member.HeightMm) || member.Copies <= 0 ||
                    !reviews.Add(member.ReviewId))
                    return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet,
                        $"Invalid sample dimensions, copies or duplicate input for {member.FileName}.");
                count += member.Copies;
                if (count > Array.MaxLength)
                    return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "The sample exceeds the supported copy count.");
                decimal width = Millimetres(member.WidthMm), height = Millimetres(member.HeightMm);
                var item = new SampleItem(member.ReviewId, member.Copies, width, height, rotation);
                if (item.MinimumWidth > page)
                    return OperationFailure.Create(FailureCode.PreconditionNotMet,
                        FormattableString.Invariant($"{member.FileName} measures {width} × {height} mm and exceeds the {page} mm page with the selected rotation."),
                        context: new Dictionary<string, string>
                        {
                            ["reviewId"] = member.ReviewId.Value.ToString("D"),
                            ["fileName"] = member.FileName,
                            ["widthMm"] = width.ToString(CultureInfo.InvariantCulture),
                            ["heightMm"] = height.ToString(CultureInfo.InvariantCulture),
                            ["pageWidthMm"] = page.ToString(CultureInfo.InvariantCulture)
                        });
                items.Add(item);
            }

            // Sorting members before expanding copies keeps the source and copy tie-breaks stable.
            var stable = items.ToArray();
            bool external = members.All(m => m.IsExternalTiff);
            var best = Pack(stable, page, gap, rowsOnly: true, token, workstation, external);
            List<SampleItem[]> triedOrders = [];
            foreach (var sorted in new[]
            {
                stable.OrderByDescending(i => i.Width * i.Height),
                stable.OrderByDescending(i => Math.Max(i.Width, i.Height)),
                stable.OrderByDescending(i => i.Height)
            })
            {
                token.ThrowIfCancellationRequested();
                var order = sorted.ToArray();
                if (triedOrders.Any(previous => previous.SequenceEqual(order))) continue;
                triedOrders.Add(order);
                var trial = Pack(order, page, gap, rowsOnly: false, token, workstation, external);
                if (external ? trial.Height < best.Height : trial.Precedes(best, token)) best = trial;
            }
            // The shortest first placement can force its neighbour onto another row
            // in every ordering. Also try the narrow orientation before comparing total height.
            if (rotation == TiffRotation.Automatic && count > 1)
            {
                var narrow = stable.Select(i => i with
                {
                    Rotation = i.Width <= i.Height ? TiffRotation.Original : TiffRotation.QuarterTurn
                });
                var trial = Pack(narrow, page, gap, rowsOnly: true, token, workstation, external);
                if (trial.Height < best.Height) best = trial;
                if (external && stable.Length > 1)
                {
                    // Leave a column beside the largest canvas, but let smaller ones turn independently.
                    var column = Pack(narrow.Take(1).Concat(stable.Skip(1)), page, gap, rowsOnly: false,
                        token, workstation, external);
                    if (column.Height < best.Height) best = column;
                }
            }
            if (external && stable.Length > 1 && count <= 12)
                best = ImproveMixedLayout(stable, (int)count, page, gap, best, token);
            return best.ToLayout(centerRows, token);
        }
        catch (OverflowException)
        {
            return OperationResult.Fail<PrnLayout>(FailureCode.PreconditionNotMet, "Sample geometry exceeds the supported numeric range.");
        }
    }

    private sealed record SampleItem(ReviewId Review, int Copies, decimal Width, decimal Height, TiffRotation Rotation)
    {
        public decimal MinimumWidth => Rotation switch
        {
            TiffRotation.Original => Width,
            TiffRotation.QuarterTurn => Height,
            _ => Math.Min(Width, Height)
        };
    }

    // Branch over the next canvas, orientation and supported left edges. A deterministic
    // budget keeps preview and submission identical even on workstations of different speeds.
    private static SampleSheet ImproveMixedLayout(SampleItem[] items, int count, decimal page, decimal gap,
        SampleSheet best, CancellationToken token)
    {
        int budget = 30_000;
        int[] placed = new int[items.Length];
        Search(new SampleSheet(page, gap, workstation: true, external: true), count);
        return best;

        void Search(SampleSheet sheet, int remaining)
        {
            token.ThrowIfCancellationRequested();
            if (remaining == 0)
            {
                best = sheet;
                return;
            }
            HashSet<(decimal, decimal)> tried = [];
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                if (placed[i] == item.Copies || !tried.Add((item.Width, item.Height))) continue;
                foreach (decimal edge in sheet.LeftEdges)
                {
                    for (int angle = 0; angle <= 90; angle += 90)
                    {
                        if (--budget < 0) return;
                        if (sheet.TryPlace(item, placed[i] + 1, edge, angle, null, token) is not { } box ||
                            box.Bottom >= best.Height) continue;
                        var next = sheet.WithBox(box);
                        placed[i]++;
                        Search(next, remaining - 1);
                        placed[i]--;
                        if (sheet.Height >= best.Height) return;
                    }
                }
            }
        }
    }

    private sealed record SampleBox(ReviewId Review, int Copy, decimal X, decimal Y, decimal Width, decimal Height, int Angle)
    {
        public decimal Right => X + Width;
        public decimal Bottom => Y + Height;
        public (decimal, decimal, int, Guid, int) PositionKey => (Y, X, Angle, Review.Value, Copy);
    }

    private static SampleSheet Pack(IEnumerable<SampleItem> order, decimal page, decimal gap, bool rowsOnly,
        CancellationToken token, bool workstation, bool external)
    {
        var sheet = new SampleSheet(page, gap, workstation, external);
        decimal nextX = 0, rowTop = 0;
        foreach (var item in order)
        {
            for (int copy = 1; copy <= item.Copies; copy++)
            {
                token.ThrowIfCancellationRequested();
                SampleBox box;
                if (rowsOnly)
                {
                    if (sheet.FitX(nextX, item.MinimumWidth) is null)
                    {
                        nextX = 0;
                        rowTop = sheet.Height + gap;
                    }
                    box = sheet.Choose(item, copy, [nextX], rowTop, token);
                    nextX = box.Right + gap;
                }
                else
                {
                    box = sheet.Choose(item, copy, sheet.LeftEdges, null, token);
                }
                sheet.Add(box);
            }
        }
        return sheet;
    }

    private sealed class SampleSheet(decimal page, decimal gap, bool workstation, bool external)
    {
        private readonly SortedSet<SampleBox> _boxes = new(
            Comparer<SampleBox>.Create((a, b) => a.PositionKey.CompareTo(b.PositionKey)));
        public SortedSet<decimal> LeftEdges { get; } = [0];
        public decimal Height { get; private set; }

        public void Add(SampleBox box)
        {
            _boxes.Add(box);
            decimal next = box.Right + gap;
            if (next < page) LeftEdges.Add(next);
            Height = Math.Max(Height, box.Bottom);
        }

        public SampleSheet WithBox(SampleBox box)
        {
            var next = new SampleSheet(page, gap, workstation, external);
            foreach (var existing in _boxes) next.Add(existing);
            next.Add(box);
            return next;
        }

        public decimal? FitX(decimal desired, decimal width)
        {
            decimal x = NextCoordinate(desired, workstation);
            if (x + width <= page) return x;
            if (!external || desired == 0 || width > page) return null;
            decimal last = decimal.Floor((page - width) * 1000) / 1000;
            return HasHorizontalGap(last - desired + gap, gap, page - width - last, external) ? last : null;
        }

        public SampleBox Choose(SampleItem item, int copy, IEnumerable<decimal> leftEdges, decimal? rowTop,
            CancellationToken token)
        {
            SampleBox? best = null;
            (decimal Height, decimal Top, decimal Left, int Angle) bestScore = default;
            foreach (var edge in leftEdges)
            {
                token.ThrowIfCancellationRequested();
                for (int angle = 0; angle <= 90; angle += 90)
                {
                    if (TryPlace(item, copy, edge, angle, rowTop, token) is not { } box) continue;
                    var score = (Math.Max(Height, box.Bottom), box.Y, box.X, angle);
                    if (best is null || score.CompareTo(bestScore) < 0)
                    {
                        best = box;
                        bestScore = score;
                    }
                }
            }
            // In mixed mode x=0 above the last box is always feasible. Row mode starts a new row if needed.
            return best!;
        }

        public SampleBox? TryPlace(SampleItem item, int copy, decimal desired, int angle, decimal? rowTop,
            CancellationToken token)
        {
            if (angle == 0 && item.Rotation == TiffRotation.QuarterTurn ||
                angle == 90 && (item.Rotation == TiffRotation.Original ||
                    item.Rotation == TiffRotation.Automatic && item.Width == item.Height)) return null;
            var (width, height) = angle == 0 ? (item.Width, item.Height) : (item.Height, item.Width);
            if (FitX(desired, width) is not { } x) return null;
            decimal y = rowTop.HasValue ? PlaceTop(rowTop.Value, height, angle, workstation)
                : FirstFreeTop(x, width, height, angle, token);
            return new SampleBox(item.Review, copy, x, y, width, height, angle);
        }

        // At a fixed X, the first free Y dominates every lower candidate. Sweep in top-edge order,
        // jumping to a blocking box's bottom + gap until the canvas fits in a hole or below the sheet.
        private decimal FirstFreeTop(decimal x, decimal width, decimal height, int angle, CancellationToken token)
        {
            decimal y = PlaceTop(0, height, angle, workstation);
            foreach (var box in _boxes)
            {
                token.ThrowIfCancellationRequested();
                if (y + height + gap <= box.Y) break;
                if (HasHorizontalGap(box.X - x - width, gap, page - box.Right, external) ||
                    HasHorizontalGap(x - box.Right, gap, page - x - width, external)) continue;
                y = Math.Max(y, PlaceTop(box.Bottom + gap, height, angle, workstation));
            }
            return y;
        }

        public bool Precedes(SampleSheet other, CancellationToken token)
        {
            if (Height != other.Height) return Height < other.Height;
            using var prior = other._boxes.GetEnumerator();
            foreach (var box in _boxes)
            {
                token.ThrowIfCancellationRequested();
                prior.MoveNext();
                int comparison = box.PositionKey.CompareTo(prior.Current.PositionKey);
                if (comparison != 0) return comparison < 0;
            }
            return false;
        }

        public PrnLayout ToLayout(bool centerRows, CancellationToken token)
        {
            var placements = new List<PrnPlacement>(_boxes.Count);
            List<SampleBox> row = [];
            decimal occupied = 0;
            decimal bottom = 0;
            foreach (var box in _boxes)
            {
                token.ThrowIfCancellationRequested();
                // A horizontal cut needs a full vertical gap across the sheet. Move
                // nested canvases together whenever the cut would pass through one.
                if (row.Count > 0 && box.Y >= bottom + gap)
                    EmitRow();
                row.Add(box);
                bottom = Math.Max(bottom, box.Bottom);
            }
            EmitRow();
            return new PrnLayout(AsDouble(page), AsDouble(occupied),
                AsDouble(workstation ? WorkstationPageHeight(Height) : Height), placements.AsReadOnly());

            void EmitRow()
            {
                decimal left = row.Min(b => b.X);
                decimal right = row.Max(b => b.Right);
                decimal offset = centerRows ? CenteredMargin(page, right - left, workstation) - left : 0;
                occupied = Math.Max(occupied, right + offset);
                foreach (var b in row)
                {
                    token.ThrowIfCancellationRequested();
                    placements.Add(new PrnPlacement(b.Review, b.Copy, AsDouble(b.X + offset), AsDouble(b.Y),
                        AsDouble(b.Width), AsDouble(b.Height), b.Angle));
                }
                row.Clear();
            }
        }
    }
}
