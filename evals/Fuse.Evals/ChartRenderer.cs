using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Fuse.Evals;

/// <summary>
///     Renders <c>site/assets/benefits.svg</c>, the chart the README and the results page show, from the newest correctness and
///     selection result of every pinned open-source repository, and below them three tables from the newest correctness,
///     selection and latency results: check latency on a warm engine, accuracy against the real build and test run, and
///     engine memory. The first two panels are <c>fuse check</c> against <c>dotnet build</c>, and
///     <c>fuse test</c> against <c>dotnet test</c>. Each has one cell per repository on a card, drawn like the landing page's
///     lanes: the dotnet command at full length, Fuse at its median time as a share of that, each with its time, and under
///     them how many times faster Fuse is, then for each command the range from its fastest to its slowest case, its mean
///     and its P95, so the median is not shown without the spread behind it. A header names Fuse with its logo, what it
///     is, its website and repository, and the last lines name the version and date measured and where every number is
///     documented, so the chart still says what it is when it is shared on its own. Every number is read from the result files, so the chart and the landing page
///     agree as long as both are updated from the same files. The colors and fonts are the site's; a dark variant applies
///     when the viewer asks for one.
/// </summary>
internal static partial class ChartRenderer
{
    private const int Width = 800;
    private const int PadX = 36;
    private const int ColumnGap = 56;
    private const int CellWidth = (Width - 2 * PadX - ColumnGap) / 2;
    private const int LabelWidth = 96;
    private const int TimeWidth = 56;
    private const int LaneGap = 12;
    private const int TrackHeight = 10;
    private const int TrackRadius = 4;
    private const int TrackWidth = CellWidth - LabelWidth - TimeWidth - 2 * LaneGap;

    // Vertical distances, all in the SVG's own units. A panel starts at its top, and a cell starts at the baseline of
    // its repository name.
    private const int TopMargin = 40;
    private const int HeaderHeight = 92;
    private const int PanelSubtitleBaseline = 46;
    private const int PanelGridTop = 96;
    private const int FirstLaneCenter = 25;
    private const int LaneSpacing = 22;
    private const int SpeedupBaseline = 77;
    private const int StatsBaseline = 97;
    private const int StatsSpacing = 17;
    private const int CellHeight = 126;
    private const int RowPitch = 166;
    private const int PanelSpacing = 26;
    private const int NoteOffset = 42;
    private const int BottomMargin = 26;

    // A cell's card reaches this far past its text on each side and above the repository name; it ends with the cell.
    private const int CardPad = 16;
    private const int CardTop = 28;

    // A table panel: its header row's baseline below the subtitle, and the distance between rows.
    private const int TableHeaderBaseline = 82;
    private const int TableRowPitch = 28;
    private const int TableBottom = 14;

