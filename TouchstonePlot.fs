/// Plotly.NET charts for Touchstone network-parameter data.
module TouchstoneReader.TouchstonePlot

open System
open System.Numerics
open System.Runtime.CompilerServices
open System.Text
open Plotly.NET
open Plotly.NET.LayoutObjects
// For DynObj: two of the gate label's properties have no typed equivalent —
// see gateLabel below.
open DynamicObj
open TouchstoneReader.Touchstone
open TouchstoneReader.LimitTest
open TouchstoneReader.PortMap
open TouchstoneReader.Ild

let private toDb (c: Complex) = 20.0 * log10 c.Magnitude
let private toDeg (c: Complex) = c.Phase * 180.0 / Math.PI

/// Points per trace above which lttb kicks in. Comfortably more than any
/// chart's pixel width, so the reduction is invisible at normal zoom levels.
let private maxPointsPerTrace = 1500

/// Fixed per-file palette, assigned explicitly per trace instead of leaving
/// color to Plotly's default per-trace-index cycling — that cycle runs
/// across *all* traces in a subplot grid, not per file, so the same file
/// previously came out a different color in every subplot. Also reused as
/// the web UI's file-list swatch, so what's plotted always matches what's
/// shown there. On-screen this is the only thing distinguishing files (all
/// lines stay solid); the monochrome/print export additionally assigns each
/// file its own dash pattern client-side (interop.js), since color alone
/// can't survive being flattened to black there.
///
/// Colors are the DIN 47100 core-color code (wire colors 1-8, in order:
/// White, Brown, Green, Yellow, Grey, Pink, Blue, Red - the standard
/// sequence used for telecom/control-cable cores), doubled into a
/// lighter "twin" tier (indices 8-15, same order) so up to 16 files stay
/// distinguishable instead of repeating a color. "White" is rendered as a
/// muted cream rather than true white/pale grey, which would be invisible
/// against the chart background.
let private filePalette =
    [| "#c9b37c"
       "#8b5a2b"
       "#3a9950"
       "#e0b400"
       "#8a8a8a"
       "#e0729e"
       "#3f7fd1"
       "#d94141"
       "#ded0a6"
       "#c08a52"
       "#7fcf8f"
       "#f2d34d"
       "#c4c4c4"
       "#f0a8c4"
       "#8fb8ea"
       "#f08a8a" |]

/// Each currently-loaded file's position in the load order (files are kept
/// sorted by natural filename order - see State.fs's naturalCompare), used
/// to assign colors sequentially instead of by a hash of the filename: the
/// alphanumerically-first file always gets the first palette color, the
/// second file the second, and so on. Refreshed on every call to
/// State.okFiles, which both the chart-building code and the web UI's
/// file list read for their (respectively) trace and swatch colors - so
/// both always agree on the current assignment. Colors are NOT stable per
/// file identity under this scheme: removing an earlier file shifts every
/// later file's color, which is the accepted trade-off for a
/// load-order-based palette.
let mutable private fileOrder: Map<string, int> = Map.empty

/// Records the current file load order so `fileColor` can look up each
/// file's position in it. Called from State.okFiles.
let setFileOrder (labels: string list) =
    fileOrder <- labels |> List.mapi (fun i label -> label, i) |> Map.ofList

/// Per-file color from its load-order position (see `setFileOrder`). Falls
/// back to a hash of the name for a label not currently registered (e.g.
/// called before any file has been loaded, or for a file no longer in the
/// loaded set). Also used by the web UI for each file's color swatch.
let fileColor (label: string) =
    let n = filePalette.Length

    match fileOrder.TryFind label with
    | Some idx -> filePalette.[idx % n]
    | None -> filePalette.[((hash label % n) + n) % n]

/// A line trace, colored per-file when `label` is a real filename (multi-file
/// web overlays); left to Plotly's own default per-trace-index coloring when
/// `label = ""` (single-file CLI charts, which need each Sij distinguished
/// from the others, not each file — there's only one file).
let private styledLine (label: string) (name: string) (xs: float[]) (ys: float[]) =
    if label = "" then
        Chart.Line(x = xs, y = ys, Name = name)
    else
        Chart.Line(x = xs, y = ys, Name = name, LineColor = Color.fromString (fileColor label))

/// Largest-Triangle-Three-Buckets downsampling: reduces a series to
/// `threshold` points while preferentially keeping visually significant ones
/// (peaks, dips, notches), unlike naive every-Nth-point decimation which can
/// hide a narrow resonance or filter notch entirely. No-op below threshold.
let private lttb (threshold: int) (points: (float * float)[]) =
    let n = points.Length

    if threshold >= n || threshold <= 2 then
        points
    else
        let sampled = ResizeArray<float * float>(threshold)
        sampled.Add points.[0]
        let every = float (n - 2) / float (threshold - 2)
        let mutable a = 0

        for i in 0 .. threshold - 3 do
            let avgRangeStart = int (floor ((float i + 1.0) * every)) + 1
            let avgRangeEnd = min (int (floor ((float i + 2.0) * every)) + 1) n |> max (avgRangeStart + 1)

            let mutable avgX = 0.0
            let mutable avgY = 0.0

            for k in avgRangeStart .. avgRangeEnd - 1 do
                let (x, y) = points.[k]
                avgX <- avgX + x
                avgY <- avgY + y

            avgX <- avgX / float (avgRangeEnd - avgRangeStart)
            avgY <- avgY / float (avgRangeEnd - avgRangeStart)

            let rangeStart = int (floor ((float i + 0.0) * every)) + 1
            let rangeEnd = int (floor ((float i + 1.0) * every)) + 1
            let (ax, ay) = points.[a]
            let mutable maxArea = -1.0
            let mutable nextA = rangeStart

            for k in rangeStart .. rangeEnd - 1 do
                let (px, py) = points.[k]
                let area = abs ((ax - avgX) * (py - ay) - (ax - px) * (avgY - ay)) * 0.5

                if area > maxArea then
                    maxArea <- area
                    nextA <- k

            sampled.Add points.[nextA]
            a <- nextA

        sampled.Add points.[n - 1]
        sampled.ToArray()

/// A rendered chart plus a thunk producing a CSV rendition of the same
/// (non-downsampled) data, for the web app's per-chart CSV download button.
/// `Csv` is a function rather than an already-built string because building
/// it (a full string per point, unlike the chart itself which is capped at
/// maxPointsPerTrace) is real, avoidable work — under WASM this was showing
/// up as multiple extra seconds per render for large real-world sweeps, paid
/// on every render even though the button is clicked rarely. The
/// single-file/CLI chart functions don't need any of this — only the web
/// app's multi-file `*Multi` functions return it.
type ChartResult =
    { Chart: GenericChart
      Csv: unit -> string }

/// CSV with each series as its own "label"/"label" x/y column pair —
/// ragged (shorter series get blank cells) rather than interpolated onto a
/// shared grid, since files can have different frequency points and
/// interpolating would silently alter the real measured values.
let private toCsv (xLabel: string) (yLabel: string) (series: (string * float[] * float[]) list) =
    // One StringBuilder instead of a list of cell strings per row joined
    // twice over: the output is the same text byte for byte, but an
    // 11,000-point overlay of several files used to allocate a list and two
    // concatenations for every one of its rows, and this runs on the click
    // under the WASM interpreter.
    let columns = List.toArray series
    let maxLen = columns |> Array.fold (fun acc (_, xs, _) -> max acc xs.Length) 0
    let sb = StringBuilder()

    columns
    |> Array.iteri (fun c (label, _, _) ->
        if c > 0 then sb.Append(',') |> ignore
        sb.Append((sprintf "\"%s %s\"" label xLabel).Trim()).Append(',') |> ignore
        sb.Append((sprintf "\"%s %s\"" label yLabel).Trim()) |> ignore)

    sb.Append('\n') |> ignore

    for r in 0 .. maxLen - 1 do
        if r > 0 then sb.Append('\n') |> ignore

        columns
        |> Array.iteri (fun c (_, xs, ys) ->
            if c > 0 then sb.Append(',') |> ignore
            if r < xs.Length then sb.Append(string xs.[r]).Append(',').Append(string ys.[r]) |> ignore
            else sb.Append(',') |> ignore)

    sb.ToString()

/// Fixed colors for the global min/max reference lines — deliberately
/// outside `filePalette` so they never coincide with a data trace's own
/// color and always read as reference lines, not data. Violet is the one
/// hue region the DIN 47100 palette doesn't touch, which buys a lot of
/// room: both sit at least ΔE 42 (CIE76) from every file color and from
/// the TDR gate lines below, and ΔE 34 from each other. The amber/red pair
/// they replace was picked against the old 8-color palette and had since
/// drifted to ΔE 7 from its "Rot" entry — close enough on screen to read
/// as just another file's curve rather than a reference line.
let private minColor = "#6f42c1"
let private maxColor = "#b5179e"

