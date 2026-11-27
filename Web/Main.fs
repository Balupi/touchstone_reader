module TouchstoneReader.Web.Main

open System.Threading.Tasks
open Microsoft.AspNetCore.Components.WebAssembly.Hosting
open Microsoft.JSInterop
open Bolero
open Elmish
open Plotly.NET
open TouchstoneReader.LimitTest
open TouchstoneReader.Ild
open TouchstoneReader.TouchstonePlot
open TouchstoneReader.Web.State
open TouchstoneReader.Web.View

type App() =
    inherit ProgramComponent<Model, Message>()

    let mutable currentModel = initModel
    let mutable lastMagnitudeKey: string option = None
    let mutable lastPhaseKey: string option = None
    let mutable lastSmithKey: string option = None
    let mutable lastGroupDelayKey: string option = None
    let mutable lastTdrKey: string option = None
    let mutable lastTdrGatedKey: string option = None
    let mutable lastVswrKey: string option = None
    let mutable lastIldKey: string option = None
    // Guards against the render triggered by our own SetStatus dispatch
    // re-entering this method (Blazor calls OnAfterRenderAsync after every
    // render) and racing to redo or prematurely clear the same work.
    let mutable isRendering = false
    // Each chart's CSV thunk, kept instead of a built string so it's only
    // materialized on demand (GetCsv, called from the download button) —
    // building it eagerly for every render was real, mostly-wasted work for
    // large real-world sweeps (see ChartResult in TouchstonePlot.fs).
    let mutable lastCsvThunks: Map<string, unit -> string> = Map.empty
    // Last limit-table text written to localStorage, so the tables are only
    // pushed across the interop boundary when they actually changed.
    let mutable lastSavedLimits = ""

    let view model dispatch =
        currentModel <- model
        renderView model dispatch

    override this.Program = Program.mkSimple (fun _ -> initModel) update view

    /// Builds the CSV for one chart on demand — called from interop.js's
    /// download button instead of the CSV being pre-built on every render.
    [<JSInvokable>]
    member this.GetCsv(divId: string) : string =
        match divId with
        // The IL Deviation statistics table isn't a chart: it's built from
        // the rows the model already holds, at click time, with the same
        // hidden-file filter the table itself applies — so the file is
        // exactly what's on screen.
        | "ild-stats" ->
            currentModel.IldRows
            |> List.filter (fun r -> not (currentModel.HiddenFiles.Contains r.Label))
            |> rowsToCsv
        | _ ->
            match lastCsvThunks.TryFind divId with
            | Some thunk -> thunk ()
            | None -> ""

    /// Called from interop.js's plotly_relayout listener when the user drags
    /// one of the TDR gate's on-chart guide lines directly, instead of using
    /// the number inputs/slider below the chart.
    [<JSInvokable>]
    member this.OnTdrGateDragged(loNs: float, hiNs: float) = this.Dispatch(SetTdrGate(loNs, hiNs))

    /// Called from interop.js whenever a file-list swatch toggles a file's
    /// visibility, so the model knows which curves are actually on screen.
    /// Only the limit test reads it, and it is deliberately not part of any
    /// chart's cache key: hiding a file stays a cheap Blazor re-render of the
    /// file list instead of a full chart rebuild under the WASM interpreter,
    /// which is why hiding lives client-side in the first place.
    [<JSInvokable>]
    member this.OnHiddenFilesChanged(files: string[]) =
        this.Dispatch(SetHiddenFiles(Set.ofArray files))

    [<JSInvokable>]
    member this.OnFileDropped(fileName: string, content: string) =
        task {
            this.Dispatch(SetStatus(Some(sprintf "Parsing %s…" fileName)))
            // WASM is single-threaded: without yielding here, the browser never
            // gets a chance to paint the status before parsing blocks it.
            do! Task.Delay 1
            this.Dispatch(FileDropped(fileName, content))
        }
        :> Task

    override this.OnAfterRenderAsync(firstRender: bool) =
        let baseTask = base.OnAfterRenderAsync(firstRender)

        task {
            do! baseTask

            if firstRender then
                let objRef = DotNetObjectReference.Create(this)
                do! this.JSRuntime.InvokeVoidAsync("touchstoneInterop.setupDropZone", "drop-zone", objRef).AsTask()
                do! this.JSRuntime.InvokeVoidAsync("touchstoneInterop.bindThemeListener").AsTask()

                // Limit tables outlive a reload: pull back what was stored
                // and seed the model with it before the first chart render.
                let! stored = this.JSRuntime.InvokeAsync<string>("touchstoneInterop.loadLimits").AsTask()

                if not (System.String.IsNullOrWhiteSpace stored) then
                    lastSavedLimits <- stored
                    this.Dispatch(SetLimitTables(deserialize stored |> Map.ofList))

            // Binds the collapse/expand resize fix on any <details> that
            // appeared since the last render; no-ops on ones already bound.
            do! this.JSRuntime.InvokeVoidAsync("touchstoneInterop.setupCollapsibleCharts").AsTask()

            // Write the limit tables back whenever they differ from what's
            // stored. Done here rather than in `update`, which stays pure —
            // same division as every other bit of JS this component drives.
            let limitsText = serialize (Map.toList currentModel.LimitTables)

            if limitsText <> lastSavedLimits then
                lastSavedLimits <- limitsText
                do! this.JSRuntime.InvokeVoidAsync("touchstoneInterop.saveLimits", limitsText).AsTask()

            /// Snapshot of the sections' state right now: which files are
            /// loaded plus each section's own selection, combined into one key
            /// per section so each can redraw independently of the others.
            let pendingWork () =
                let ok = okFiles currentModel

                if ok.IsEmpty then
                    None
                else
                    // Includes each file's (now-windowed) point count and
                    // bounds, not just its name, so narrowing a file's
                    // frequency-range slider invalidates every section's
                    // cache the same way changing the file selection does.
                    let filesKey =
                        ok
                        |> List.map (fun (name, data) ->
                            let n = data.Frequencies.Length
                            let lo = if n > 0 then data.Frequencies.[0] else 0.0
                            let hi = if n > 0 then data.Frequencies.[n - 1] else 0.0
                            sprintf "%s@%d:%g-%g" name n lo hi)
                        |> String.concat "|"

                    let keyOf (selected: (int * int) list) =
                        filesKey + "##" + (selected |> List.map (fun (i, j) -> sprintf "%d%d" i j) |> String.concat ",")

                    // Each section's selection, narrowed to the parameters it
                    // actually offers for the loaded files and put in that
                    // section's display order (see State.paramOrderFor). This
                    // is also what keeps a stale selection - e.g. S31 still
                    // set after the only 4-port file was removed - from
                    // reaching the chart builders.
                    let selectionOf chart =
                        let selected = selectionFor currentModel chart
                        paramOrderFor currentModel chart |> List.filter selected.Contains

                    let magSelected = selectionOf MagnitudeChart
                    let phaseSelected = selectionOf PhaseChart
                    let smithSelected = selectionOf SmithChart
                    let gdSelected = selectionOf GroupDelayChart
                    let tdrSelected = selectionOf TdrChart
                    let ildSelected = selectionOf IldChart
                    let gdMode = currentModel.GroupDelayMode
                    let showMagExtrema = currentModel.ShowMagnitudeExtrema
                    let showGdExtrema = currentModel.ShowGroupDelayExtrema
                    let showTdrExtrema = currentModel.ShowTdrExtrema
                    let smoothGd = currentModel.SmoothGroupDelay
                    let tdrGateNs = currentModel.TdrGateNs
                    let showVswrExtrema = currentModel.ShowVswrExtrema
                    let limitTables = currentModel.LimitTables
                    // Folded into MagKey below so editing a limit row redraws
                    // the magnitude chart — the table is part of what that
                    // chart shows, exactly like the parameter selection.
                    let limitsKey = serialize (Map.toList limitTables)
                    let ildEnvelope = currentModel.IldEnvelope
                    let ildMarginDb = currentModel.IldMarginDb
                    let ildModel = currentModel.IldModel

                    // The TDR gate only shapes the ILD chart when its envelope
                    // is gated — otherwise dragging the gate would rebuild a
                    // chart it has no effect on.
                    let ildKey =
                        keyOf ildSelected
                        + "##"
                        + string ildModel
                        + "##"
                        + string ildEnvelope
                        + "##"
                        + string ildMarginDb
                        + (if ildEnvelope = EnvelopeGated then "##" + string tdrGateNs else "")

                    Some
                        {| Ok = ok
                           MagSelected = magSelected
                           PhaseSelected = phaseSelected
                           SmithSelected = smithSelected
                           GdSelected = gdSelected
                           TdrSelected = tdrSelected
                           GdMode = gdMode
                           ShowMagExtrema = showMagExtrema
                           ShowGdExtrema = showGdExtrema
                           ShowTdrExtrema = showTdrExtrema
                           SmoothGd = smoothGd
                           TdrGateNs = tdrGateNs
                           ShowVswrExtrema = showVswrExtrema
                           LimitTables = limitTables
                           IldSelected = ildSelected
                           IldEnvelope = ildEnvelope
                           IldModel = ildModel
                           IldMarginDb = ildMarginDb
                           IldKey = ildKey
                           MagKey = keyOf magSelected + "##" + string showMagExtrema + "##" + limitsKey
                           PhaseKey = keyOf phaseSelected
                           SmithKey = keyOf smithSelected
                           GdKey = keyOf gdSelected + "##" + string gdMode + "##" + string showGdExtrema + "##" + string smoothGd
                           TdrKey = keyOf tdrSelected + "##" + string showTdrExtrema + "##" + string tdrGateNs
                           TdrGatedKey = keyOf tdrSelected + "##" + string tdrGateNs
                           VswrKey = keyOf smithSelected + "##" + string showVswrExtrema |}

            if not isRendering then
                match pendingWork () with
                | None ->
                    lastMagnitudeKey <- None
                    lastPhaseKey <- None
                    lastSmithKey <- None
                    lastGroupDelayKey <- None
                    lastTdrKey <- None
                    lastTdrGatedKey <- None
                    lastVswrKey <- None
                    lastIldKey <- None
                    lastCsvThunks <- Map.empty

                    if not currentModel.IldRows.IsEmpty then
                        this.Dispatch(SetIldRows [])

                    if currentModel.Status.IsSome then
                        this.Dispatch(SetStatus None)
                | Some w when
                    lastMagnitudeKey = Some w.MagKey
                    && lastPhaseKey = Some w.PhaseKey
                    && lastSmithKey = Some w.SmithKey
                    && lastGroupDelayKey = Some w.GdKey
                    && lastTdrKey = Some w.TdrKey
                    && lastTdrGatedKey = Some w.TdrGatedKey
                    && lastVswrKey = Some w.VswrKey
                    && lastIldKey = Some w.IldKey
                    ->
                    if currentModel.Status.IsSome then
                        this.Dispatch(SetStatus None)
                | Some _ ->
                    isRendering <- true
                    this.Dispatch(SetStatus(Some "Downsampling & rendering charts…"))
                    // Everything from here to the reset of isRendering runs
                    // inside a try: an exception on the way to a figure used to
                    // leave that flag set, and since every later pass starts
                    // with `if not isRendering`, the app then skipped rendering
                    // forever - indistinguishable from a file that never
                    // finishes loading. A broken chart should cost that chart,
                    // not the session.
                    try
                        // WASM is single-threaded: without yielding here, the browser
                        // never gets a chance to paint the status before the
                        // downsampling/JSON-building below blocks it. Files dropped
                        // together may still be trickling in while we yield, so the
                        // actual render below re-reads currentModel from scratch
                        // instead of trusting this pre-yield snapshot.
                        do! Task.Delay 1

                        match pendingWork () with
                        | None -> ()
                        | Some w ->
                            // Each section redraws only when its own files+selection
                            // key changed, so toggling one section's buttons doesn't
                            // force the other three to redraw along with it.
                            let needsMagnitude = lastMagnitudeKey <> Some w.MagKey
                            let needsPhase = lastPhaseKey <> Some w.PhaseKey
                            let needsSmith = lastSmithKey <> Some w.SmithKey
                            let needsGroupDelay = lastGroupDelayKey <> Some w.GdKey
                            let needsTdr = lastTdrKey <> Some w.TdrKey
                            let needsTdrGated = lastTdrGatedKey <> Some w.TdrGatedKey
                            let needsVswr = lastVswrKey <> Some w.VswrKey
                            let needsIld = lastIldKey <> Some w.IldKey
                            lastMagnitudeKey <- Some w.MagKey
                            lastPhaseKey <- Some w.PhaseKey
                            lastSmithKey <- Some w.SmithKey
                            lastGroupDelayKey <- Some w.GdKey
                            lastTdrKey <- Some w.TdrKey
                            lastTdrGatedKey <- Some w.TdrGatedKey
                            lastVswrKey <- Some w.VswrKey
                            lastIldKey <- Some w.IldKey

                            let render (divId: string) (result: ChartResult) : Task =
                                lastCsvThunks <- lastCsvThunks |> Map.add divId result.Csv

                                this.JSRuntime
                                    .InvokeVoidAsync("touchstoneInterop.renderChart", divId, GenericChart.toFigureJson result.Chart)
                                    .AsTask()

                            if needsMagnitude then
                                let limitsFor ij =
                                    w.LimitTables |> Map.tryFind ij |> Option.defaultValue []

                                match magnitudeQuadMulti w.ShowMagExtrema limitsFor w.MagSelected w.Ok with
                                | Some result -> do! render "chart-magnitude" result
                                | None -> ()

                            if needsPhase then
                                match phaseQuadMulti w.PhaseSelected w.Ok with
                                | Some result -> do! render "chart-phase" result
                                | None -> ()

                            if needsSmith then
                                match smithChartMulti w.SmithSelected w.Ok with
                                | Some result -> do! render "chart-smith" result
                                | None -> ()

                            if needsGroupDelay then
                                let result =
                                    match w.GdMode with
                                    | Absolute -> groupDelayChartMulti w.ShowGdExtrema w.SmoothGd w.GdSelected w.Ok
                                    | DeviationFromMean ->
                                        groupDelayDeviationChartMulti w.ShowGdExtrema w.SmoothGd w.GdSelected w.Ok

                                match result with
                                | Some result -> do! render "chart-group-delay" result
                                | None -> ()

                            if needsTdr then
                                match tdrChartMulti w.ShowTdrExtrema w.TdrGateNs w.TdrSelected w.Ok with
                                | Some result -> do! render "chart-tdr" result
                                | None -> ()

                            if needsTdrGated then
                                match tdrGatedChartMulti w.TdrGateNs w.TdrSelected w.Ok with
                                | Some result -> do! render "chart-tdr-gated" result
                                | None -> ()

                            if needsVswr then
                                match vswrChartMulti w.ShowVswrExtrema w.SmithSelected w.Ok with
                                | Some result -> do! render "chart-vswr" result
                                | None -> ()

                            if needsIld then
                                match ildChartMulti w.IldModel w.IldEnvelope w.TdrGateNs w.IldMarginDb w.IldSelected w.Ok with
                                | Some(result, rows) ->
                                    do! render "chart-ild" result
                                    this.Dispatch(SetIldRows rows)
                                | None -> this.Dispatch(SetIldRows [])

                        this.Dispatch(SetStatus None)
                    with ex ->
                        this.Dispatch(SetStatus(Some(sprintf "Could not render the charts: %s" ex.Message)))
                        eprintfn "chart rendering failed: %O" ex

                    isRendering <- false
        }
        :> Task

[<EntryPoint>]
let main args =
    let builder = WebAssemblyHostBuilder.CreateDefault(args)
    builder.RootComponents.Add<App>("#app")
    builder.Build().RunAsync() |> ignore
    0