    private const string Style = """
          .bg { fill: #fcfcfb; stroke: #e3e2dc; }
          .brand { font-size: 24px; font-weight: 700; letter-spacing: -0.3px; }
          .tagline { font-size: 13.5px; fill: #525760; }
          .site { font-size: 14px; font-weight: 600; fill: #0f1b33; }
          .repo-url { font-size: 12.5px; fill: #525760; }
          .rule { stroke: #e3e2dc; }
          .accent-rule { stroke: #efa73a; stroke-width: 2.5; }
          text { font-family: ui-sans-serif, system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; fill: #0f1b33; }
          .mono { font-family: ui-monospace, SFMono-Regular, Consolas, "Liberation Mono", monospace; }
          .panel { font-size: 21px; font-weight: 700; letter-spacing: -0.3px; }
          .sub { font-size: 14px; fill: #525760; }
          .sub .mono { font-size: 13px; }
          .repo { font-size: 15px; font-weight: 600; }
          .meta, .note { font-size: 13px; fill: #525760; }
          .note { font-size: 12.5px; }
          .cmd, .t { font-size: 13.5px; fill: #525760; }
          .t { font-variant-numeric: tabular-nums; }
          .fuse-text { fill: #0f1b33; font-weight: 600; }
          .speed { font-size: 13px; fill: #525760; }
          .speed tspan { fill: #0f1b33; font-weight: 700; }
          .stats { font-size: 11.5px; fill: #525760; font-variant-numeric: tabular-nums; }
          .track { fill: #e7e6e0; }
          .fill-slow { fill: #b2b5bc; }
          .fill-fuse { fill: #0f1b33; }
          .card { fill: #f3f2ee; }
          .th { font-size: 12px; fill: #525760; font-weight: 600; }
          .td { font-size: 13.5px; fill: #0f1b33; font-variant-numeric: tabular-nums; }
          .td.good { fill: #9a5700; font-weight: 700; }
          .row-rule { stroke: #e3e2dc; }
          @media (prefers-color-scheme: dark) {
            .card { fill: #151e30; }
            .th { fill: #9ba7bb; }
            .td { fill: #eef2f8; }
            .td.good { fill: #f4b956; }
            .row-rule { stroke: #25314a; }
            .bg { fill: #0d1320; stroke: #25314a; }
            .tagline, .repo-url { fill: #9ba7bb; }
            .site { fill: #f4b956; }
            .rule { stroke: #25314a; }
            text, .fuse-text, .speed tspan { fill: #eef2f8; }
            .sub, .meta, .note, .cmd, .t, .speed, .stats { fill: #9ba7bb; }
            .fuse-text { fill: #eef2f8; }
            .track { fill: #222d44; }
            .fill-slow { fill: #52607a; }
            .fill-fuse { fill: #efa73a; }
          }
        """;

    private sealed record Panel(string Key, string Title, string FuseCommand, string DotnetCommand);

    /// <summary>A panel drawn as a table: one row per repository, one column per measure, each cell already formatted.</summary>
    /// <param name="Rows">Each repository with its cells, and for each cell whether it shows the best value (a zero count), drawn in the accent color.</param>
    private sealed record Table(string Title, string Subtitle, string[] Columns, List<(string Repo, string[] Cells, bool[] Good)> Rows);

    private sealed record Row(Panel Panel, string Repo, string Detail, double Fuse, double Dotnet, CaseStats FuseStats, CaseStats DotnetStats)
    {
        public double Speedup => Dotnet / Fuse;
    }

    private static readonly JsonSerializerOptions CamelCase = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static readonly Panel Check = new("check", "Check an edit", "fuse check", "dotnet build");
    private static readonly Panel Test = new("test", "Run the affected tests", "fuse test", "dotnet test");
    private static readonly Panel[] Panels = [Check, Test];