/// The global minimum and maximum across several (xs, ys) series in one
/// subplot/chart, as a horizontal dashed line spanning the data's x-range
/// plus a value label sitting at the y-axis — instead of one marker per
/// file, which got noisy fast with several files loaded and didn't scale to
/// "what's the worst case across everything I've loaded".
let private extremumMarkers (xref: string) (yref: string) (unit: string) (series: (string * float[] * float[]) list) =
    // Straight loops over the series' own arrays, with the same comparisons
    // List.min/List.max make, rather than flattening every point of every
    // file into a list of tuples and mapping it twice more: on an overlay of
    // ten 16,000-point TDR traces that was ~500,000 list cells per redraw,
    // and the gate drag redraws TDR on every move.
    let mutable any = false
    let mutable xMin, xMax, yMin, yMax = 0.0, 0.0, 0.0, 0.0

    for (_, xs, ys) in series do
        for k in 0 .. ys.Length - 1 do
            let x, y = xs.[k], ys.[k]

            if not any then
                any <- true
                xMin <- x
                xMax <- x
                yMin <- y
                yMax <- y
            else
                if x < xMin then xMin <- x
                if x > xMax then xMax <- x
                if y < yMin then yMin <- y
                if y > yMax then yMax <- y

    if not any then
        [], []
    else
        // Immutable copies: the closures below can't capture the mutables.
        let xMin, xMax, yMin, yMax = xMin, xMax, yMin, yMax

        let line (color: string) (y: float) =
            Shape.init (
                ShapeType = StyleParam.ShapeType.Line,
                X0 = xMin,
                X1 = xMax,
                Y0 = y,
                Y1 = y,
                Xref = xref,
                Yref = yref,
                Line = Line.init (Color = Color.fromString color, Dash = StyleParam.DrawingStyle.Dash, Width = 1.0)
            )

        let label (color: string) (kind: string) (y: float) =
            Annotation.init (
                X = xMin,
                Y = y,
                XRef = xref,
                YRef = yref,
                XAnchor = StyleParam.XAnchorPosition.Right,
                Text = sprintf "%s: %.3g%s" kind y unit,
                ShowArrow = false,
                Font = Font.init (Size = 10.0, Color = Color.fromString color)
            )

        [ line minColor yMin; line maxColor yMax ], [ label minColor "Min" yMin; label maxColor "Max" yMax ]

/// One line trace for Sij (or Yij/Zij/...) of one file, `toY` picking the
/// scalar to plot from each complex value. `label` (e.g. a filename) is
/// prepended to the trace name when overlaying multiple files; pass "" for none.
/// A line trace from an already-extracted (x, y) series: lttb-downsample,
/// then hand the result to styledLine. Keeping this separate from the
/// extraction is what lets the *ChartMulti functions - which need the
/// full-resolution series anyway, for CSV export and the min/max markers -
/// draw from the series they already have instead of computing it a second
/// time. Group delay is the case that motivated it (a whole unwrap +
/// derivative + optional Savitzky-Golay pass per call, ~1.4 ms per series
/// on an 11,000-point file natively, doubled across every file and every
/// selected parameter on every redraw), but the parameter, VSWR and Smith
/// charts were all paying the same duplication.
let private traceOfSeries (label: string) (name: string) (xs: float[]) (ys: float[]) =
    let points = Array.zip xs ys |> lttb maxPointsPerTrace
    styledLine label name (points |> Array.map fst) (points |> Array.map snd)

/// Frequency (GHz) and the scalar `toY` picks out, for one Sij of one file,
/// at full resolution.
let private paramSeries (toY: Complex -> float) (i: int) (j: int) (data: TouchstoneFile) =
    data.Frequencies |> Array.map (fun f -> f / 1e9), entry data i j |> Array.map toY

/// Trace name for one Sij (or Yij/Zij/...): the file's own parameter letter,
/// prefixed with the file label when several files are overlaid. Note this
/// is deliberately *not* the naming the CSV/extrema series lists use - those
/// spell the parameter "S" unconditionally. Both spellings are kept as they
/// were; unifying them would change existing exports.
let private paramTraceName (label: string) (i: int) (j: int) (data: TouchstoneFile) =
    let name = sprintf "%A%s" data.Option.Parameter (indexPair (i, j))
    if label = "" then name else sprintf "%s %s" label name

let private oneParamTrace (label: string) (toY: Complex -> float) (i: int) (j: int) (data: TouchstoneFile) =
    let freqGHz, ys = paramSeries toY i j data
    traceOfSeries label (paramTraceName label i j data) freqGHz ys

/// Line traces for every Sij (or Yij/Zij/...) of one file.
let private paramTraces (label: string) (toY: Complex -> float) (data: TouchstoneFile) =
    [ for i in 1 .. data.Ports do
        for j in 1 .. data.Ports -> oneParamTrace label toY i j data ]

/// One overlaid chart: magnitude (dB) of every parameter vs frequency (GHz).
let magnitudeChart (data: TouchstoneFile) =
    paramTraces "" toDb data
    |> Chart.combine
    |> Chart.withTitle (sprintf "%A magnitude (dB)" data.Option.Parameter)
    |> Chart.withXAxisStyle "Frequency (GHz)"
    |> Chart.withYAxisStyle "Magnitude (dB)"

/// One overlaid chart: phase (deg) of every parameter vs frequency (GHz).
let phaseChart (data: TouchstoneFile) =
    paramTraces "" toDeg data
    |> Chart.combine
    |> Chart.withTitle (sprintf "%A phase (deg)" data.Option.Parameter)
    |> Chart.withXAxisStyle "Frequency (GHz)"
    |> Chart.withYAxisStyle "Phase (deg)"

/// Magnitude (dB) of every parameter vs frequency (GHz), overlaid across
/// several labeled files (e.g. filenames) for comparison.
let magnitudeChartMulti (files: (string * TouchstoneFile) list) =
    files
    |> List.collect (fun (label, data) -> paramTraces label toDb data)
    |> Chart.combine
    |> Chart.withTitle "Magnitude (dB)"
    |> Chart.withXAxisStyle "Frequency (GHz)"
    |> Chart.withYAxisStyle "Magnitude (dB)"

/// Phase (deg) of every parameter vs frequency (GHz), overlaid across several
/// labeled files (e.g. filenames) for comparison.
let phaseChartMulti (files: (string * TouchstoneFile) list) =
    files
    |> List.collect (fun (label, data) -> paramTraces label toDeg data)
    |> Chart.combine
    |> Chart.withTitle "Phase (deg)"
    |> Chart.withXAxisStyle "Frequency (GHz)"
    |> Chart.withYAxisStyle "Phase (deg)"

/// Grid of small-multiple magnitude (dB) charts, one per Sij (or Yij/Zij/...).
let magnitudeGrid (data: TouchstoneFile) =
    let freqGHz = data.Frequencies |> Array.map (fun f -> f / 1e9)
    let n = data.Ports

    // indexPair, not "%d%d": a 12-port file would otherwise label S1,11 as
    // "S111", which reads equally well as S11,1.
    let name (i, j) = sprintf "%A%s" data.Option.Parameter (indexPair (i, j))

    let cells =
        [ for i in 1 .. n do
            for j in 1 .. n ->
                let ys = entry data i j |> Array.map toDb

                Chart.Line(x = freqGHz, y = ys, Name = name (i, j))
                |> Chart.withXAxisStyle "Frequency (GHz)"
                |> Chart.withYAxisStyle "dB" ]

    // The cell label goes in SubPlotTitles rather than a per-cell
    // Chart.withTitle: Chart.Grid collapses those into one shared title with
    // only the last one surviving, so before Plotly.NET 5.0 every cell of this
    // grid was labelled after whichever parameter happened to come last.
    cells
    |> Chart.Grid(
        n,
        n,
        SubPlotTitles =
            [ for i in 1 .. n do
                for j in 1 .. n -> name (i, j) ]
    )
    |> Chart.withTitle "Magnitude (dB)"
    |> Chart.withSize (350 * n, 300 * n)

/// The parameters the magnitude and phase grids offer, and the order they
/// are drawn in, for a file with `ports` ports under `layout`: every Sij of
/// the matrix, grouped reflection / through / NEXT / FEXT — see
/// PortMap.displayOrder. A 2-port file still gets exactly the conventional
/// VNA quad (S11, S21, S12, S22) this was hardcoded to before.
let magnitudeParamOrder layout (ports: int) = displayOrder layout ports

/// The limit mask and its violations. The mask has to stay legible on both
/// themes, and these charts keep whatever color they're given here — only
/// the axis gridlines get re-themed in interop.js. That's a narrow window:
/// contrast against white caps how light it can be, contrast against the
/// dark page floors how dark, and the first try (a dark teal, #1a535c) sat
/// at 1.8:1 on the dark page and was invisible there. This cyan clears 3:1
/// on both, and it's deliberately the same cyan as the TDR gate lines — a
/// consistent "a reference line you entered" color, and the two never share
/// a chart. The failure red stays outside filePalette (ΔE 21 to its nearest
/// file color) and is drawn as X markers, so shape carries it too.
let private limitLineColor = "#17a2b8"
let private limitFailColor = "#ff1744"

/// Cap on failure markers drawn per file and parameter. A violation across a
/// wide band easily covers thousands of points, and a few hundred markers
/// already say "this whole stretch is out". The verdict never depends on
/// this — only how many markers get drawn for it.
let private maxFailMarkers = 300

let private thinned (cap: int) (indices: int[]) =
    if indices.Length <= cap then
        indices
    else
        let step = float indices.Length / float cap
        Array.init cap (fun k -> indices.[int (float k * step)])

/// The mask: one dashed line per active row of the table. Named "" on
/// purpose, exactly like the Smith chart's grid lines — interop.js tells
/// *data* traces apart by their having a file label, so anything without one
/// is skipped by the legend dedupe, the hide and highlight layers and the
/// print restyle. A mask showing up in the file list as a pretend file would
/// be worse than one without a hover label.
let private limitTraces (segments: LimitSegment list) =
    polylines segments
    |> List.map (fun (_, xs, ys) ->
        Chart.Line(
            x = xs,
            y = ys,
            Name = "",
            LineColor = Color.fromString limitLineColor,
            // Thicker than a data curve (Plotly's default 2) on purpose, so
            // the mask reads as the boundary the curves are judged against
            // rather than as one more trace among them. Still under the 3 a
            // legend-hovered file gets, so highlighting stays the strongest
            // thing on the chart.
            LineWidth = 2.5,
            LineDash = StyleParam.DrawingStyle.Dash,
            ShowLegend = false
        ))

/// The points of one file's series that fall outside the mask, marked on top
/// of it. Taken from the full-resolution evaluation, not from the lttb-reduced
/// curve: a narrow violation is precisely the kind of feature downsampling
/// drops, and a failure vanishing because the plot was thinned would be the
/// worst failure mode this feature could have.
///
/// Named exactly like the curve it belongs to, and kept out of the legend.
/// The name is what ties it to its file for every client-side layer in
/// interop.js — hiding a file takes its failure markers with it, and so does
/// dimming it on legend hover. The mask itself is the opposite case: it
/// belongs to no file, so it stays nameless like the Smith grid lines.
let private limitFailTrace (segments: LimitSegment list) (name: string) (xs: float[]) (ys: float[]) =
    let outcome = evaluate segments xs ys

    if Array.isEmpty outcome.FailingIndices then
        None
    else
        let idx = thinned maxFailMarkers outcome.FailingIndices

        Some(
            Chart.Point(
                x = (idx |> Array.map (fun k -> xs.[k])),
                y = (idx |> Array.map (fun k -> ys.[k])),
                Name = name,
                MarkerColor = Color.fromString limitFailColor,
                MarkerSymbol = StyleParam.MarkerSymbol.X,
                ShowLegend = false
            )
        )

/// Grid of subplots, one per selected (i,j) parameter (e.g. `[ (1,1); (2,1) ]`
/// for S11+S21), laid out left-to-right top-to-bottom: up to 2 columns for
/// the classic quad or fewer, 3 columns beyond that. Each subplot overlays
/// every loaded file that actually has that parameter (`toY` picks the scalar
/// plotted), so a 2-port file loaded next to a 4-port one contributes to the
/// S11/S21 subplots and simply isn't in the S42 one. When `showExtrema` is
/// set, each subplot is annotated with the global min/max across all its
/// overlaid files. At most PortMap.subplotCap subplots are drawn — beyond
/// that the cells stop being readable, and the UI says how many it left out.
/// Returns None if nothing selected is present in any loaded file.
let private quadMulti
    (title: string)
    (unit: string)
    (toY: Complex -> float)
    (showExtrema: bool)
    (limitsFor: (int * int) -> LimitSegment list)
    (selected: (int * int) list)
    (files: (string * TouchstoneFile) list)
    =
    // Which files can contribute to a given parameter. The selection is
    // global across loaded files while the port counts need not be, so this
    // is per parameter rather than a single filtered file list.
    let filesWith (i, j) =
        files |> List.filter (fun (_, data) -> max i j <= data.Ports)

    // Nothing selected, or nothing loaded that has any of it: either way
    // there is no subplot to build. The empty-trace chart that came out of
    // here before was enough to wedge the whole app - it threw on the way to
    // a figure, and the render pass had no way to recover (see
    // OnAfterRenderAsync in Main.fs). Every other *ChartMulti already bails
    // out when its own filtered list is empty; this one didn't, which is what
    // a 4-port file walked straight into.
    let available =
        selected
        |> List.filter (fun p -> not (filesWith p).IsEmpty)
        |> List.truncate subplotCap

    if available.IsEmpty then
        None
    else
        let subplot idx (i, j) =
            // Extracted once per file and used for both the trace and the
            // CSV/extrema series - see traceOfSeries.
            let extracted =
                filesWith (i, j)
                |> List.map (fun (label, data) ->
                    let freqGHz, ys = paramSeries toY i j data
                    label, data, freqGHz, ys)

            let series =
                extracted
                |> List.map (fun (label, _, freqGHz, ys) -> (sprintf "%s %s" label (paramName (i, j))).Trim(), freqGHz, ys)

            let limits = limitsFor (i, j)

            let chart =
                // Mask first so it sits behind the curves, failure markers
                // last so they sit on top of whichever curve they belong to.
                limitTraces limits
                @ (extracted
                   |> List.map (fun (label, data, freqGHz, ys) ->
                       traceOfSeries label (paramTraceName label i j data) freqGHz ys))
                @ (extracted
                   |> List.choose (fun (label, data, freqGHz, ys) ->
                       limitFailTrace limits (paramTraceName label i j data) freqGHz ys))
                |> Chart.combine
                |> Chart.withXAxisStyle "Frequency (GHz)"
                // Just the unit: the parameter is the subplot's own title (see
                // SubPlotTitles below) and the quantity is the chart title, so
                // repeating either here would only cost plot width - which
                // matters at three columns.
                |> Chart.withYAxisStyle unit

            let shapes, annotations =
                if showExtrema then
                    let xref = if idx = 0 then "x" else sprintf "x%d" (idx + 1)
                    let yref = if idx = 0 then "y" else sprintf "y%d" (idx + 1)
                    extremumMarkers xref yref unit series
                else
                    [], []

            chart, shapes, annotations, series

        // Two columns keeps the conventional VNA quad (and anything smaller)
        // exactly as it was; past four parameters a 2-column grid grows into
        // a tall strip, so it widens to three.
        let cols = if available.Length <= 4 then min 2 available.Length else 3
        let rows = (available.Length + cols - 1) / cols

        let results = available |> List.mapi subplot
        let shapes = results |> List.collect (fun (_, s, _, _) -> s)
        let annotations = results |> List.collect (fun (_, _, a, _) -> a)
        let allSeries = results |> List.collect (fun (_, _, _, s) -> s)

        let chart =
            results
            |> List.map (fun (c, _, _, _) -> c)
            // One title per cell, in the same order the subplots were built.
            // Before Plotly.NET 5.0 this wasn't possible - Chart.Grid collapsed
            // every per-subplot Chart.withTitle into one shared title, only the
            // last one surviving - so the parameter name had to live on the Y
            // axis instead. Plotly renders these as paper-coordinate
            // annotations above each cell, which is why the extrema
            // annotations below must be appended rather than replace them:
            // Chart.withAnnotations appends by default, and passing
            // Append = false here would silently wipe every cell's title.
            |> Chart.Grid(rows, cols, SubPlotTitles = (available |> List.map paramName))
            |> Chart.withTitle title
            // Never smaller than the full 2x2 quad's footprint, so toggling
            // a parameter off doesn't shrink the page layout — instead
            // whatever's still selected stretches to fill that same space
            // (e.g. one lone subplot fills the whole area instead of sitting
            // small in a corner). A grid larger than the quad does grow, or
            // its cells would be unreadably short. Width is moot: interop.js's
            // _makeResponsive always strips it in favor of autosize.
            |> Chart.withSize (450 * max 2 cols, 350 * max 2 rows)
            |> Chart.withShapes shapes
            |> Chart.withAnnotations annotations

        Some { Chart = chart; Csv = fun () -> toCsv "Frequency (GHz)" unit allSeries }

/// Grid of magnitude (dB) subplots, each optionally annotated with its
/// global min/max — see quadMulti.
let magnitudeQuadMulti showExtrema limitsFor selected files =
    quadMulti "Magnitude (dB)" "dB" toDb showExtrema limitsFor selected files

/// Grid of phase (deg) subplots — see quadMulti. No min/max annotations:
/// wrapped phase makes a single global extremum meaningless.
/// No limit lines on phase: the limit table is entered in dB, against the
/// magnitude chart (see LimitTest and magnitudeQuadMulti).
let phaseQuadMulti selected files =
    quadMulti "Phase (deg)" "deg" toDeg false (fun _ -> []) selected files

let private circlePoints (cx: float) (cy: float) (r: float) (n: int) =
    [| for k in 0 .. n ->
        let theta = 2.0 * Math.PI * float k / float n
        (cx + r * cos theta, cy + r * sin theta) |]

/// Keeps the longest run of points lying within the unit disk (|Γ| <= 1),
/// treating the array as circular so a run spanning the wrap-around isn't split.
let private clipToUnitDisk (points: (float * float)[]) =
    let n = points.Length
    let inside i = let (x, y) = points.[i] in x * x + y * y <= 1.0 + 1e-9
    match [| 0 .. n - 1 |] |> Array.tryFind (inside >> not) with
    | None -> points
    | Some cut ->
        let idx = [| for k in 0 .. n - 1 -> (cut + k) % n |]
        let mutable bestStart, bestLen, curStart, curLen = 0, 0, -1, 0
        for k in 0 .. n - 1 do
            if inside idx.[k] then
                if curStart < 0 then curStart <- k
                curLen <- curLen + 1
                if curLen > bestLen then
                    bestStart <- curStart
                    bestLen <- curLen
            else
                curStart <- -1
                curLen <- 0
        [| for k in bestStart .. bestStart + bestLen - 1 -> points.[idx.[k]] |]

// Constant-resistance circle for normalized resistance r: center (r/(1+r), 0), radius 1/(1+r).
// Always internally tangent to the unit circle at Γ=(1,0), so no clipping is needed.
let private resistanceCircle (r: float) = circlePoints (r / (1.0 + r)) 0.0 (1.0 / (1.0 + r)) 400

// Constant-reactance arc for normalized reactance x: center (1, 1/x), radius 1/|x|.
// Always passes through Γ=(1,0); clipped to the part inside the unit disk.
let private reactanceArc (x: float) = clipToUnitDisk (circlePoints 1.0 (1.0 / x) (1.0 / abs x) 400)

let private smithGridColor = Color.fromString "#999999"