    public static string Render(string fuseRoot)
    {
        var rows = ReadRows(Path.Combine(fuseRoot, "evals", "results"));
        var body = new StringBuilder();
        AppendHeader(body);
        var y = HeaderHeight + PanelSpacing;
        var drawn = 0;
        foreach (var panel in Panels)
        {
            var panelRows = rows.Where(r => r.Panel == panel).ToList();
            if (panelRows.Count == 0)
                continue;

            if (drawn++ > 0)
            {
                y += PanelSpacing;
                body.Append(CultureInfo.InvariantCulture, $"""<line class="rule" x1="{PadX}" y1="{y}" x2="{Width - PadX}" y2="{y}"/>""").Append('\n');
                y += PanelSpacing;
            }

            body.Append(CultureInfo.InvariantCulture, $"""<text class="panel" x="{PadX}" y="{y + 22}">{Escape(panel.Title)}</text>""").Append('\n');
            body.Append(CultureInfo.InvariantCulture, $"""<text class="sub" x="{PadX}" y="{y + PanelSubtitleBaseline}"><tspan class="mono">{Escape(panel.FuseCommand)}</tspan> vs <tspan class="mono">{Escape(panel.DotnetCommand)}</tspan></text>""").Append('\n');

            var gridTop = y + PanelGridTop;
            for (var i = 0; i < panelRows.Count; i++)
            {
                // A last cell alone on its row is centered under the two above it.
                var alone = i == panelRows.Count - 1 && i % 2 == 0;
                var x = alone ? (Width - CellWidth) / 2 : PadX + (i % 2) * (CellWidth + ColumnGap);
                AppendCell(body, panelRows[i], x, gridTop + (i / 2) * RowPitch);
            }

            y = gridTop + ((panelRows.Count - 1) / 2) * RowPitch + CellHeight;
        }

        var tables = ReadTables(Path.Combine(fuseRoot, "evals", "results"));
        foreach (var table in tables)
        {
            if (drawn++ > 0)
            {
                y += PanelSpacing;
                body.Append(CultureInfo.InvariantCulture, $"""<line class="rule" x1="{PadX}" y1="{y}" x2="{Width - PadX}" y2="{y}"/>""").Append('\n');
                y += PanelSpacing;
            }

            y = AppendTable(body, table, y);
        }

        var noteY = y + NoteOffset;
        body.Append(CultureInfo.InvariantCulture, $"""<text class="note" x="{PadX}" y="{noteY}">Bars are medians over the eval cases: each dotnet bar is 100 percent, each Fuse bar its share of it.</text>""").Append('\n');
        body.Append(CultureInfo.InvariantCulture, $"""<text class="note" x="{PadX}" y="{noteY + 18}">Under them: fastest to slowest case, mean and P95. Threadripper PRO 5955WX (16c/32t, 128 GB, Linux).</text>""").Append('\n');
        body.Append(CultureInfo.InvariantCulture, $"""<text class="note" x="{PadX}" y="{noteY + 36}">{Escape(Provenance(Path.Combine(fuseRoot, "evals", "results")))} Every number and how it was measured: fuse.codes/docs/benchmarks</text>""").Append('\n');
        noteY += 36;
        var height = noteY + BottomMargin;

        return string.Create(CultureInfo.InvariantCulture, $"""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {Width} {height}" width="{Width}" height="{height}" role="img" aria-labelledby="t d">
            <title id="t">Fuse compared with dotnet build and dotnet test (fuse.codes)</title>
            <desc id="d">{Escape(Description(rows, tables))}</desc>
            <style>
            {Style}
            </style>
            <rect class="bg" x="0.5" y="0.5" width="{Width - 1}" height="{height - 1}" rx="12"/>
            {body}</svg>

            """);
    }

    /// <summary>The Fuse logo and name, what Fuse is, and its website and repository, above a rule.</summary>
    private static void AppendHeader(StringBuilder svg)
    {
        svg.Append(CultureInfo.InvariantCulture, $"""<g transform="translate({PadX},26) scale(1.25)">{Logo}</g>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<text class="brand" x="{PadX + 52}" y="48">Fuse</text>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<text class="tagline" x="{PadX + 52}" y="68">One warm .NET and frontend engine for your agents and your editor</text>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<a href="https://fuse.codes"><text class="site" x="{Width - PadX}" y="46" text-anchor="end">fuse.codes</text></a>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<a href="https://github.com/Litenova-Solutions/Fuse"><text class="repo-url" x="{Width - PadX}" y="66" text-anchor="end">github.com/Litenova-Solutions/Fuse</text></a>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<line class="accent-rule" x1="{PadX}" y1="{HeaderHeight}" x2="{Width - PadX}" y2="{HeaderHeight}"/>""").Append('\n');
    }

    /// <summary>The site's icon, site/assets/fuse-icon.svg (assets/logo/icon-rounded-small.svg), drawn in a 32 by 32 box.</summary>
    private const string Logo = """<rect width="32" height="32" rx="5.87" fill="#0F1B33"/><g transform="translate(4 4) scale(0.1)"><path fill="#F6F7FA" fill-rule="evenodd" d="M0 0H240V240H0ZM20 20V220H220V20Z"/><path fill="#F6F7FA" d="M40 44H200V64H40ZM40 88H155.2V108H40ZM40 132H110.4V152H40Z"/><path fill="#EFA73A" d="M40 176H68.8V196H40Z"/></g>""";