/// The Smith chart's grid, drawn as ordinary traces because a Smith chart
/// has no rectangular axes to hang real gridlines off. Dotted rather than
/// solid, and that's deliberate: color alone can't separate it from
/// filePalette's own two grey entries. Anything light and neutral enough to
/// recede into the background lands within ΔE 16 of "Grau hell", and going
/// darker instead breaks the dark theme, where these traces keep whatever
/// color they're given here (unlike the axis gridlines, which interop.js
/// re-themes per scheme). Line style is the channel that settles it: every
/// data curve is solid, so a dotted line reads as chrome whatever its hue —
/// the same convention the min/max (dashed) and TDR gate (dotted) reference
/// lines already use.
let private smithGridLine (pts: (float * float)[]) =
    Chart.Line(
        x = (pts |> Array.map fst),
        y = (pts |> Array.map snd),
        LineColor = smithGridColor,
        LineWidth = 1.0,
        LineDash = StyleParam.DrawingStyle.Dot,
        ShowLegend = false
    )

let private smithGrid () =
    [ for r in [ 0.0; 0.2; 0.5; 1.0; 2.0; 5.0 ] -> smithGridLine (resistanceCircle r)
      for x in [ 0.2; 0.5; 1.0; 2.0; 5.0 ] do
          yield smithGridLine (reactanceArc x)
          yield smithGridLine (reactanceArc -x) ]

/// Reflection parameters selectable on the Smith chart (and, sharing the
/// same selection, on VSWR): the whole diagonal of a file with `ports`
/// ports. S11, S22 for a 2-port file, as before.
let smithParamOrder (ports: int) = reflectionParams ports

let private smithTraces (label: string) (selected: (int * int) list) (data: TouchstoneFile) =
    selected
    |> List.filter (fun (i, j) -> i = j && i <= data.Ports)
    |> List.map (fun (i, _) ->
        let points =
            entry data i i
            |> Array.map (fun g -> g.Real, g.Imaginary)
            |> lttb maxPointsPerTrace

        let name = paramName (i, i)
        let name = if label = "" then name else sprintf "%s %s" label name
        styledLine label name (points |> Array.map fst) (points |> Array.map snd))

let private smithLayout (chart: GenericChart) =
    let axisRange = StyleParam.Range.MinMax(-1.15, 1.15)
    let xAxis =
        LinearAxis.init (
            Range = axisRange,
            ScaleAnchor = StyleParam.ScaleAnchor.Y 1,
            ShowGrid = false,
            ZeroLine = false,
            Title = Title.init (Text = "Re(Γ)")
        )
    let yAxis =
        LinearAxis.init (Range = axisRange, ShowGrid = false, ZeroLine = false, Title = Title.init (Text = "Im(Γ)"))

    chart
    |> Chart.withXAxis xAxis
    |> Chart.withYAxis yAxis
    |> Chart.withTitle "Smith Chart"
    |> Chart.withSize (700, 700)

/// Smith chart of the input reflection coefficients Sii (S11, S22, ...) for an S-parameter file.
let smithChart (data: TouchstoneFile) =
    if data.Option.Parameter <> S then
        failwith "Smith chart requires S-parameter data."

    Chart.combine (smithGrid () @ smithTraces "" [ for i in 1 .. data.Ports -> (i, i) ] data) |> smithLayout

/// Smith chart overlaying the selected reflection coefficients (e.g.
/// `[ (1,1); (2,2) ]` for S11+S22) of several labeled S-parameter files
/// (e.g. filenames); non-S-parameter files are ignored. No min/max
/// annotations — a 2D trajectory has no single meaningful extremum. Returns
/// None if `selected` is empty or none of the files are S-parameter data.
let smithChartMulti (selected: (int * int) list) (files: (string * TouchstoneFile) list) =
    if selected.IsEmpty then
        None
    else
        let sFiles = files |> List.filter (fun (_, data) -> data.Option.Parameter = S)

        if sFiles.IsEmpty then
            None
        else
            // Γ extracted once per (file, parameter) and used for both the
            // trace and the CSV series - see traceOfSeries. Built in the same
            // order the per-file smithTraces calls produced, so trace and
            // legend order are unchanged.
            let extracted =
                [ for (label, data) in sFiles do
                    for (i, j) in selected do
                        if i = j && i <= data.Ports then
                            let gammas = entry data i i

                            label,
                            (sprintf "%s %s" label (paramName (i, i))).Trim(),
                            (gammas |> Array.map (fun g -> g.Real)),
                            (gammas |> Array.map (fun g -> g.Imaginary)) ]

            let series = extracted |> List.map (fun (_, name, re, im) -> name, re, im)

            let chart =
                extracted
                |> List.map (fun (label, name, re, im) -> traceOfSeries label name re im)
                |> (@) (smithGrid ())
                |> Chart.combine
                |> smithLayout

            Some { Chart = chart; Csv = fun () -> toCsv "Re(Γ)" "Im(Γ)" series }

/// VSWR (dimensionless, >= 1) from a reflection coefficient's magnitude:
/// (1+|Γ|)/(1-|Γ|). 1.0 is a perfect match; higher is worse.
let private vswrSeries (i: int) (data: TouchstoneFile) =
    entry data i i
    |> Array.map (fun gamma ->
        let mag = gamma.Magnitude
        (1.0 + mag) / (1.0 - mag))

/// VSWR vs frequency (GHz) of the selected reflection coefficients (e.g.
/// `[ (1,1); (2,2) ]` for S11+S22) of several labeled S-parameter files —
/// the frequency-domain scalar counterpart to the Smith chart's complex
/// trajectory, and the reflection-quality metric reached for more often
/// than Return Loss in some conventions (which the Magnitude (dB) chart
/// already shows numerically for S11/S22, just not sign-flipped/labeled as
/// such). Optionally annotated with the global min/max across all loaded
/// files. Returns None if `selected` is empty or none of the files are
/// S-parameter data.
let vswrChartMulti (showExtrema: bool) (selected: (int * int) list) (files: (string * TouchstoneFile) list) =
    if selected.IsEmpty then
        None
    else
        let sFiles = files |> List.filter (fun (_, data) -> data.Option.Parameter = S)

        if sFiles.IsEmpty then
            None
        else
            // One VSWR series per (file, parameter), used for both the trace
            // and the CSV/extrema series - see traceOfSeries. Same order the
            // two separate comprehensions produced before.
            let extracted =
                [ for (label, data) in sFiles do
                    for (i, j) in selected do
                        if i = j && i <= data.Ports then
                            label,
                            (sprintf "%s %s" label (paramName (i, i))).Trim(),
                            (data.Frequencies |> Array.map (fun f -> f / 1e9)),
                            vswrSeries i data ]

            let series = extracted |> List.map (fun (_, name, xs, ys) -> name, xs, ys)

            let shapes, annotations = if showExtrema then extremumMarkers "x" "y" "" series else [], []

            let chart =
                extracted
                |> List.map (fun (label, name, xs, ys) -> traceOfSeries label name xs ys)
                |> Chart.combine
                |> Chart.withTitle "VSWR"
                |> Chart.withXAxisStyle "Frequency (GHz)"
                |> Chart.withYAxisStyle "VSWR"
                |> Chart.withShapes shapes
                |> Chart.withAnnotations annotations

            Some { Chart = chart; Csv = fun () -> toCsv "Frequency (GHz)" "VSWR" series }

/// Unwraps a sequence of angles (radians) so consecutive jumps greater than
/// π get folded by ±2π, producing a continuous curve. Raw S-parameter phase
/// wraps at ±180°; differentiating it unwrapped would produce spurious
/// spikes at every wrap instead of the actual group delay.
let private unwrap (radians: float[]) =
    let result = Array.copy radians
    let mutable offset = 0.0

    for i in 1 .. result.Length - 1 do
        let delta = radians.[i] - radians.[i - 1]

        if delta > Math.PI then
            offset <- offset - 2.0 * Math.PI
        elif delta < -Math.PI then
            offset <- offset + 2.0 * Math.PI

        result.[i] <- radians.[i] + offset

    result

/// Group delay in ns at every frequency point (Hz): -1/(2π) · dφ/df, with φ
/// unwrapped (radians). Central difference in the interior, one-sided at
/// the endpoints. Not downsampled — callers combine/derive from this first.
let private rawGroupDelay (i: int) (j: int) (data: TouchstoneFile) =
    let phases = entry data i j |> Array.map (fun c -> c.Phase) |> unwrap
    let n = phases.Length

    let delayNs =
        Array.init n (fun k ->
            if n < 2 then
                0.0
            else
                let lo, hi = max 0 (k - 1), min (n - 1) (k + 1)
                let dPhi = phases.[hi] - phases.[lo]
                let dF = data.Frequencies.[hi] - data.Frequencies.[lo]
                if dF = 0.0 then 0.0 else -1e9 * dPhi / (2.0 * Math.PI * dF))

    delayNs

/// Savitzky-Golay smoothing, window=7 / quadratic fit, fixed coefficients
/// (the standard published table, e.g. Numerical Recipes §14.9 — verified
/// against a pure quadratic input for exactness, a single-spike input for
/// correct spreading instead of a no-op, and a noisy linear trend for
/// actual noise reduction, before trusting them here). Group delay is a
/// numerical derivative of phase, which amplifies whatever measurement
/// noise is already in the raw phase data — this optionally smooths that
/// back down. The 3 points at each end don't have a full window and are
/// left as-is; negligible for the thousand-plus-point sweeps this is for.
let private savitzkyGolayCoeffs = [| -2.0; 3.0; 6.0; 7.0; 6.0; 3.0; -2.0 |]
let private savitzkyGolayNorm = Array.sum savitzkyGolayCoeffs

let private smoothed (ys: float[]) =
    let half = savitzkyGolayCoeffs.Length / 2

    Array.init ys.Length (fun k ->
        if k < half || k >= ys.Length - half then
            ys.[k]
        else
            let mutable acc = 0.0

            for m in 0 .. savitzkyGolayCoeffs.Length - 1 do
                acc <- acc + savitzkyGolayCoeffs.[m] * ys.[k - half + m]

            acc / savitzkyGolayNorm)

/// `smooth i j data` = rawGroupDelay, optionally Savitzky-Golay smoothed.
let private groupDelaySeries (smooth: bool) (i: int) (j: int) (data: TouchstoneFile) =
    let raw = rawGroupDelay i j data
    if smooth then smoothed raw else raw

/// Linear interpolation of the series (xs, ys) at x; xs must be sorted
/// ascending. Clamps to the nearest endpoint outside the series' range.
let private interpAt (xs: float[]) (ys: float[]) (x: float) =
    let n = xs.Length

    if n = 0 then
        nan
    elif n = 1 || x <= xs.[0] then
        ys.[0]
    elif x >= xs.[n - 1] then
        ys.[n - 1]
    else
        let mutable lo = 0
        let mutable hi = n - 1

        while hi - lo > 1 do
            let mid = (lo + hi) / 2
            if xs.[mid] <= x then lo <- mid else hi <- mid

        let x0, x1 = xs.[lo], xs.[hi]
        let y0, y1 = ys.[lo], ys.[hi]
        if x1 = x0 then y0 else y0 + (y1 - y0) * (x - x0) / (x1 - x0)

/// One (trace, (label, freqGHz, deviation)) pair per file of Sij's group
/// delay deviation (ns) from the pointwise mean across all of `files`. Files
/// on a different frequency grid than the first are linearly interpolated
/// onto it before averaging. Smoothing (if on) happens on each file's own
/// native grid, before interpolation — smooths the measurement itself
/// rather than an already-resampled version of it.
let private groupDelayDeviationSeriesAndTraces (smooth: bool) (i: int) (j: int) (files: (string * TouchstoneFile) list) =
    match files with
    | [] -> [], []
    | (_, refData) :: _ ->
        let refFreqs = refData.Frequencies
        let n = refFreqs.Length

        let interpolated =
            files
            |> List.map (fun (label, data) -> label, data, refFreqs |> Array.map (interpAt data.Frequencies (groupDelaySeries smooth i j data)))

        let mean =
            Array.init n (fun k -> (interpolated |> List.sumBy (fun (_, _, ys) -> ys.[k])) / float interpolated.Length)

        let freqGHz = refFreqs |> Array.map (fun f -> f / 1e9)

        let results =
            interpolated
            |> List.map (fun (label, _data, ys) ->
                let deviation = Array.init n (fun k -> ys.[k] - mean.[k])
                let name = (sprintf "%s %s" label (paramName (i, j))).Trim()
                let points = Array.zip freqGHz deviation |> lttb maxPointsPerTrace
                let trace = styledLine label name (points |> Array.map fst) (points |> Array.map snd)
                trace, (name, freqGHz, deviation))

        results |> List.map fst, results |> List.map snd

/// Transmission parameters selectable for group delay: each line's through
/// path, forward direction first. S21, S12 for a 2-port file, as before;
/// S31, S42, S13, S24 for a 4-port file under EndsSplit. Crosstalk terms are
/// deliberately not offered — group delay of a coupling path is not a
/// quantity anyone reads off a cable assembly.
let groupDelayParamOrder layout (ports: int) = orderedGroup layout ports Through

/// Group delay (ns) of the selected transmission parameters (e.g.
/// `[ (2,1); (1,2) ]` for S21+S12, or the Y/Z/... equivalents) vs frequency
/// (GHz), overlaid across labeled files — each file contributing only the
/// parameters it actually has, so a 2-port and a 4-port file can be open at
/// once. Optionally annotated with the global min/max across all of them and
/// optionally Savitzky-Golay smoothed (group delay is a numerical derivative
/// of phase, which amplifies whatever measurement noise is already there).
/// Returns None if no loaded file has any of `selected`.
let groupDelayChartMulti
    (showExtrema: bool)
    (smooth: bool)
    (selected: (int * int) list)
    (files: (string * TouchstoneFile) list)
    =
    if selected.IsEmpty then
        None
    else
        // Each (file, parameter) pair's series, computed once. The traces and
        // the CSV/extrema series both need it, and a group-delay series is a
        // whole unwrap + derivative (+ optional smoothing) pass - by far the
        // most expensive thing this module used to compute twice. The two
        // lists below keep their original, and deliberately different,
        // orders: traces group by file, which is the legend order, while CSV
        // columns group by parameter. A file without the parameter simply
        // isn't in either list, which is how a 2-port file sits alongside a
        // 4-port one without contributing an empty S42 curve.
        let extracted =
            [ for (label, data) in files do
                for (i, j) in selected do
                    if max i j <= data.Ports then
                        {| Label = label
                           I = i
                           J = j
                           Name = (sprintf "%s %s" label (paramName (i, j))).Trim()
                           TraceName = paramTraceName label i j data
                           Xs = data.Frequencies |> Array.map (fun f -> f / 1e9)
                           Ys = groupDelaySeries smooth i j data |} ]

        if extracted.IsEmpty then
            None
        else
            let series =
                [ for (i, j) in selected do
                    for e in extracted do
                        if e.I = i && e.J = j then
                            e.Name, e.Xs, e.Ys ]

            let shapes, annotations = if showExtrema then extremumMarkers "x" "y" "ns" series else [], []

            let chart =
                extracted
                |> List.map (fun e -> traceOfSeries e.Label e.TraceName e.Xs e.Ys)
                |> Chart.combine
                |> Chart.withTitle "Group Delay (ns)"
                |> Chart.withXAxisStyle "Frequency (GHz)"
                |> Chart.withYAxisStyle "Group Delay (ns)"
                |> Chart.withShapes shapes
                |> Chart.withAnnotations annotations

            Some { Chart = chart; Csv = fun () -> toCsv "Frequency (GHz)" "Group Delay (ns)" series }

/// Like groupDelayChartMulti, but each file's curve is its deviation (ns)
/// from the pointwise mean across all loaded files, instead of the absolute
/// delay — useful for spotting how much units differ from one another.
/// Files on different frequency grids are linearly interpolated onto the
/// first file's grid before averaging. Optionally annotated with the global
/// min/max deviation. A deviation needs at least two curves, so this is
/// decided per parameter: a parameter only two of three loaded files have is
/// still plotted, from those two. Returns None if no selected parameter is
/// present in at least two files.
let groupDelayDeviationChartMulti
    (showExtrema: bool)
    (smooth: bool)
    (selected: (int * int) list)
    (files: (string * TouchstoneFile) list)
    =
    if selected.IsEmpty then
        None
    else
        let perParam =
            selected
            |> List.map (fun (i, j) -> (i, j), files |> List.filter (fun (_, data) -> max i j <= data.Ports))
            |> List.filter (fun (_, withParam) -> withParam.Length >= 2)

        if perParam.IsEmpty then
            None
        else
            let results =
                perParam
                |> List.map (fun ((i, j), withParam) -> groupDelayDeviationSeriesAndTraces smooth i j withParam)

            let traces = results |> List.collect fst
            let series = results |> List.collect snd
            let shapes, annotations = if showExtrema then extremumMarkers "x" "y" "ns" series else [], []

            let chart =
                traces
                |> Chart.combine
                |> Chart.withTitle "Group Delay Deviation from Mean (ns)"
                |> Chart.withXAxisStyle "Frequency (GHz)"
                |> Chart.withYAxisStyle "Δ Group Delay (ns)"
                |> Chart.withShapes shapes
                |> Chart.withAnnotations annotations

            Some { Chart = chart; Csv = fun () -> toCsv "Frequency (GHz)" "Δ Group Delay (ns)" series }

/// Iterative radix-2 Cooley-Tukey FFT; `input.Length` must be a power of 2.
/// `inverse = true` computes the inverse transform, normalized by 1/n.
let private fft (inverse: bool) (input: Complex[]) : Complex[] =
    let n = input.Length
    let a = Array.copy input
    let mutable j = 0

    for i in 0 .. n - 2 do
        if i < j then
            let tmp = a.[i]
            a.[i] <- a.[j]
            a.[j] <- tmp

        let mutable m = n >>> 1
        while m >= 1 && j >= m do
            j <- j - m
            m <- m >>> 1

        j <- j + m

    let sign = if inverse then 1.0 else -1.0
    let mutable len = 2

    while len <= n do
        let ang = sign * 2.0 * Math.PI / float len
        let wlen = Complex(cos ang, sin ang)
        let mutable i = 0

        while i < n do
            let mutable w = Complex.One

            for k in 0 .. len / 2 - 1 do
                let u = a.[i + k]
                let v = a.[i + k + len / 2] * w
                a.[i + k] <- u + v
                a.[i + k + len / 2] <- u - v
                w <- w * wlen

            i <- i + len

        len <- len <<< 1

    if inverse then a |> Array.map (fun c -> c / Complex(float n, 0.0)) else a

/// Modified Bessel function of the first kind, order 0 — the normalizing
/// term the Kaiser window is built from. Power series; 40 terms comfortably
/// converges for the beta values a window like this uses (single digits).
let private besselI0 (x: float) =
    let halfXSq = (x / 2.0) * (x / 2.0)
    let mutable term = 1.0
    let mutable sum = 1.0

    for k in 1 .. 40 do
        term <- term * halfXSq / (float k * float k)
        sum <- sum + term

    sum