    /// <summary>
    ///     "Fuse 5.2.2, measured 2026-10-02.": the version of the build the newest correctness file records, and the date in
    ///     its name.
    /// </summary>
    private static string Provenance(string results)
    {
        var file = PinnedRepo.All
            .Select(r => Directory.Exists(results) ? Directory.GetFiles(results, $"correctness-{r.Name}-*.json").OrderBy(StampOf, StringComparer.Ordinal).LastOrDefault() : null)
            .OfType<string>()
            .OrderBy(StampOf, StringComparer.Ordinal)
            .LastOrDefault();
        if (file is null)
            return "";
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        var version = document.RootElement.TryGetProperty("fuseBuild", out var build) && build.GetString() is { Length: > 0 } buildText
            ? buildText.Split('/')[0]
            : "unknown";
        var stamp = StampOf(file);
        if (stamp.Length < 8)
            return $"Fuse {version}.";
        return $"Fuse {version}, measured {stamp[..4]}-{stamp[4..6]}-{stamp[6..8]}.";
    }

    private static string StampOf(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var match = ResultStamp().Match(name);
        if (match.Success)
            return match.Value;
        return name.Length >= 13 ? name[^13..] : name;
    }

    [GeneratedRegex(@"\d{8}-\d{4}", RegexOptions.CultureInvariant)]
    private static partial Regex ResultStamp();

    private static void AppendCell(StringBuilder svg, Row row, int x, int y)
    {
        var share = Math.Min(1, row.Fuse / row.Dotnet);
        var trackLeft = x + LabelWidth + LaneGap;
        var right = x + CellWidth;

        // A card behind the cell, like the site's surfaces.
        svg.Append(CultureInfo.InvariantCulture, $"""<rect class="card" x="{x - CardPad}" y="{y - CardTop}" width="{CellWidth + 2 * CardPad}" height="{CellHeight + CardTop}" rx="10"/>""").Append('\n');

        svg.Append(CultureInfo.InvariantCulture, $"""<text class="repo" x="{x}" y="{y}">{Escape(row.Repo)}</text>""").Append('\n');
        if (row.Detail.Length > 0)
            svg.Append(CultureInfo.InvariantCulture, $"""<text class="meta" x="{right}" y="{y}" text-anchor="end">{Escape(row.Detail)}</text>""").Append('\n');

        var fuseCenter = y + FirstLaneCenter;
        var dotnetCenter = fuseCenter + LaneSpacing;
        AppendLane(svg, row.Panel.FuseCommand, Seconds(row.Fuse), fuseCenter, x, trackLeft, right, share, fuse: true);
        AppendLane(svg, row.Panel.DotnetCommand, Seconds(row.Dotnet), dotnetCenter, x, trackLeft, right, 1, fuse: false);

        // The speedup is the ratio of the two medians, so it is computed from the results and not from the rounded times.
        var faster = row.Speedup >= 1;
        var text = Times(faster ? row.Speedup : 1 / row.Speedup);
        svg.Append(CultureInfo.InvariantCulture, $"""<text class="speed" x="{x}" y="{y + SpeedupBaseline}"><tspan>{text}</tspan> {(faster ? "faster" : "slower")} at the median</text>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<text class="stats" x="{x}" y="{y + StatsBaseline}">Fuse: {Spread(row.FuseStats)}</text>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<text class="stats" x="{x}" y="{y + StatsBaseline + StatsSpacing}">dotnet: {Spread(row.DotnetStats)}</text>""").Append('\n');
    }

    /// <summary>"0.05 to 13.1 s, mean 1.36 s, P95 9.73 s": the range, the mean and P95 of one command's cases.</summary>
    private static string Spread(CaseStats stats) =>
        $"{Number(stats.Fastest)} to {Seconds(stats.Slowest)}, mean {Seconds(stats.Mean)}, P95 {Seconds(stats.P95)}";

    private static void AppendLane(StringBuilder svg, string command, string time, int center, int x, int trackLeft, int right, double share, bool fuse)
    {
        var baseline = center + 4.5;
        var top = center - TrackHeight / 2;
        svg.Append(CultureInfo.InvariantCulture, $"""<text class="cmd mono{(fuse ? " fuse-text" : "")}" x="{x}" y="{baseline:0.#}">{Escape(command)}</text>""").Append('\n');
        if (fuse)
            svg.Append(CultureInfo.InvariantCulture, $"""<path class="track" d="{BarPath(trackLeft, top, TrackWidth)}"/>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<path class="{(fuse ? "fill-fuse" : "fill-slow")}" d="{BarPath(trackLeft, top, TrackWidth * share)}"/>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<text class="t{(fuse ? " fuse-text" : "")}" x="{right}" y="{baseline:0.#}" text-anchor="end">{time}</text>""").Append('\n');
    }