/// Kaiser-window taper for tdrImpedance's one-sided spectrum: unity at k=0
/// (DC) and descending toward 0 as k -> m-1 (Nyquist/fMax), taken as the
/// outward-facing half of a symmetric Kaiser window centered at DC. β trades
/// ringing suppression near the TDR step against rise-time/edge sharpness —
/// higher β = quieter ringing but a softer, slower-rising step. Fixed at 6
/// (no UI control): a moderate choice, noticeably quieter than the raised-
/// cosine taper it replaces without visibly blunting the step.
let private kaiserBeta = 6.0
let private kaiserI0Beta = besselI0 kaiserBeta

let private kaiserTaper (m: int) (k: int) =
    let ratio = float k / float (m - 1)
    besselI0 (kaiserBeta * sqrt (max 0.0 (1.0 - ratio * ratio))) / kaiserI0Beta

/// kaiserTaper for every bin of an m-bin spectrum, computed once per m. The
/// taper depends on nothing but m and k, and a 40-term Bessel series per bin
/// was over half the cost of a whole TDR impedance curve (2.3 ms of ~4 ms
/// for 16,385 bins, natively) — paid again for every file and port on every
/// redraw. Same values as calling kaiserTaper directly. Unsynchronized,
/// which is fine for single-threaded Blazor WASM and the CLI; a
/// multi-threaded caller would need a lock or a ConcurrentDictionary.
let private kaiserTables = Collections.Generic.Dictionary<int, float[]>()

let private kaiserTable (m: int) =
    match kaiserTables.TryGetValue m with
    | true, table -> table
    | _ ->
        let table = Array.init m (kaiserTaper m)
        kaiserTables.[m] <- table
        table

/// Smallest power of 2 that is >= n.
let private nextPow2 (n: int) =
    let mutable p = 1
    while p < n do
        p <- p <<< 1
    p

/// FFT length for one file's TDR pipeline (impedance view and gating
/// alike), derived from *its own* measured frequency resolution rather than
/// a single fixed constant shared by every file: enough one-sided bins to
/// hold the real data at its native spacing (so the grid isn't coarser than
/// what was actually measured, and isn't so much finer that most of it is
/// just linear-interpolation filler between real points), rounded up to a
/// power of 2 as the FFT requires. Floored at 2^10 so a very sparse file
/// still gets a usable curve instead of a handful of points. A denser or
/// wider-bandwidth sweep naturally gets a bigger nFft; dt = 1/(2·fMax)
/// itself stays independent of this either way (see tdrFullSpanNs) — a
/// bigger nFft only extends how far out in time the result goes before
/// wrapping around, not how sharp a step edge can look.
let private tdrNFftFor (freqsHz: float[]) =
    let fMin, fMax = freqsHz.[0], freqsHz.[freqsHz.Length - 1]
    let dfMeasured = (fMax - fMin) / float (freqsHz.Length - 1)
    let neededBins = int (ceil (fMax / dfMeasured)) + 1
    nextPow2 (2 * (neededBins - 1)) |> max 1024

/// A file's reflection-coefficient spectrum resampled onto the pipeline's
/// own uniform 0..fMax grid (spacing df, m = nFft/2+1 bins, nFft from
/// tdrNFftFor), flat-extrapolated below the lowest measured frequency.
/// Shared by tdrImpedance (which windows this before inverse-FFTing, for a
/// smooth displayed step response) and tdrGatedResponse (which deliberately
/// doesn't — see there).
let private tdrOneSided (freqsHz: float[]) (gamma: Complex[]) =
    let fMin, fMax = freqsHz.[0], freqsHz.[freqsHz.Length - 1]
    let dfMeasured = (fMax - fMin) / float (freqsHz.Length - 1)
    let nFft = tdrNFftFor freqsHz
    let m = nFft / 2 + 1
    let df = fMax / float (m - 1)

    let oneSided =
        Array.init m (fun k ->
            let f = float k * df
            if f < fMin then
                gamma.[0]
            else
                let idxF = (f - fMin) / dfMeasured
                let lo = int (floor idxF) |> max 0 |> min (freqsHz.Length - 1)
                let hi = min (lo + 1) (freqsHz.Length - 1)
                let frac = idxF - float lo
                if lo = hi then gamma.[lo] else gamma.[lo] * Complex(1.0 - frac, 0.0) + gamma.[hi] * Complex(frac, 0.0))

    oneSided, df, m, nFft

/// Real impulse response from a one-sided (0..fMax) spectrum: applies
/// `taper` to each bin, builds the Hermitian-symmetric full nFft spectrum,
/// and inverse-FFTs it. `taper = fun _ g -> g` for no windowing at all.
let private tdrImpulse (taper: int -> Complex -> Complex) (nFft: int) (oneSided: Complex[]) =
    let m = oneSided.Length
    let windowed = oneSided |> Array.mapi taper

    let full = Array.zeroCreate<Complex> nFft
    full.[0] <- Complex(windowed.[0].Real, 0.0)
    for k in 1 .. m - 2 do
        full.[k] <- windowed.[k]
        full.[nFft - k] <- Complex.Conjugate windowed.[k]
    full.[m - 1] <- Complex(windowed.[m - 1].Real, 0.0)

    fft true full |> Array.map (fun c -> c.Real)

/// Time (ns) and impedance (Ω) from a reflection-coefficient spectrum
/// `gamma` sampled at `freqsHz` (ascending, need not be uniform). Classic
/// "lowpass equivalent" TDR: resamples onto a uniform grid (tdrOneSided),
/// windows it, inverse-FFTs to an impulse response (tdrImpulse),
/// cumulative-sums to a step response, and converts reflection coefficient
/// to impedance via Z(t) = Z0 · (1+ρ(t)) / (1-ρ(t)).
///
/// The window is unity at DC and only tapers toward Nyquist/fMax — a plain
/// symmetric Hann window (zero at *both* ends) was tried first and zeroed
/// out the DC bin, which made every step response decay back to 0 right
/// after the transient instead of holding at its true plateau: the hard
/// cutoff at fMax is what causes ringing, not DC, so only that end needs
/// tapering. See kaiserTaper for the taper shape itself.
let private tdrImpedance (z0: float) (freqsHz: float[]) (gamma: Complex[]) =
    let oneSided, df, m, nFft = tdrOneSided freqsHz gamma
    let taper = kaiserTable m
    let impulse = oneSided |> tdrImpulse (fun k g -> g * Complex(taper.[k], 0.0)) nFft
    let dt = 1.0 / (float nFft * df)

    let step = Array.zeroCreate<float> nFft
    let mutable acc = 0.0
    for i in 0 .. nFft - 1 do
        acc <- acc + impulse.[i]
        step.[i] <- acc

    // Only the first half of the (real, time-domain) result is meaningful
    // resolution-wise; the rest mirrors it per the DFT's implicit periodicity.
    let half = nFft / 2
    let timeNs = Array.init half (fun i -> float i * dt * 1e9)
    let impedance = step.[0 .. half - 1] |> Array.map (fun rho -> z0 * (1.0 + rho) / (1.0 - rho))
    timeNs, impedance

/// Memoized TDR results, keyed on the reflection-coefficient array itself
/// (reference identity, held weakly — an entry goes when its file does).
/// A file's arrays only change identity when the file is reloaded or its
/// frequency window changes (State.okFiles keeps a windowed copy stable
/// while the window is), so these hold across redraws. What they save:
/// dragging the TDR gate rebuilds the TDR Impedance chart on every move (its
/// gate lines are part of the figure), which recomputed every file's whole
/// impedance curve although only the guide lines moved; and the Gated
/// Magnitude chart and the IL Deviation envelope ran the same gating on the
/// same S11/S22, the envelope once more per through path. Every caller only
/// reads the arrays these return — none may write into them.
type private TdrImpedanceMemo =
    { Z0: float
      Freqs: float[]
      TimeNs: float[]
      Impedance: float[] }

type private TdrGateMemo =
    { Freqs: float[]
      Df: float
      M: int
      NFft: int
      Impulse: float[]
      /// Gated responses by (loNs, hiNs). Kept small: a drag passes through
      /// many gates and only the latest few are worth keeping.
      Gated: Collections.Generic.Dictionary<float * float, float[] * Complex[]> }

let private impedanceMemo = ConditionalWeakTable<Complex[], TdrImpedanceMemo>()
let private gateMemo = ConditionalWeakTable<Complex[], TdrGateMemo>()
let private maxGatesKept = 8

let private tdrImpedanceCached (z0: float) (freqsHz: float[]) (gamma: Complex[]) =
    match impedanceMemo.TryGetValue gamma with
    | true, e when e.Z0 = z0 && obj.ReferenceEquals(e.Freqs, freqsHz) -> e.TimeNs, e.Impedance
    | _ ->
        let timeNs, impedance = tdrImpedance z0 freqsHz gamma

        impedanceMemo.AddOrUpdate(
            gamma,
            { Z0 = z0
              Freqs = freqsHz
              TimeNs = timeNs
              Impedance = impedance }
        )

        timeNs, impedance

/// Native full causal time span (ns) of a file's TDR view — the same
/// `dt = 1/(2·fMax)` derivation tdrImpedance uses, times the number of
/// meaningful (first-half) samples at this file's own data-dependent nFft
/// (tdrNFftFor). Exposed for the web UI to bound its time-gate slider; the
/// full span is also that slider's "no gating" default.
let tdrFullSpanNs (data: TouchstoneFile) =
    let fMax = data.Frequencies.[data.Frequencies.Length - 1]
    let half = tdrNFftFor data.Frequencies / 2
    float (half - 1) / (2.0 * fMax) * 1e9

/// Raised-cosine gate over an impulse response's causal (first) half: unity
/// inside [loNs, hiNs], tapering to 0 over `max(10% of the gate width, 3
/// samples)` ns at each edge — a hard rectangular cutoff would reintroduce
/// the same ringing windowing exists to avoid elsewhere in this module. 0
/// everywhere past the causal half (k >= half): that's the numerically
/// negligible "wrapped negative time" tail tdrImpedance already discards
/// for the same reason.
let private gateMask (nFft: int) (dt: float) (loNs: float) (hiNs: float) (k: int) =
    let half = nFft / 2

    if k >= half then
        0.0
    else
        let tNs = float k * dt * 1e9
        let taper = max ((hiNs - loNs) * 0.1) (dt * 1e9 * 3.0)

        if tNs < loNs - taper || tNs > hiNs + taper then 0.0
        elif tNs < loNs then 0.5 * (1.0 + cos (Math.PI * (loNs - tNs) / taper))
        elif tNs > hiNs then 0.5 * (1.0 + cos (Math.PI * (tNs - hiNs) / taper))
        else 1.0

/// Gates a file's TDR impulse response to [loNs, hiNs] ns (None = the full
/// causal record — a useful sanity check too, since it closely reproduces
/// the original Γ(f)) and forward-FFTs it back to a frequency response, for
/// isolating one reflection/discontinuity from others sharing the same
/// line. Deliberately builds its own *unwindowed* impulse response rather
/// than reusing tdrImpedance's: the Kaiser taper there exists to smooth the
/// *displayed step response* and, tried here first, baked its own high-
/// frequency roll-off straight into this reconstruction — caught by a
/// round-trip test with no gate applied (should reproduce the original
/// spectrum almost exactly; it didn't, until the window was dropped from
/// this path). Frequencies returned are the pipeline's own uniform grid
/// (0..fMax, spacing df), not the original measurement's.
///
/// Memoized (see TdrGateMemo): the unwindowed impulse response once per
/// file and port, the gated result per gate.
let private tdrGatedResponse (gateNs: (float * float) option) (freqsHz: float[]) (gamma: Complex[]) =
    let memo =
        match gateMemo.TryGetValue gamma with
        | true, e when obj.ReferenceEquals(e.Freqs, freqsHz) -> e
        | _ ->
            let oneSided, df, m, nFft = tdrOneSided freqsHz gamma

            let e =
                { Freqs = freqsHz
                  Df = df
                  M = m
                  NFft = nFft
                  Impulse = oneSided |> tdrImpulse (fun _ g -> g) nFft
                  Gated = Collections.Generic.Dictionary() }

            gateMemo.AddOrUpdate(gamma, e)
            e

    let df, m, nFft = memo.Df, memo.M, memo.NFft
    let dt = 1.0 / (float nFft * df)
    let half = nFft / 2
    let loNs, hiNs = defaultArg gateNs (0.0, float (half - 1) * dt * 1e9)

    match memo.Gated.TryGetValue((loNs, hiNs)) with
    | true, result -> result
    | _ ->
        let gated = memo.Impulse |> Array.mapi (fun k v -> Complex(v * gateMask nFft dt loNs hiNs k, 0.0))
        let spectrum = fft false gated
        let freqsOutHz = Array.init m (fun k -> float k * df)
        let result = freqsOutHz, spectrum.[0 .. m - 1]

        if memo.Gated.Count >= maxGatesKept then
            memo.Gated.Clear()

        memo.Gated.[(loNs, hiNs)] <- result
        result

/// Reflection parameters selectable for TDR: the whole diagonal (S11, S22
/// for a 2-port file, as before — the same set the Smith chart offers, though
/// TDR keeps its own selection).
let tdrParamOrder (ports: int) = reflectionParams ports

/// Vertical dashed guide lines marking a time gate's bounds on the TDR
/// Impedance chart, spanning the full plot height (Yref "paper") regardless
/// of the impedance axis' own range. `Editable = true` lets Plotly's own
/// shape-drag handling move a line when the pointer grabs it directly,
/// without taking over the rest of the plot area's normal box-zoom drag —
/// interop.js listens for the resulting `plotly_relayout` event and feeds
/// the new position back into SetTdrGate. Always emitted in [lo; hi] order,
/// so the web UI can identify which shape is which by position alone.
/// Empty when `gateNs` is None.
///
/// X0/X1 are offset from `x` by a tiny, visually-imperceptible epsilon
/// rather than both exactly `x`: a perfectly vertical (or horizontal) line
/// shape hits a known Plotly.js hit-detection bug where editable dragging
/// never actually engages — the cursor never changes and every click falls
/// through to the plot's own zoom — regardless of `editable` or
/// `config.edits.shapePosition` (surfaces identically through the R
/// wrapper, see ropensci/plotly#1532; same underlying plotly.js drag code).
/// A slight slant sidesteps it entirely. interop.js reads the midpoint of
/// x0/x1 back out, so the epsilon never shows up in the reported gate value.
///
/// Distinct colors per line (not both the same grey) so "lo" and "hi" read
/// apart at a glance — helpful since interop.js also clamps each to never
/// cross the other while dragging, which would otherwise make it unclear
/// which line is which once they're close together.
let private gateLoColor = "#17a2b8"
let private gateHiColor = "#c2185b"

/// Text carried by a gate boundary line, so the line states its own position
/// instead of it only being readable in the number inputs below the chart.
/// Plotly re-renders a shape continuously while it is being dragged, so the
/// value counts along with the handle rather than appearing once the drag is
/// released.
///
/// Two of its properties have no typed equivalent in Plotly.NET and are set on
/// the underlying DynamicObj instead:
///
///   * `textposition` — Plotly.NET types it as the trace-level TextPosition
///     ("top left", "middle center", ...), but a *line* shape accepts only
///     "start" | "middle" | "end", and that DU has no case for them. "end" is
///     the Y1 end, which here is the top of the plot. Passing one of the typed
///     values instead would be silently wrong.
///   * `textangle` is typed, but a line label defaults to running along its
///     line, which on a vertical gate boundary means text reading
///     bottom-to-top. 0 keeps it horizontal.
///
/// `xcenter` rather than `x0`, because the line is drawn as a rectangle of
/// width 2*epsilon (see below) and x0 would read an epsilon low.
let private gateLabel (color: string) (xAnchor: StyleParam.XAnchorPosition) =
    let label =
        ShapeLabel.init (
            TextTemplate = "%{xcenter:.3f} ns",
            TextAngle = StyleParam.TextAngle.Degrees 0.0,
            XAnchor = xAnchor,
            YAnchor = StyleParam.YAnchorPosition.Bottom,
            Padding = 4,
            Font = Font.init (Size = 11.0, Color = Color.fromString color)
        )

    DynObj.setValue label "textposition" "end"
    label

let private gateBoundaryShapes (gateNs: (float * float) option) =
    match gateNs with
    | None -> []
    | Some(lo, hi) ->
        let epsilon = 1e-6

        // The two labels anchor outwards - the lower bound's to the left of
        // its line, the upper bound's to the right - so a narrow gate splays
        // them apart instead of stacking them on top of each other. Checked in
        // a browser at both ends of the axis: neither gets clipped, and at the
        // top of the line they sit clear of the plot area rather than over the
        // curve.
        let vline (color: string) (xAnchor: StyleParam.XAnchorPosition) x =
            Shape.init (
                ShapeType = StyleParam.ShapeType.Line,
                X0 = x - epsilon,
                X1 = x + epsilon,
                Y0 = 0.0,
                Y1 = 1.0,
                Xref = "x",
                Yref = "paper",
                Editable = true,
                Label = gateLabel color xAnchor,
                Line = Line.init (Color = Color.fromString color, Dash = StyleParam.DrawingStyle.Dot, Width = 1.5)
            )

        [ vline gateLoColor StyleParam.XAnchorPosition.Right lo
          vline gateHiColor StyleParam.XAnchorPosition.Left hi ]

/// Not lttb-downsampled unlike the other *Trace helpers: the native point
/// count here (half of tdrNFftFor's data-dependent nFft) stays well within
/// Plotly's comfort zone for the vast majority of real files, unlike the
/// thousands-of-points a raw (undecimated) VNA sweep can have. lttb picks
/// points by global significance (e.g. the step edge), which looks jagged
/// once zoomed into a region it didn't optimize for — this chart is exactly
/// the one people zoom into.
let private tdrSeriesAndTrace (label: string) (i: int) (data: TouchstoneFile) =
    let gamma = entry data i i
    let timeNs, impedance = tdrImpedanceCached data.Option.R data.Frequencies gamma
    let name = (sprintf "%s %s" label (paramName (i, i))).Trim()
    let trace = styledLine label name timeNs impedance
    trace, (name, timeNs, impedance)