    /// <summary>A bar with a square left end at the baseline and a rounded right end, like the landing page's lanes.</summary>
    private static string BarPath(double x, double y, double width)
    {
        var r = Math.Min(TrackRadius, width / 2);
        return string.Create(CultureInfo.InvariantCulture, $"M{x:0.##},{y:0.##}h{width - r:0.##}a{r:0.##},{r:0.##} 0 0 1 {r:0.##},{r:0.##}v{TrackHeight - 2 * r:0.##}a{r:0.##},{r:0.##} 0 0 1 -{r:0.##},{r:0.##}h-{width - r:0.##}z");
    }

    private static List<Row> ReadRows(string results)
    {
        var rows = new List<Row>();
        foreach (var repo in PinnedRepo.All)
        {
            if (Latest(results, $"correctness-{repo.Name}-") is { } correctness)
            {
                var (name, detail) = SplitLabel(repo.CheckLabel);
                rows.Add(new Row(Check, name, detail, correctness.GetProperty("fuseMedianMs").GetDouble() / 1000, correctness.GetProperty("buildMedianSeconds").GetDouble(),
                    Stats(correctness, "fuseStats", "fuseMilliseconds", 1000), Stats(correctness, "dotnetStats", "buildSeconds", 1)));
            }

            if (Latest(results, $"selection-{repo.Name}-") is { } selection)
            {
                // The test panel gives every repository's size as its test count, taken from the result file it draws:
                // the tests in a full run at HEAD. The label's own size is only for a file that does not record it.
                var (name, detail) = SplitLabel(repo.TestLabel);
                if (selection.TryGetProperty("totalTests", out var total))
                    detail = string.Create(CultureInfo.InvariantCulture, $"{total.GetInt32():N0} tests");
                rows.Add(new Row(Test, name, detail, selection.GetProperty("fuseMedianSeconds").GetDouble(), selection.GetProperty("dotnetMedianSeconds").GetDouble(),
                    Stats(selection, "fuseStats", "fuseSeconds", 1), Stats(selection, "dotnetStats", "dotnetSeconds", 1)));
            }
        }

        return rows;
    }

    /// <summary>
    ///     The table panels, from the newest result files: warm check latency and engine memory from the latency files, and
    ///     accuracy from the correctness and selection files. A table with no repository to show is left out.
    /// </summary>
    private static List<Table> ReadTables(string results)
    {
        var ide = new List<(string Repo, string[] Cells, bool[] Good)>();
        var latency = new List<(string Repo, string[] Cells, bool[] Good)>();
        var memory = new List<(string Repo, string[] Cells, bool[] Good)>();
        var accuracy = new List<(string Repo, string[] Cells, bool[] Good)>();
        var navigation = new List<(string Repo, string[] Cells, bool[] Good)>();
        var swarm = new List<(string Repo, string[] Cells, bool[] Good)>();
        foreach (var repo in PinnedRepo.All)
        {
            var name = SplitLabel(repo.CheckLabel).Name;
            if (Latest(results, $"ide-{repo.Name}-") is { } ideFile)
            {
                var warmReady = Seconds(ideFile.GetProperty("warmCacheReadyMs").GetDouble() / 1000.0);
                var hover = Milliseconds(ideFile.GetProperty("hover").GetProperty("p50").GetDouble());
                var codeLens = Milliseconds(ideFile.GetProperty("codeLens").GetProperty("p50").GetDouble());
                var wsSym = Milliseconds(ideFile.GetProperty("workspaceSymbol").GetProperty("p50").GetDouble());
                var idleRss = Megabytes(ideFile, "engineIdleWorkingSetMb");
                ide.Add((name,
                [
                    warmReady,
                    $"{hover} / {codeLens}",
                    wsSym,
                    idleRss,
                ], [false, false, false, false]));
            }

            if (Latest(results, $"latency-{repo.Name}-") is { } file)
            {
                latency.Add((name,
                [
                    Pair(file, "bodyEdit"),
                    Pair(file, "signatureEdit"),
                    Milliseconds(file.GetProperty("warmUnchanged").GetProperty("p50").GetDouble()),
                ], [false, false, false]));
                memory.Add((name,
                [
                    Megabytes(file, "engineWorkingSetMb"),
                    Megabytes(file, "enginePeakWorkingSetMb"),
                    Megabytes(file, "engineIdleWorkingSetMb"),
                ], [false, false, false]));
            }

            if (Latest(results, $"correctness-{repo.Name}-") is { } correctness)
            {
                var cases = correctness.GetProperty("cases").GetInt32();
                var falseGreen = correctness.GetProperty("falseGreen").GetInt32();
                var falseRed = correctness.GetProperty("falseRedCases").GetInt32();
                if (Latest(results, $"selection-{repo.Name}-") is { } selection)
                {
                    var missed = selection.GetProperty("missedCases").GetInt32();
                    var withFailures = selection.GetProperty("withFailures").GetInt32();
                    accuracy.Add((name,
                    [
                        $"{falseGreen} of {cases} edits",
                        $"{falseRed} of {cases} edits",
                        $"{missed} of {withFailures} changes",
                    ], [falseGreen == 0, falseRed == 0, missed == 0]));
                }
                else
                {
                    accuracy.Add((name,
                    [
                        $"{falseGreen} of {cases} edits",
                        $"{falseRed} of {cases} edits",
                        "n/a",
                    ], [falseGreen == 0, falseRed == 0, false]));
                }
            }

            if (Latest(results, $"refactor-{repo.Name}-") is { } refactorFile
                && refactorFile.TryGetProperty("outline", out var outlineProp)
                && outlineProp.TryGetProperty("types", out var typesProp)
                && typesProp.TryGetProperty("wallLatency", out var typesLat)
                && typesProp.TryGetProperty("compressionRatio", out var typesRatio)
                && refactorFile.TryGetProperty("refs", out var refsProp)
                && refsProp.TryGetProperty("wallLatency", out var refsLat))
            {
                var findCell = refactorFile.TryGetProperty("find", out var findProp)
                    && findProp.ValueKind == JsonValueKind.Object
                    && findProp.TryGetProperty("cSharpWallLatency", out var findLat)
                    ? Milliseconds(findLat.GetProperty("p50").GetDouble())
                    : "n/a";
                navigation.Add((name,
                [
                    findCell,
                    $"{Milliseconds(typesLat.GetProperty("p50").GetDouble())} ({Times(typesRatio.GetDouble())})",
                    Milliseconds(refsLat.GetProperty("p50").GetDouble()),
                ], [false, false, false]));
            }

            if (Latest(results, $"swarm-{repo.Name}-") is { } swarmFile
                && swarmFile.TryGetProperty("worktrees", out var worktrees)
                && swarmFile.TryGetProperty("checkBrief", out var checkBrief)
                && swarmFile.TryGetProperty("batch", out var batch)
                && worktrees.TryGetProperty("zeroRestoreEditCheck", out var zeroRestore)
                && zeroRestore.TryGetProperty("p50", out var zeroRestoreP50)
                && checkBrief.TryGetProperty("latency", out var briefLatency)
                && briefLatency.TryGetProperty("p50", out var briefP50)
                && batch.TryGetProperty("totalMs", out var batchMs)
                && worktrees.TryGetProperty("multiWorktreeWorkingSetMb", out var multiMb))
            {
                var wtCount = worktrees.TryGetProperty("secondaryWorktrees", out var secWt) ? secWt.GetInt32() + 1 : 16;
                swarm.Add((name,
                [
                    Milliseconds(zeroRestoreP50.GetDouble()),
                    Milliseconds(briefP50.GetDouble()),
                    $"{Whole(batchMs.GetDouble())} ms / {Whole(multiMb.GetDouble())} MB ({wtCount}w)",
                ], [false, false, false]));
            }
        }

        var tables = new List<Table>();
        if (ide.Count > 0)
            tables.Add(new Table("IDE language server (fuse lsp)", "Warm-cache restart, hover / CodeLens P50, workspace/symbol P50, and idle shared-engine RAM", ["Warm restart", "Hover / CodeLens", "Workspace symbol", "Idle RAM"], ide));
        if (latency.Count > 0)
            tables.Add(new Table("Check on a warm engine", "fuse check, P50 / P95 over the edits of each kind", ["Body edit", "Signature edit", "Nothing changed, P50"], latency));
        if (accuracy.Count > 0)
            tables.Add(new Table("Accuracy against the real build and test run", "Counted against dotnet build and dotnet test on the same edits", ["Build failed, Fuse passed", "Error the build contradicts", "Failing test not run"], accuracy));
        if (navigation.Count > 0)
            tables.Add(new Table("Code intelligence and navigation", "Warm fuse find, fuse outline --types (with byte compression), and fuse refs", ["fuse find P50", "outline --types", "fuse refs P50"], navigation));
        if (memory.Count > 0)
            tables.Add(new Table("Engine memory", "Working set of the engine process", ["After the checks", "Peak", "Idle"], memory));
        if (swarm.Count > 0)
            tables.Add(new Table("Swarm hypervisor and CLI", "Zero-restore worktree check, brief check, and 20-request batch / multi-worktree RAM", ["Zero-restore P50", "Brief check P50", "Batch / Worktree RAM"], swarm));
        return tables;
    }