/// Time-domain impedance (Ω) from the selected reflection coefficients (e.g.
/// `[ (1,1); (2,2) ]` for S11+S22) of several labeled S-parameter files, each
/// converted independently via inverse FFT of its own Γ(f) — see
/// tdrImpedance. `gateNs`, if set, is drawn as a pair of vertical guide
/// lines (see gateBoundaryShapes) rather than applied to the plotted curve
/// itself — the actual gating happens in the frequency-domain reconstruction
/// (tdrGatedChartMulti); this is just a visual aid for choosing its bounds.
/// Non-S-parameter files are ignored. Returns None if `selected` is empty or
/// none of the files are S-parameter data.
let tdrChartMulti
    (showExtrema: bool)
    (gateNs: (float * float) option)
    (selected: (int * int) list)
    (files: (string * TouchstoneFile) list)
    =
    if selected.IsEmpty then
        None
    else
        let sFiles = files |> List.filter (fun (_, data) -> data.Option.Parameter = S)

        if sFiles.IsEmpty then
            None
        else
            let results =
                [ for (label, data) in sFiles do
                    for (i, j) in selected do
                        if i = j && i <= data.Ports then
                            tdrSeriesAndTrace label i data ]

            let traces = results |> List.map fst
            let series = results |> List.map snd
            let extremaShapes, annotations = if showExtrema then extremumMarkers "x" "y" "Ω" series else [], []
            let shapes = extremaShapes @ gateBoundaryShapes gateNs

            let chart =
                traces
                |> Chart.combine
                |> Chart.withTitle "TDR Impedance (Ω)"
                |> Chart.withXAxisStyle "Time (ns)"
                |> Chart.withYAxisStyle "Impedance (Ω)"
                |> Chart.withShapes shapes
                |> Chart.withAnnotations annotations

            Some { Chart = chart; Csv = fun () -> toCsv "Time (ns)" "Impedance (Ω)" series }

let private tdrGatedTrace (label: string) (gateNs: (float * float) option) (i: int) (data: TouchstoneFile) =
    let gamma = entry data i i
    let freqsOutHz, gammaOut = tdrGatedResponse gateNs data.Frequencies gamma
    let freqGHz = freqsOutHz |> Array.map (fun f -> f / 1e9)
    let db = gammaOut |> Array.map toDb
    let name = (sprintf "%s %s" label (paramName (i, i))).Trim()
    let trace = styledLine label name freqGHz db
    trace, (name, freqGHz, db)

/// Magnitude (dB) of the gated (see tdrGatedResponse) reflection
/// coefficients for the selected S11/S22 of several labeled S-parameter
/// files — the frequency-domain counterpart of the TDR Impedance section's
/// time gate: isolates whatever's inside [loNs, hiNs] (None = ungated, the
/// full record) from other reflections/discontinuities sharing the same
/// line. Non-S-parameter files are ignored. Returns None if `selected` is
/// empty or none of the files are S-parameter data.
let tdrGatedChartMulti
    (gateNs: (float * float) option)
    (selected: (int * int) list)
    (files: (string * TouchstoneFile) list)
    =
    if selected.IsEmpty then
        None
    else
        let sFiles = files |> List.filter (fun (_, data) -> data.Option.Parameter = S)

        if sFiles.IsEmpty then
            None
        else
            let results =
                [ for (label, data) in sFiles do
                    for (i, j) in selected do
                        if i = j && i <= data.Ports then
                            tdrGatedTrace label gateNs i data ]

            let traces = results |> List.map fst
            let series = results |> List.map snd

            let chart =
                traces
                |> Chart.combine
                |> Chart.withTitle "TDR Gated Magnitude (dB)"
                |> Chart.withXAxisStyle "Frequency (GHz)"
                |> Chart.withYAxisStyle "Magnitude (dB)"

            Some { Chart = chart; Csv = fun () -> toCsv "Frequency (GHz)" "Magnitude (dB)" series }

/// Through paths selectable for the IL Deviation section — the same set
/// Group Delay offers, for the same reason: an ILD of a crosstalk path is not
/// something anyone specifies.
let ildParamOrder layout (ports: int) = orderedGroup layout ports Through

/// |Γ| of port `p` at each of the file's own frequency points, for the ILD
/// envelope. Gated runs S_pp through the TDR section's gate (tdrGatedResponse,
/// None = the full record) and interpolates the result from the pipeline's
/// uniform grid back onto the measured one, so it lines up point for point
/// with the ILD it bounds. Ungated takes |S_pp|'s running maximum over one
/// ripple period (`halfWidth` points, see Ild.upperEnvelope) — the raw
/// magnitude dips wherever the far-end echo cancels the near-end reflection,
/// and a synthetic two-reflection line showed it: taken raw, the envelope
/// flagged 189 of 1601 points of a ripple it had itself generated.
let private reflectionMagnitude
    (mode: EnvelopeMode)
    (gateNs: (float * float) option)
    (halfWidth: int)
    (p: int)
    (data: TouchstoneFile)
    =
    let gamma = entry data p p

    match mode with
    | EnvelopeGated ->
        let freqsOutHz, gammaOut = tdrGatedResponse gateNs data.Frequencies gamma
        let mags = gammaOut |> Array.map (fun c -> c.Magnitude)
        data.Frequencies |> Array.map (interpAt freqsOutHz mags)
    | EnvelopeUngated -> gamma |> Array.map (fun c -> c.Magnitude) |> upperEnvelope halfWidth
    | EnvelopeOff -> gamma |> Array.map (fun c -> c.Magnitude)

/// One through path of one file: its ILD, the ± bound it's tested against
/// (envelope half-width + margin, see Ild.bound) and its statistics row.
/// None when the fit can't be made (fewer than 3 points in the window).
/// The envelope pairs the path's input port j with its output port i, so
/// S31 on a 4-port file is bounded by S11 and S33, not by S11 and S22.
let private ildCurve
    (model: FitModel)
    (mode: EnvelopeMode)
    (gateNs: (float * float) option)
    (marginDb: float)
    (label: string)
    ((i, j): int * int)
    (data: TouchstoneFile)
    =
    let xs = data.Frequencies |> Array.map (fun f -> f / 1e9)
    let s21Db = entry data i j |> Array.map toDb
    let phase = entry data i j |> Array.map (fun c -> c.Phase) |> unwrap

    fit model xs s21Db
    |> Option.map (fun coeffs ->
        let ild = deviation coeffs xs s21Db

        let envelope =
            match mode with
            | EnvelopeOff -> None
            | _ ->
                let fitDb = xs |> Array.map (evalFit coeffs)
                let halfWidth = ripplePeriodHalfWidth data.Frequencies phase
                let gIn = reflectionMagnitude mode gateNs halfWidth j data
                let gOut = reflectionMagnitude mode gateNs halfWidth i data
                Some(envelopePp gIn gOut fitDb)

        {| Label = label
           Name = (sprintf "%s %s" label (paramName (i, j))).Trim()
           TraceName = paramTraceName label i j data
           Xs = xs
           Ild = ild
           Bound = envelope |> Option.map (Array.map (bound marginDb))
           Row =
            { Label = label
              Param = paramName (i, j)
              Fit = coeffs
              Stats = stats marginDb ild envelope
              RipplePeriods = ripplePeriodsInRange data.Frequencies phase } |})

/// A dashed ± bound line in the file's own color, kept out of the legend.
/// Named like the file's ILD trace ("<file> S21") so interop.js's
/// _fileLabelFor maps it to the same file: hiding the file via its swatch
/// or legend entry then hides its bounds along with its curve.
let private boundTrace (label: string) (traceName: string) (xs: float[]) (ys: float[]) =
    let points = Array.zip xs ys |> lttb maxPointsPerTrace

    Chart.Line(
        x = (points |> Array.map fst),
        y = (points |> Array.map snd),
        Name = traceName,
        ShowLegend = false,
        LineColor = Color.fromString (fileColor label),
        LineDash = StyleParam.DrawingStyle.Dash,
        LineWidth = 1.0
    )

/// Insertion Loss Deviation (dB) of the selected through paths of several
/// labeled S-parameter files: each curve is S_ij(dB) minus a least-squares
/// fit a0 + a1·√f + a2·f [+ a3·f², per `model`] over that file's own
/// (windowed) frequency range —
/// so the per-file frequency slider doubles as the fit range. With an
/// envelope, each curve also gets a dashed ± bound from its two end
/// reflections (see Ild.envelopePp), ungated or through the TDR gate.
/// Returns the chart together with one statistics row per curve, which the
/// web UI shows as a table; None if no loaded S-parameter file has any of
/// `selected` (or every fit failed).
let ildChartMulti
    (model: FitModel)
    (mode: EnvelopeMode)
    (gateNs: (float * float) option)
    (marginDb: float)
    (selected: (int * int) list)
    (files: (string * TouchstoneFile) list)
    =
    let curves =
        [ for (label, data) in files do
            if data.Option.Parameter = S then
                for (i, j) in selected do
                    if max i j <= data.Ports then
                        match ildCurve model mode gateNs marginDb label (i, j) data with
                        | Some c -> c
                        | None -> () ]

    if curves.IsEmpty then
        None
    else
        let traces =
            [ for c in curves do
                traceOfSeries c.Label c.TraceName c.Xs c.Ild

                match c.Bound with
                | Some b ->
                    boundTrace c.Label c.TraceName c.Xs b
                    boundTrace c.Label c.TraceName c.Xs (b |> Array.map (fun v -> -v))
                | None -> () ]

        let series =
            [ for c in curves do
                c.Name, c.Xs, c.Ild

                match c.Bound with
                | Some b -> c.Name + " bound", c.Xs, b
                | None -> () ]

        let chart =
            traces
            |> Chart.combine
            |> Chart.withTitle "IL Deviation (dB)"
            |> Chart.withXAxisStyle "Frequency (GHz)"
            |> Chart.withYAxisStyle "ILD (dB)"

        Some({ Chart = chart; Csv = fun () -> toCsv "Frequency (GHz)" "ILD (dB)" series }, curves |> List.map (fun c -> c.Row))

/// Opens magnitude + phase overlay charts (and, for S-parameters, a Smith chart) in the default browser.
let show (data: TouchstoneFile) =
    magnitudeChart data |> Chart.show
    phaseChart data |> Chart.show
    if data.Option.Parameter = S then
        smithChart data |> Chart.show