    /// <summary>Draws a table panel from <paramref name="y"/>, its top, and returns where it ends.</summary>
    private static int AppendTable(StringBuilder svg, Table table, int y)
    {
        const int repoWidth = 150;
        var columnWidth = (Width - 2 * PadX - repoWidth) / table.Columns.Length;
        svg.Append(CultureInfo.InvariantCulture, $"""<text class="panel" x="{PadX}" y="{y + 22}">{Escape(table.Title)}</text>""").Append('\n');
        svg.Append(CultureInfo.InvariantCulture, $"""<text class="sub" x="{PadX}" y="{y + PanelSubtitleBaseline}">{Escape(table.Subtitle)}</text>""").Append('\n');

        var header = y + TableHeaderBaseline;
        var bottom = header + table.Rows.Count * TableRowPitch + TableBottom;
        svg.Append(CultureInfo.InvariantCulture, $"""<rect class="card" x="{PadX - CardPad}" y="{header - CardTop + 6}" width="{Width - 2 * PadX + 2 * CardPad}" height="{bottom - header + CardTop - 6}" rx="10"/>""").Append('\n');
        for (var c = 0; c < table.Columns.Length; c++)
            svg.Append(CultureInfo.InvariantCulture, $"""<text class="th" x="{PadX + repoWidth + (c + 1) * columnWidth}" y="{header}" text-anchor="end">{Escape(table.Columns[c])}</text>""").Append('\n');

        for (var r = 0; r < table.Rows.Count; r++)
        {
            var (repo, cells, good) = table.Rows[r];
            var baseline = header + (r + 1) * TableRowPitch;
            svg.Append(CultureInfo.InvariantCulture, $"""<line class="row-rule" x1="{PadX}" y1="{baseline - 19}" x2="{Width - PadX}" y2="{baseline - 19}"/>""").Append('\n');
            svg.Append(CultureInfo.InvariantCulture, $"""<text class="repo" x="{PadX}" y="{baseline}">{Escape(repo)}</text>""").Append('\n');
            for (var c = 0; c < cells.Length; c++)
                svg.Append(CultureInfo.InvariantCulture, $"""<text class="td{(good[c] ? " good" : "")}" x="{PadX + repoWidth + (c + 1) * columnWidth}" y="{baseline}" text-anchor="end">{Escape(cells[c])}</text>""").Append('\n');
        }

        return bottom;
    }

    /// <summary>"355 / 467 ms": a latency kind's P50 and P95.</summary>
    private static string Pair(JsonElement file, string kind)
    {
        var stats = file.GetProperty(kind);
        return $"{Whole(stats.GetProperty("p50").GetDouble())} / {Milliseconds(stats.GetProperty("p95").GetDouble())}";
    }

    private static string Milliseconds(double value) => Whole(value) + " ms";

    private static string Megabytes(JsonElement file, string field) => Whole(file.GetProperty(field).GetDouble()) + " MB";

    /// <summary>A whole number rounded half up, with thousands separators.</summary>
    private static string Whole(double value) =>
        Math.Round((decimal)value, 0, MidpointRounding.AwayFromZero).ToString("N0", CultureInfo.InvariantCulture);

    /// <summary>
    ///     The spread of one command's times: the result file's <paramref name="field"/>, or for a file written before it
    ///     had one, the same statistics computed from each case's <paramref name="perCase"/> divided by
    ///     <paramref name="divisor"/>.
    /// </summary>
    private static CaseStats Stats(JsonElement result, string field, string perCase, double divisor)
    {
        if (result.TryGetProperty(field, out var stats))
            return stats.Deserialize<CaseStats>(CamelCase)!;
        return CaseStats.Of(result.GetProperty("details").EnumerateArray().Select(c => c.GetProperty(perCase).GetDouble() / divisor));
    }

    /// <summary>A label is the repository's name, then a comma and a space, then its size ("NodaTime, 15 projects").</summary>
    private static (string Name, string Detail) SplitLabel(string label)
    {
        var comma = label.LastIndexOf(", ", StringComparison.Ordinal);
        return comma < 0 ? (label, "") : (label[..comma], label[(comma + 2)..]);
    }

    /// <summary>Seconds rounded half up: two decimals below 10 s and one decimal from 10 s.</summary>
    private static string Number(double value)
    {
        var rounded = Math.Round((decimal)value, 2, MidpointRounding.AwayFromZero);
        return rounded < 10
            ? rounded.ToString("0.00", CultureInfo.InvariantCulture)
            : Math.Round((decimal)value, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture);
    }

    private static string Seconds(double value) => Number(value) + " s";

    private static string Times(double value) =>
        Math.Round((decimal)value, 1, MidpointRounding.AwayFromZero).ToString("0.0", CultureInfo.InvariantCulture) + "x";

    /// <summary>The chart's text for a reader who cannot see it: every time and every speedup, in words.</summary>
    private static string Description(IReadOnlyList<Row> rows, IReadOnlyList<Table> tables)
    {
        var sentences = new List<string>();
        foreach (var panel in Panels)
        {
            var cells = rows.Where(r => r.Panel == panel).Select(r =>
            {
                var faster = r.Speedup >= 1;
                var times = Times(faster ? r.Speedup : 1 / r.Speedup);
                var name = r.Detail.Length > 0 ? $"{r.Repo} ({r.Detail})" : r.Repo;
                return $"{name}: {Words(r.Fuse)} with Fuse, {Words(r.Dotnet)} with dotnet, {times} {(faster ? "faster" : "slower")} at the median; Fuse {Spread(r.FuseStats)}; dotnet {Spread(r.DotnetStats)}";
            }).ToList();
            if (cells.Count > 0)
                sentences.Add($"{panel.Title}, {panel.FuseCommand} against {panel.DotnetCommand}. {string.Join("; ", cells)}.");
        }

        foreach (var table in tables)
        {
            var cells = table.Rows.Select(r => $"{r.Repo}: " + string.Join(", ", r.Cells.Select((cell, c) => $"{table.Columns[c]} {cell}")));
            sentences.Add($"{table.Title}, {table.Subtitle}. {string.Join("; ", cells)}.");
        }

        sentences.Insert(0, "Fuse, one warm .NET and frontend engine for your agents and your editor (fuse.codes, github.com/Litenova-Solutions/Fuse).");
        sentences.Add("Median times over the eval cases, each with the range from the fastest to the slowest case, the mean and P95, on an AMD Ryzen Threadripper PRO 5955WX Linux workstation (125 GiB RAM).");
        return string.Join(' ', sentences);
    }

    private static string Words(double value) => Number(value) + " seconds";

    private static string Escape(string text) => SecurityElement.Escape(text) ?? "";

    private static JsonElement? Latest(string directory, string prefix)
    {
        var file = Directory.Exists(directory)
            ? Directory.GetFiles(directory, prefix + "*.json").OrderBy(f => f, StringComparer.Ordinal).LastOrDefault()
            : null;
        if (file is null)
            return null;
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        return document.RootElement.Clone();
    }
}
