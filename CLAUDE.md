# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository,
and — since it's meant to carry forward into a follow-up project — with Bolero/Blazor WASM F# projects
in general.

**How to read this file**: the first sections are specific to what this project actually is (a CLI +
two Bolero/Blazor WebAssembly apps sharing pure F# domain code) and are hard-won from building it.
The last section, "General F# conventions", is a trimmed-down carryover of a wider team template that
mostly does **not** apply here (no API layer, no database, no test suite) — keep it as reference for
if a follow-up project grows one of those, don't apply it speculatively to this one.

## Commands

Needs the **.NET 10 SDK** and nothing else — all three projects target `net10.0`. No test suite and no
separate linter: `dotnet build` (and its warnings) plus actually running the apps is the whole
development loop.

- CLI: `dotnet run -- path/to/file.s2p`
- Touchstone web app: `dotnet run --project Web/TouchstoneReader.Web.fsproj` — dev server on
  `http://localhost:5000` (this is also the `web` configuration in `.claude/launch.json`, used by the
  preview tooling).
- Stripline calculator app: `dotnet run --project StriplineCalc/StriplineCalc.fsproj`
- Everything at once: `dotnet build TouchstoneReader.slnx`

## Project shape

Three apps, no shared-library project — the pure domain `.fs` files at the repo root are linked into
each consumer via `<Compile Include="..\Touchstone.fs" />`-style entries in the `.fsproj`; small,
dependency-light files don't need that ceremony. `TouchstoneReader.slnx` ties the projects together.

- `Touchstone.fs` / `TouchstonePlot.fs` at the repo root: pure F#, no UI dependencies. Parses Touchstone
  RF files and builds Plotly.NET charts. Shared between the CLI and the Touchstone web frontend.
- `PortMap.fs` / `LimitTest.fs` / `Ild.fs` at the repo root: pure F#, no dependencies at all — not even
  Plotly, which is what makes them the files in this project that can be exercised directly in `dotnet fsi`
  (see Testing below). `PortMap.fs` turns a port count plus a stated port layout into what each Sij *means*
  (reflection / through / NEXT / FEXT), the display order of a file's parameters, and each chart's default
  selection; `LimitTest.fs` is the Keysight-style limit mask and its pass/fail evaluation; `Ild.fs` is the
  insertion-loss-deviation fit (`a0 + a1·√f + a2·f`, optionally `+ a3·f²`), its statistics and the two-reflection ripple
  envelope. Anything port-count-dependent belongs here rather than hardcoded in a chart or a view.
- `Stripline.fs` / `StriplineFdm.fs` at the repo root: pure F#, no dependencies at all. Closed-form
  asymmetric-stripline impedance (Cohn's symmetric solution, offset handled per Wadell as the parallel
  combination of the two symmetric half-structures; two dielectrics combined via capacitance-weighted
  effective permittivity) and a 2D electrostatic finite-difference solver that numerically cross-checks
  it. Shared into the stripline calculator app.
- CLI (`TouchstoneReader.fsproj`, net10.0): thin wrapper, opens charts in the system browser via
  `Chart.show`.
- Web (`Web/TouchstoneReader.Web.fsproj`, net10.0): Bolero (Elmish-on-Blazor-WebAssembly), split into
  `State.fs` (Model/Message/update), `View.fs` (Bolero.Html view tree), `Main.fs` (the
  `ProgramComponent` + JS interop glue). All three projects are on net10.0 as of Bolero 0.25, which
  added a net10.0 dependency group — before that the two Bolero apps were pinned to net8.0 by Bolero's
  latest group, and that, not a preference, was the reason they lagged behind the CLI.
- Stripline calculator (`StriplineCalc/StriplineCalc.fsproj`, net10.0): a second, fully independent
  Bolero app with the same `State.fs`/`View.fs`/`Main.fs` split — no Plotly, no interop.js, no code
  dependency on the Touchstone app; it shares only `Stripline*.fs`. Deployed alongside the main app
  under `/stripline/` (see Workflow below).
- `Web/wwwroot/interop.js`: the non-Elmish escape hatch — anything that has to touch Plotly.js directly
  (rendering, theming, CSV/image download) lives here, called via `IJSRuntime.InvokeVoidAsync` /
  `[<JSInvokable>]`.

## Why Bolero, not Fable

No Node.js/npm in this environment, so the classic Fable+Elmish+webpack pipeline was never an option.
Bolero gets the same MVU architecture (a real `Elmish` NuGet package) compiled straight from F# to WASM
via plain `dotnet build` — no JS toolchain needed. If a follow-up project needs richer JS-ecosystem
access, that tradeoff should be revisited consciously, not assumed away again by default.

## Bolero/Blazor gotchas learned the hard way

These cost real debugging time in this project — check them first before assuming a bug is something
else entirely.

- **Stale input values after a snap/transform.** If a message handler transforms a typed value and the
  result equals what's already rendered (e.g. typing `0`, snapping to the nearest valid data point,
  which happens to already be the current value), Blazor's diff sees "old rendered value == new
  rendered value" and skips updating the DOM — even though the browser's live input still shows
  whatever the user actually typed. Fix: key the input on something that changes on every commit (a
  per-item generation counter), forcing element replacement instead of a patch. See
  `LoadedFile.FreqRangeGen` / `attr.key` usage in `Web/View.fs`. The stripline calculator sidesteps
  the whole class a different way: its model keeps every input as the raw typed string (parsed on
  use), so what's rendered always equals what's in the live DOM — see `StriplineCalc/State.fs`,
  which still needs the generation-counter trick (`Model.Gen`) for the one case where the *solver*
  overwrites an input.
- **DOM diffing can wipe out externally-injected content.** Plotly.js draws directly into a `<div>`
  Blazor doesn't know about. If a *sibling* element is conditionally inserted/removed (e.g. a status
  banner appearing above the chart), Blazor's diff can shift/repatch the chart's div and Plotly's
  content vanishes. Fix: always render the element, toggle visibility via `style="display:none"`
  instead of conditional rendering. This bit again with the IL Deviation statistics table: its rows
  arrive in a message dispatched *after* the charts are drawn, so an `if rows.IsEmpty then empty ()`
  table appeared one render too late, above the TDR section — and both TDR charts silently came up
  empty, since their cache keys hadn't changed and nothing redrew them. Anything rendered before a chart
  section that can change without that chart being redrawn has to keep its element structure stable.
- **WASM is single-threaded.** Without a `do! Task.Delay 1` yield, the browser never gets a chance to
  paint a status message before synchronous CPU-heavy work (downsampling, chart building) blocks the
  thread.
- **`on.change` vs `on.input`**: `on.input` fires on every keystroke/drag-tick; `on.change` fires once
  on commit (blur/release). Anything that triggers real downstream work (re-render, re-fetch) should
  use `on.change` — using `on.input` for the frequency-range slider would have re-rendered on every
  pixel of drag.
- **A private function/value can shadow a Bolero element name** (`summary`, `label`, etc.) and produce
  a confusing, unrelated-looking compile error ("sequence expressions must be `seq {}`"). If a Bolero
  DSL block won't compile for no obvious reason, check for a naming collision first.
- **`Chart.Grid` collapses per-subplot `Chart.withTitle`** into a single shared title (only the last one
  wins) — use `Chart.withYAxisStyle` per subplot for a per-cell label instead.
- **Browsers cache `interop.js` (and to a lesser extent `index.html`) aggressively**, even across
  `dotnet run` restarts. A manual `?v=N` query param on the `<script>` tag, bumped whenever
  `interop.js` changes, is the reliable fix — a plain reload often isn't enough.
- **Reserved-word attributes need double-backtick escaping** in Bolero's `attr` module — e.g. the
  `type`, `class`, and `open` attributes, since those are F# keywords.

### The Pages build uses a different F# compiler than yours — a green local build proves less than it looks
`deploy-pages.yml` asks `setup-dotnet` for `10.0.x`, which installs the newest SDK (10.0.404 at the
time of the IL Deviation release), while a local machine or sandbox may sit on an older feature band
(10.0.1xx). Their F# compilers differ, and that difference shipped a crash: dotnet/fsharp#20732
miscompiles an integer `for` loop in optimized builds when its start or end expression binds a local —
`for q in max 0 (k - w) .. min (n - 1) (k + w)` (inlined `max`/`min` bind locals), inside an `Array.init`
lambda. The deployed app threw `IndexOutOfRangeException` in `Ild.upperEnvelope` on every render, while
the same commit built locally, ran natively and in a local Release WASM build without a fault.

- **The SDK is now pinned** in `global.json` (10.0.404, `rollForward: latestPatch`), and the workflow
  installs from that file (`global-json-file`) instead of `10.0.x`, so CI and the local machine compile
  with the same feature band. A sandbox with an older SDK can't build the repo as-is; build a copy without
  `global.json` there, and remember its compiler is then not the one that ships.
- **Keep loop bounds out of the range expression.** Compute them into a `let` first and loop over plain
  values (`let lo = max 0 (k - w)` … `for q in lo .. hi do`). Same for `0 .. (min a b) - 1`. A grep for
  `for .* in .*(min|max|\().*\.\.` finds the pattern.
- **Verify the deployed artifact, not just the commit**: load the Pages site, feed it a file through
  `touchstoneInterop._dotNetRef.invokeMethodAsync('OnFileDropped', name, content)` and read the console.
  Comparing `_framework/*.wasm` hashes against a local publish shows at once whether the compiler differed
  (the runtime files matched byte for byte; `FSharp.Core` and the app assembly did not).
- **Checking a chart by its trace count can lie.** A failed redraw leaves the previous figure in the div,
  and the gated and ungated ILD charts both have three traces — "it works after switching modes" was the
  stale figure. Read the console, not just the chart.

### A NuGet version bump does not invalidate the webcil cache — clean `obj/` or debug a ghost
Blazor WASM converts every managed assembly into a WebAssembly container ("webcil") under
`obj/<Config>/<tfm>/webcil/`, and that step's incremental check does **not** notice a changed
`PackageReference` version. After bumping Plotly.NET 4.2.0 → 5.1.0 the build was green, `bin/` held the
new 5.1.0 `Plotly.NET.dll`, and the browser dutifully loaded a freshly-timestamped
`_framework/Plotly.NET.<hash>.wasm` — which was the **old 4.2.0** assembly, re-stamped. The app
therefore compiled against one version and ran against another, and the first call to a method only the
new version has died with `MissingMethodException: Method not found: ... Chart.Grid(int, int,
FSharpOption<...SubPlotTitles...>, ...)`.

Three things worth keeping from that hour:

- **`MissingMethodException` naming a method you can see in the package means a stale build artifact,
  not a wrong API.** Compile-time and run-time are looking at different assemblies.
- **Check the deployed artifact, not the package.** The fastest test needs no tooling at all:
  `grep -ac <NewApiName> bin/.../Plotly.NET.dll` versus the same grep on
  `bin/.../wwwroot/_framework/Plotly.NET.*.wasm`. Parameter names live in the metadata, so a hit in one
  and not the other settles it in seconds. A size comparison against the previous tfm's webcil output
  (byte-identical = re-stamped, not rebuilt) confirms it.
- **The fix is deleting `bin/` and `obj/`,** not a rebuild and not a browser cache-bust — the browser was
  loading exactly the file the server had. Do this as a matter of course after any package upgrade here,
  and after a `TargetFramework` change, which also leaves a whole stale tfm tree behind.

### Upgrading Bolero: read which dependency groups the package actually ships
The two web apps sat on `net8.0` for a release cycle with a comment calling it "capped by Bolero's
latest dependency group" — accurate when written, and then quietly wrong once Bolero 0.25 added a
`net10.0` group. A pinned framework justified by a dependency is worth re-checking against the NuGet
page rather than trusting the comment, including this file's own comments.

Two things made that upgrade a non-event, and both are worth checking before budgeting time for the
next one:

- **Bolero's upgrade guide is written for server-hosted projects.** `RequiresAspNetWebAssets`, the
  `UseBlazorFrameworkFiles` ordering, `MapStaticAssets`, `StaticWebAssetsLoader` — none of it applies
  to a standalone WebAssembly app (`Microsoft.NET.Sdk.BlazorWebAssembly`, no server project, no
  `Startup.fs`), which is what both apps here are.
- **The 0.25 API break is confined to `Bolero.Templating`.** Template event handlers and bindings
  gained `Task`/`Async<unit>` overloads, which can need a type annotation to disambiguate. Nothing here
  uses the template type provider — the views are all HTML DSL — so `grep -r "Bolero.Templating\|Template<"`
  returning nothing was the whole compatibility check.

## Plotly.NET / Plotly.js notes

- **A subplot grid's *shape* and its *size* are independent settings** — `Chart.Grid(rows, cols)`
  controls how many subplots exist and must match the actual number of traces/subplots given to it;
  `Chart.withSize(width, height)` controls how much total space the figure gets, and doesn't have to
  scale with `rows`/`cols`. Fixing the size at the *maximum* possible grid footprint while letting
  `Chart.Grid`'s row/column counts still track the current (possibly smaller) selection means whatever
  *is* selected stretches to fill that fixed space, instead of the whole figure shrinking every time
  something's deselected. See `quadMulti` in `TouchstonePlot.fs` — always sized for the full 2×2 quad
  regardless of how many of the (up to 4) parameters are actually selected.
- **Collapsing several traces to one legend entry**: give every trace that
  belongs together the same `legendgroup`, set `showlegend = false` on all
  but one representative trace per group (renamed to just the shared label,
  e.g. the filename instead of "filename S11"), and set
  `layout.legend.groupclick = 'togglegroup'`. Clicking that one entry then
  hides/shows every trace in the group at once, across subplots too — not
  just the single trace the entry happens to be attached to. Done entirely
  as a post-processing step over the figure JSON in `interop.js`
  (`_dedupeLegendByFile`), not in the F# chart-building code, since it only
  needs the trace names Plotly.NET already produces.
- **Client-side-only trace state doesn't survive `Plotly.react` with new
  data.** Toggling a trace's `visible` via `Plotly.restyle` (e.g. a custom
  "hide this file" button outside Plotly's own legend) only changes the
  live chart object — the next `Plotly.react` call with freshly-serialized
  JSON from F# has no idea that visibility choice was ever made, and resets
  it. Re-apply any such client-only state every time new figure JSON comes
  in, not just when the user makes the choice. See `_hiddenFiles` /
  `_applyHiddenFiles`, applied inside `renderChart` itself in `interop.js`.
- **A redraw doesn't only drop client-side state — it also drops the DOM nodes your own events hang
  off.** Legend hover (`_bindLegendHover`) has no Plotly event to ride on: there's
  `plotly_legendclick`, but no `plotly_legendhover`, so it works on the legend's DOM directly. Every
  draw rebuilds that DOM, *including the `Plotly.restyle` the hover handler itself issues* — the entry
  under the pointer is detached mid-hover, and its later `mouseout` fires on a node with no parent
  chain left, so a listener delegated from the chart div never sees it. Symptom: the highlight applied
  on the first hover and then never cleared. Delegation fixes rebinding, not this. Resolving the target
  on `mousemove` does, because a `mousemove` always arrives on a node that is currently in the
  document — with a same-value guard so it still costs one restyle per actual change, plus a
  `mouseleave` bound on the div itself for the pointer leaving the chart entirely, where no further
  `mousemove` arrives. Reach for `mousemove` over `mouseover`/`mouseout` for anything hovering over
  Plotly-owned DOM that the handler then restyles.
- **`Plotly.react` keeps a reference to the trace objects handed to it, so a "kept copy" of the figure
  is not a copy.** `_lastFigures` exists so a theme change can redraw without new data from .NET, and
  reading a per-trace baseline (width, opacity) back out of it looks like the careful alternative to
  hardcoding defaults. It is the opposite: `Plotly.restyle` writes into those very objects, so after
  one highlight the stored figure already held the highlighted values — restoring "the baseline" then
  restored the highlight, and the reset became a silent no-op that cost a second debugging round.
  Restyle back to literal defaults instead (`opacity: 1`, `'line.width': null`, where null asks Plotly
  for its own default) unless something genuinely needs preserving, and treat `_lastFigures` as live
  state rather than a snapshot.
- **`plotly_legendclick` is chart-local — it does not know about your other
  charts.** Plotly's own default legend-click behavior restyles only the one
  chart the clicked legend belongs to. If several separate `Plotly.react`-ed
  divs are meant to share one logical "hide this file" state (as every chart
  here does, via `_hiddenFiles`), a plain legend click desyncs it: the
  clicked chart's trace hides, everything else doesn't, and since
  `_hiddenFiles` itself never finds out, the hidden state doesn't even
  survive that one chart's next re-render either. Fix: `el.on('plotly_legendclick', fn)`
  where `fn` does the real work itself (here, calling the same
  `_toggleFileHidden` the file-list swatch already uses) and `return false`
  to cancel Plotly's own built-in restyle — see `_bindLegendClick` in
  `interop.js`.
- **Making a shape draggable (`layout.shapes[i].editable`) needs a second,
  chart-wide permission too, and a shape that's perfectly axis-aligned
  silently never drags at all.** Two separate gotchas found wiring up the
  TDR gate's on-chart drag handles:
  1. A shape's own `editable: true` only gets Plotly to recognize a grab on
     it (suppressing the plot's normal box-zoom drag underneath) — actually
     committing the resulting position change also needs
     `config.edits.shapePosition = true` on the chart itself, or the drag is
     intercepted but never applied (grabbable, but doesn't move). See
     Plotly's own shape reference: "`editable`... has no effect when the
     older editable shapes mode is enabled via `config.editable` or
     `config.edits.shapePosition`" — i.e. that broader config *is* the
     "older editable shapes mode," and shape-level `editable` is really just
     a narrower way to opt in to the same thing.
  2. Separately, a shape whose `x0` exactly equals `x1` (or `y0` equals
     `y1` — a perfectly vertical or horizontal line) hits a real plotly.js
     hit-detection bug: editable dragging never engages at all, regardless
     of the config above (confirmed via the R wrapper hitting the identical
     underlying plotly.js code — ropensci/plotly#1532). A visually-
     imperceptible slant (offset `x0`/`x1` by something like `1e-6`) sidesteps
     it; read the position back out as the midpoint of `x0`/`x1`, not `x0`
     alone, so the epsilon never surfaces downstream. See `gateBoundaryShapes`
     in `TouchstonePlot.fs`.
- **Plotly can silently replace a graph div's internal event emitter
  (`gd._ev`), orphaning any listener bound with a "bind once ever" guard.**
  Observed here specifically when a shape's presence changes the shapes
  count (e.g. a gate first appearing) — the *div* stays the same DOM
  element, but `_ev` becomes a new object, so a listener attached to the old
  one goes silently dead with no error. The same thing happens when a chart
  drawn while its `<details>` section was still collapsed (0×0) gets resized
  on first expand (`Plotly.Plots.resize`) — a code path that doesn't go
  through `renderChart` at all, so `renderChart`'s own rebind-every-render
  never runs for it either. The robust pattern: rebind on *every* occasion
  the emitter could plausibly have been replaced (every `renderChart` call
  *and* every collapsible-section expand), calling `el.removeAllListeners(eventName)`
  first so a render that *didn't* get a fresh emitter doesn't accumulate
  duplicate listeners. Diagnosed by comparing a tagged marker on `gd._ev`
  across renders and directly inspecting `gd._ev._events[eventName].length`
  — real mouse/pointer drag gestures can't be simulated with synthetic
  events (Plotly's drag handling needs trusted browser events), so this had
  to be debugged via `gd.emit(...)`/`Plotly.relayout(...)` and listener
  introspection instead of an actual click-and-drag.

## Performance

- Blazor WASM runs **interpreted by default** (no AOT) — .NET IL is executed instruction-by-instruction
  by a WASM-compiled interpreter, not compiled to native WASM ahead of time. Measured directly in this
  project: the same parsing/downsampling code took ~16s in the browser vs. near-instant via
  `dotnet fsi` natively, for two real 11,000-point VNA files.
- AOT compilation (`<RunAOTCompilation>true</RunAOTCompilation>`) would close much of that gap for
  CPU-bound code, at the cost of a much longer publish build and a larger shipped bundle. Requires
  `dotnet workload install wasm-tools` (not installed as of this writing) and gets applied only to
  Release/publish builds — get the user's explicit go-ahead before installing new tooling like this.
  This is the one remaining untried performance lever, and it should stay a step of its own: bundling
  it with anything else (a framework bump, say) makes a change in load time unattributable.
- **Prefer lazy over eager for anything expensive that isn't always needed.** `ChartResult.Csv` is a
  `unit -> string` thunk, not a pre-built string, specifically because building it (a full string per
  data point) on every render — even though the download button is clicked rarely — was measurably
  wasted work. Look for the same shape before assuming "just compute it upfront" is fine in a WASM
  context.
- **A comparator's cost is multiplied by however many times the sort runs — and here the sort runs
  once per message, not once per batch.** `FileDropped` re-sorts all of `model.Files` on every
  individual file: files arrive one message at a time and their async `FileReader` reads can complete
  out of order, so sorting on arrival is the only way to get an order that doesn't depend on read
  timing. That makes a batch drop O(n² log n) comparisons, not O(n log n). The first `naturalCompare`
  looked entirely reasonable in isolation — two `Regex.Matches` calls, two intermediate lists,
  `BigInteger.Parse` per digit run — and still measured (native, `dotnet fsi`, best of three) 107 ms
  of *name comparing* for a 50-file drop and 2.2 s for 500 files, against roughly 2 s to actually
  parse those same 500 files: sorting had become as expensive as the work it was ordering, which
  matters now that a dropped folder is walked recursively. Rewritten as a single in-place pass over
  both strings (no regex, no intermediate lists, no `BigInteger`), the same 500-file drop spends
  23 ms — ~100x less per comparison. Under the WASM interpreter both sides scale up, so the ratio is
  what carries over. Before optimizing the obviously heavy work (parsing, downsampling), check what
  the *cheap-looking* helper is being called n² times.

- **Memoize on array identity, and keep the identity stable.** The TDR pipeline caches per
  reflection-coefficient array (`ConditionalWeakTable` in `TouchstonePlot.fs`: impedance curve, unwindowed
  impulse response, gated responses per gate) and the Kaiser taper per bin count; `State.okFiles` keeps a
  windowed file's copy stable while its window is unchanged, or those caches would see new arrays on every
  render. Measured natively (Release, 5 files × 11,001 points, all charts): first render 485 → 345 ms, one
  TDR-gate drag step 326 → 205 ms, magnitude CSV 94 → 55 ms; JSON and CSV output byte-identical before and
  after across all 30 benchmarked charts. What remains of a gate-drag step is mostly Plotly.NET serializing
  the TDR figure (16,384 points per trace), which the gate lines force on every move. Two traps when
  benchmarking this: chart JSON differs between processes unless `setFileOrder` is called first (the
  fallback color uses `hash` of the file name, which .NET randomizes per process), and repeated calls on the
  same parsed files measure the warm caches — parse fresh files per iteration for a first-render number.

## F# style

- **Discriminated unions, never enums.** Consistent across this codebase (`Parameter`, `ChartKind`,
  `DisplayMode`, `Format`, ...) — keep it that way.
- **`sprintf`, not string interpolation (`$"..."`).** Consistent throughout; avoids the whole class of
  interpolated-string compiler warnings by not using the feature, rather than working around it case
  by case.
- **Function size**: aim for 10–25 lines. A sequential parser with real accumulated mutable state (see
  `Touchstone.parse`, ~107 lines) is a legitimate exception; a Bolero view-tree composition function or
  an Elmish lifecycle handler mixing several unrelated concerns is not — split those into named pieces.
  `Web/Main.fs`'s `OnAfterRenderAsync` (~140 lines) and `Web/View.fs`'s `renderView` (~175 lines) are
  known current violations in this codebase, flagged for cleanup, not a pattern to copy into a new
  project.
- **`private` by default** inside a module; only the handful of functions a caller (CLI or Web)
  actually needs are public. See `TouchstonePlot.fs` — most of it is `private` chart-building plumbing
  behind a handful of public `*Chart` / `*ChartMulti` entry points.
- Types and functions both live in the same `module X.Y` per file — no separate `namespace` + nested
  `module` split. Deliberate for a project this size; don't introduce that split without a concrete
  reason to.

## Testing / verification

No automated test suite exists yet (no Expecto, no test project). The stripline math is the exception
to "no verification story": `StriplineFdm.fs` is a from-first-principles numerical cross-check of the
closed forms in `Stripline.fs`, validated to <0.1 % against Cohn's exact solution, and exposed in-app
as the "Verify numerically (FDM)" button. Verification for the web frontends has otherwise been
entirely through the Preview MCP tools: drag-and-drop synthetic and real files via `preview_eval`,
then check via `preview_screenshot` / `preview_inspect` / `preview_console_logs`. Notes for next time:

- `preview_eval` has a hard ~30s timeout — for WASM work that can legitimately take longer (large real
  files), poll with short repeated calls instead of one long blocking `await`/`setTimeout`.
- The browser tab (and its cache) persists across `preview_stop`/`preview_start` cycles — after any
  change to `interop.js` or `index.html`, navigate with a cache-busting query
  (`location.href = '/?cachebust=' + Date.now()`) before trusting what's rendered.
- Check for a stray `dotnet ... blazor-devserver.dll` process already holding the port before assuming
  `preview_start`'s "port in use" error means something else is wrong.
- **Simulating a click on a Plotly legend entry**: a synthetic click on the visible `.legend .traces`
  group doesn't trigger Plotly's own handler. Target the (invisible) `.legend .legendtoggle` hit-area
  element instead — that's what Plotly actually binds the click listener to.
- **Simulating a drag of an editable Plotly shape**: the shape's visible path is *not* the drag target.
  Plotly renders each editable shape as two siblings in `g.shapelayer` — a `g.shape-group`
  (`pointer-events: none`, holding the path and, if present, `g.shape-label`) and an unclassed `g`
  (`pointer-events: all`) holding the drag path plus two `circle.cursor-grab` endpoint handles. Dispatch
  `mousedown` on `g.shapelayer > g:not(.shape-group) > path`, then `mousemove` on `document`, then
  `mouseup`; targeting the visible path silently does nothing, which reads exactly like a broken drag.
  Holding the drag open across several `mousemove`s is also the only way to observe mid-drag state — it
  is what showed that a shape label's `texttemplate` recomputes on every move while the app-side value
  is still the pre-drag one.
- **`gd.emit('plotly_relayout', {...})` only fires the notification — it doesn't mutate `gd.layout`
  the way a real drag or an actual `Plotly.relayout(gd, {...})` call does.** Fine for testing a
  listener's own logic in isolation (it still receives the event), but any assertion that reads
  `gd.layout.shapes[...]` afterward to check "did the position actually change" needs the real
  `Plotly.relayout(...)` call, not a bare `emit`, or it'll look like nothing happened when the listener
  logic was actually fine — cost real debugging time chasing a "bug" that was really just this
  distinction.
- **A `<details>` section that starts collapsed needs to actually be opened before testing anything
  inside it, including via `document.elementFromPoint`.** A collapsed section's content is 0×0/hidden,
  so `getBoundingClientRect()` on an element inside it can still return a stale-looking but real
  rectangle while `elementFromPoint` at that same rectangle's center returns nothing — the mismatch is
  the tell that the section is actually still closed, not that click simulation is broken.
- **Checking axis labels means reading `chartDiv.layout.xaxis.title`/`.yaxis.title` (and `xaxis2`,
  `yaxis2`, ... per subplot after `Chart.Grid`) live in the browser, not just reading the F# chart-
  building code.** A source-level read of `quadMulti` in `TouchstonePlot.fs` looked complete — each
  subplot had a `Chart.withYAxisStyle` call — but only the *rendered* layout showed the X axis had no
  title at all, since nothing ever called the X-axis equivalent for it. `preview_eval` returning
  `Object.keys(layout).filter(k => k.startsWith('xaxis') || k.startsWith('yaxis'))` mapped to their
  `.title` is a quick way to audit every axis on a chart at once, across every subplot Plotly.NET's
  `Chart.Grid` numbered.
- **A stubbed Plotly only ever tests the assumptions you built into the stub.** The Node-level tests
  for the legend-hover highlight passed through both of the Plotly bugs above, because the fake
  `Plotly.restyle` didn't write back into `el.data` and `_lastFigures` held a genuine copy — exactly
  the two assumptions the code was wrong about. They catch it now: the stub mutates the trace objects,
  the stored figure shares them, and the assertions read values back off the traces instead of
  comparing the restyle payload. When a stub stands in for a library, mirror the behavior being
  depended on, not the behavior being expected.
- **For Plotly interaction bugs, get to a real browser before reasoning a third time.** Two rounds of
  careful reasoning produced two wrong diagnoses of the stuck highlight; a throwaway harness — real
  `plotly.js` from npm, a page mimicking what F# hands `renderChart`, Playwright driving
  `page.mouse.move` across a legend entry and away, and reading `el._fullData[...].opacity` back —
  showed the actual cause on the first run. Cheap to build, and it exercises the real legend DOM and
  the real restyle semantics that no stub reproduces. (Only in a sandbox with a Node toolchain, which
  this project deliberately doesn't have — see "Why Bolero, not Fable" — and an alternative to the
  Preview MCP route above, not a replacement for it.)
- **`dotnet fsi` on the pure files is the cheapest verification available, and the dependency-free
  files exist partly so it stays possible.** `Touchstone.fs`, `PortMap.fs`, `LimitTest.fs`, `Ild.fs`
  and `Stripline*.fs` need no package restore at all: `#load` them in a `.fsx`, assert against known
  values, run. The N-port port-mapping logic was verified this way before a single chart or view
  touched it — ~200 assertions, including structural ones worth more than the individual cases (the
  four groups partition the S-matrix exactly, `groupOf` is symmetric in i/j, `displayOrder` is a
  permutation of the whole matrix at every port count, every default selection is a subset of what its
  section offers). Reach for this before reasoning about port arithmetic twice.
- **A narrow stub can put a non-pure file under `fsi` too — stub only what it actually calls.**
  `Web/State.fs` depends on `TouchstonePlot.fs` and therefore on Plotly.NET, but it only calls five
  functions from it. A 10-line stub module with those five signatures, loaded between the real
  `LimitTest.fs` and the real `State.fs`, type-checks State.fs in full and lets the real `update`
  function be exercised message by message. That caught nothing here, but it did prove the new
  port-count/layout helpers against the real Model — worth the ten lines every time the update
  function grows. (Note the stub caveat above: this is legitimate because the stubbed surface is pure
  data-shaping, not behavior the code depends on.)
- If this or a follow-up project adds Expecto: `dotnet run`, not `dotnet test`, is the right way to
  invoke it — but that's not set up anywhere in this repo yet.

## Workflow

- `web-frontend` is the default branch and where work happens.
- **Never commit without being explicitly asked** ("commit it") — held for every single feature across
  this whole project, no exceptions made.
- Claude does not push — the user pushes themselves after reviewing.
- Commit messages explain *why*, not *what* — the diff already shows what changed.
- Deploy is automatic: `.github/workflows/deploy-pages.yml` publishes **both** web apps to GitHub Pages
  on every push to `web-frontend` — the Touchstone app at the site root, the stripline calculator
  copied into `wwwroot/stripline/`. Two Pages-specific fixups live in the workflow and are load-bearing:
  each SPA's `<base href>` is rewritten to its project-site subpath (`/<repo>/`, `/<repo>/stripline/`),
  and a `.nojekyll` file stops GitHub's Jekyll processing from silently dropping the `_framework/`
  folder (leading underscore) that the WASM runtime lives in.

## Worth understanding before extending this further

A few concepts that came up and are worth being comfortable with, not just pattern-matching around:

- **Elmish/MVU** (Model–View–Update): one immutable `Model`, a closed `Message` union, a pure
  `update: Message -> Model -> Model`, and a `view` function re-run on every state change.
  `Web/State.fs` + `Web/View.fs` is the whole pattern in under 800 lines combined — worth reading end
  to end once rather than pattern-matching against it piecemeal.
- **LTTB (Largest-Triangle-Three-Buckets) downsampling** (`TouchstonePlot.fs`, `lttb`): why it's used
  instead of naive every-Nth-point decimation (it preserves narrow resonances/notches a naive stride
  would skip right over), and its single-pass, O(n) shape.
- **Why AOT matters for WASM specifically** — see Performance above; worth actually understanding the
  interpreter-vs-ahead-of-time-compiled distinction rather than treating "enable AOT" as a magic flag
  to flip later.
- **The Blazor stale-DOM-value diffing bug** above — this class of bug (rendered value unchanged, but
  live DOM changed by the user) will resurface in any Blazor project with typed/transformed input;
  recognizing it fast saves real debugging time.
- **Port layout is stated, never inferred** (`PortMap.fs`, `Model.PortLayouts`): a Touchstone file
  says how many ports it has and nothing about which face which, so which Sij is a through path,
  near-end crosstalk or far-end crosstalk is not derivable from the file. It is therefore a per-file
  setting with *deliberately no default*: guessing would relabel someone's crosstalk as insertion loss,
  which is worse than withholding the Through/NEXT/FEXT groups and the Group Delay section until it's
  been stated. 1- and 2-port files need no statement (nothing to lay out / both layouts agree), which
  is why the everyday 2-port workflow never sees the switch. Anything that *orders* the full matrix may
  fall back to a layout (both cover every parameter, only the sequence differs — `State.orderingLayout`);
  anything that *names* a path may not.
- **Opt-out group-sync pattern**: when several items can be optionally kept in sync (here, each file's
  frequency-range slider — see `LoadedFile.FreqRangeLinked` / `SetFreqRange` in `State.fs`), a single
  global "linked" flag forces all-or-nothing. A per-item bool instead, combined with a small rule —
  *"always update the edited item itself; also update every other item if **both** the edited item and
  that other item are flagged as linked"* — lets any item opt out individually without a bigger
  architecture change. Compact enough to reach for whenever "sync some things, but not necessarily all
  of them" comes up again.
- **Numerical differentiation amplifies whatever noise is already in the input.** Group delay is
  `-1/(2π) · dφ/df`, a numerical derivative of measured phase — any measurement jitter gets amplified by
  it, worse with finer frequency steps (smaller `df` divisor). This isn't a bug to chase; it's inherent
  to differentiating real data. It gets *more visible*, not worse in absolute terms, once a shared trend
  is subtracted out (e.g. deviation-from-mean mode) — removing the common part shrinks the y-axis range
  the noise has to compete with. Recognize this shape (small-signal noise dominating a plot right after
  a "subtract the mean/trend" step) before assuming the subtraction logic itself is wrong.
- **Verify a smoothing/filter library with a spike-response test before trusting it.** The first NuGet
  package tried for Savitzky-Golay smoothing here (SignalSharp 0.1.10) looked right on paper (MIT, pure
  managed, clean API) but its `Apply` was silently a no-op for every interior point — a single-sample
  spike passed straight through unchanged instead of spreading across the window. A pure quadratic
  input (should reproduce exactly) or a single spike (should visibly spread/attenuate, not persist) are
  cheap, fast sanity checks that would catch this class of bug immediately; a "smoothed vs. original,
  do the numbers look plausible" glance would not have. Ended up hand-rolling the well-known window=7
  quadratic coefficient table instead (see `smoothed` in `TouchstonePlot.fs`) rather than trust an
  unverified small community package.
- **Windowing a one-sided, DC-anchored spectrum needs a DC-preserving taper, not a textbook symmetric
  window.** TDR's impedance step response (`tdrImpedance` in `TouchstonePlot.fs`) first came out wrong —
  collapsing back to 0 right after the transient instead of holding at the true plateau — because a
  plain Hann window (zero at *both* ends by construction) zeroed the spectrum's DC bin, and DC content is
  exactly what a step response's plateau height is carried by. The ringing this kind of window is meant
  to suppress actually comes from the hard cutoff at the *high*-frequency end (fMax), not from DC, so the
  fix is a taper that's unity at DC and only descends toward Nyquist — see `kaiserTaper`, the
  DC-preserving outward half of a symmetric Kaiser window (tunable ringing-vs-rise-time tradeoff via
  β, fixed at 6 here). Diagnosed by bisecting the pipeline stage-by-stage against a synthetic 50Ω→75Ω
  step at a known delay until windowed vs. unwindowed runs disagreed — the same "validate with synthetic
  ground truth" discipline as the Savitzky-Golay case above, just applied to a whole pipeline instead of
  one function.
- **FFT time-domain resolution in this kind of "lowpass equivalent" reconstruction is fixed by the
  highest frequency in the spectrum, not by the FFT length.** In `tdrImpedance`, `dt = 1/(2·fMax)`
  algebraically regardless of `nFft` — increasing `nFft` only extends how far out in time the result
  goes (more room before wraparound aliasing), it does not sharpen the step edge. Reach for more
  *measured* bandwidth (higher fMax), not a bigger FFT, if finer time resolution is ever needed.
- **A measured |S11| is not the near-end |Γ1| — its far-end echo beats against it at the ripple's own
  period.** The ILD envelope (`Ild.envelopePp`) needs each end's reflection on its own. Fed the raw,
  ungated |S11|/|S22| of a synthetic two-reflection line (|Γ| = 0.1 both ends), it flagged 189 of 1601
  points of a ripple it had generated itself: wherever the echo cancels the near-end term, |S11| dips below
  |Γ1| and the envelope pinches under the real ripple. "Ungated contains both ends, so it's conservative"
  was the intuition, and it is wrong pointwise. The fix is either the TDR gate (isolates the near end) or,
  ungated, |S11|'s running maximum over one ripple period (`Ild.upperEnvelope`, period `1/(2τ)` with τ from
  a straight-line fit of S21's unwrapped phase) — never below |Γ1|. Same lesson as the windowing cases
  below: check a bound against synthetic ground truth it should hold for *exactly*, not against a
  measurement where "a few points over" looks plausible.
- **"No higher-order fit terms, they absorb the ripple" was a rule of thumb, and real cables broke it.**
  The ILD fit started as `a0 + a1·√f + a2·f` only. On 11 real 20 GHz coax assemblies every one failed the
  RL envelope below ~0.3 GHz, and every one showed the same smooth +0.04 dB bow there — not ripple. The
  tell was `a0` ≈ −0.045 dB on all of them: loss at DC, which a cable doesn't have. Their loss grows
  faster than linear near 20 GHz, the 3-term fit bent to follow it, and the misfit landed at the low end,
  where the envelope (|Γ| ∝ f for a small discontinuity) is narrowest. Raising f_min didn't help — the
  bow just moved to the new lower edge, which is how to tell a model error from low-frequency physics.
  Adding `a3·f²` put `a0` at ≈ 0 and no point failed. A parabola can only absorb ripple whose period is
  comparable to the fit range; those cables span ~60 periods, so the table shows the count
  (`Ild.ripplePeriodsInRange`) and flags under 10. Read a fit's coefficients for physical sense before
  trusting its residual.
- **lttb downsampling is a per-chart judgment call, not something to apply uniformly to every trace.**
  It was already skipped for small first-class datasets before, but got added by default to a new TDR
  chart out of habit — worth reconsidering, since TDR's native point count (2048, fixed by the FFT
  length) is nowhere near the thousands-of-points regime lttb exists for. Downsampling a chart whose
  whole point is being zoomed into (to see a step's sharpness/ringing) is actively counterproductive:
  lttb picks points by whole-curve significance, so a zoomed-in view shows the straight lines between
  *those* points, not a locally accurate curve — it looks jagged exactly where users look closest.
- **A window built for one purpose can silently contaminate a second use of the same pipeline stage.**
  TDR gating (`tdrGatedResponse` in `TouchstonePlot.fs`) forward-FFTs a gated impulse response back to a
  frequency response, and at first reused `tdrImpedance`'s Kaiser-windowed impulse response to do it. That
  window exists to smooth the *displayed step response* — a legitimate, one-way use — but baked its own
  high-frequency roll-off straight into the round-tripped reconstruction, caught by a sanity test that
  gates *nothing* (the full record) and checks the result reproduces the original spectrum: it didn't,
  until `tdrGatedResponse` was given its own unwindowed impulse response (`tdrOneSided` factored out and
  shared, `tdrImpulse` takes the taper as a parameter so each caller picks its own). Any time a
  time-domain/frequency-domain round trip reuses a windowed intermediate built for a *different*,
  one-directional purpose, check whether that window's effect actually survives being transformed back —
  it usually does, silently.
- **A finite-difference grid must land exactly on material boundaries, or the geometry error swamps
  the discretization error.** In `StriplineFdm.fs`, naive uniform-grid rasterization of a thin trace
  put several percent of *geometry* error into the capacitance — and worse, an error that jumped
  between resolutions instead of extrapolating away, defeating Richardson extrapolation entirely. The
  fix is a tensor-product grid built from per-axis zones whose boundaries sit exactly on the conductor
  faces and the dielectric interface; only then does solving at two resolutions and Richardson-
  extrapolating work, with the spread between them doubling as an honest grid-uncertainty estimate.
- **Expensive numeric solves in interpreted WASM should be on-demand, not live.** The FDM verification
  (four Laplace solves, seconds each under the interpreter) runs on a button press and is invalidated
  by any input edit (`FdmState` in `StriplineCalc/State.fs`) — recomputing it on every keystroke like
  the cheap closed-form result would freeze the UI. Same underlying reality as the Performance section
  above; this is the interaction-design consequence.
- **Load-order colors and stable-per-file colors are mutually exclusive — pick one deliberately.**
  Each file's trace color was originally `filePalette.[hash filename % 8]`: the same file kept the
  same color forever, but the assignment was arbitrary, and the file list's order said nothing about
  which color a file would get. It is now the file's *position* in the (naturally sorted) load order,
  via `TouchstonePlot.setFileOrder` / `fileColor`, over a 16-entry palette — the DIN 47100 core-color
  sequence (Weiß, Braun, Grün, Gelb, Grau, Rosa, Blau, Rot), doubled into a lighter twin tier so 16
  overlaid files stay distinguishable. The cost was accepted knowingly: removing an earlier file now
  shifts every later file's color. Don't "fix" that symptom by reintroducing a hash — the two
  properties can't both hold, so it's a product decision, not a bug.
- **One function should own any derived presentation state that two views have to agree on.** The
  chart traces (built in `Main.fs`) and the file-list swatches (`View.fs`) both need the same
  file→color mapping, and they're computed at different points in the render cycle — independently
  derived, they would drift apart for a frame or worse. So `okFiles` in `State.fs`, the single
  list-of-plottable-files function both already call, refreshes the order registry as a side effect;
  any consumer that goes through it inherits the same mapping for free. The flip side is an ordering
  constraint that isn't visible from the type signature: `View.fs` computes `okFiles model` *before*
  rendering the swatches for exactly this reason. If that side effect ever moves, both call sites
  need re-checking together.

---

## General F# conventions (apply once this needs an API, database, or test suite)

Carried over from a wider team template. None of it is exercised by this project today — no API layer,
no database, no test project — but keep it as reference for if a follow-up project grows one.

### List literals mixing `match`/`if` need explicit layout
```fsharp
// ❌ offside-rule errors
let items = [
    match value with
    | Case1 -> "a"
    if cond then "b" else ""
]

// ✅
let items =
    [ match value with
      | Case1 -> "a"
      if cond then "b" else "" ]
```

### `match` in a `let` binding: put `match` on its own line
```fsharp
// ❌ offside error
let result = match x with
    | A -> 1

// ✅
let result =
    match x with
    | A -> 1
```

### A nested `match` swallows the outer match's remaining cases
An inner `match` with no parentheses extends as far as it can, so any `|` case written after it is
parsed as a case of the *inner* match, not the outer one:
```fsharp
// ❌ the two `| None` cases below belong to the INNER match on `groupOf ...`.
//    The outer match on `layout` is left with only `Some l`, so it throws at
//    runtime for `None` — and the compiler only says "rule never matched" and
//    "incomplete pattern match", which is easy to read past.
match layout with
| Some l ->
    match groupOf l ports (i, j) with
    | Some g -> label g
    | None -> "unclassified"
| None when i = j -> "reflection"
| None -> "layout not stated"

// ✅ flatten it: compute the inner result into a binding first, then match once.
let group =
    match layout with
    | Some l -> groupOf l ports (i, j)
    | None -> if i = j then Some Reflection else None

match group with
| Some g -> label g
| None when layout.IsNone -> "layout not stated"
| None -> "unclassified"
```
A nested `match` is only safe as the outer match's **last** case (as in `State.paramOrderFor`). Anywhere
else, flatten or parenthesize. This bites hardest in a project that can't be compiled here: the failure
is a runtime `MatchFailureException` in exactly the branch the feature exists for.

### Types in namespaces, functions in modules
For larger multi-file solutions: domain types/contracts at namespace level for shared accessibility,
implementation logic in modules. (This project deliberately doesn't do this split — see F# style above.)

### API error handling
If an API layer is added: every call returns `Async<Result<T, string>>`; never `failwith` in an API
implementation, always `Error "description"`. Client side: `match! api.call() with | Ok v -> ... | Error e -> ...`.

### Services as records, not classes
```fsharp
// ❌ not idiomatic F#
type DataService(provider: IProvider) =
    member _.process data = ...

// ✅
type DataService = { process: Data -> Async<Result<Output, string>> }
let createDataService (provider: IProvider) : DataService =
    { process = fun data -> async { ... } }
```
Exception here too: a type that *must* be a class for framework reasons (e.g. Bolero's
`ProgramComponent`) isn't a violation of this — it's not a hand-rolled service, it's satisfying a base
class contract.

### Expecto testing
`dotnet run`, not `dotnet test` (Expecto's filtering/output don't work right under `dotnet test`).
Always `testCaseAsync`, never `testCase` + `Async.RunSynchronously` (blocks threads, can deadlock).

### String interpolation compiler warnings
Avoid `$"..."` with embedded `if`/complex expressions inside single/verbatim-quoted strings (warning
3373) — use a `let` binding first, or a triple-quoted string. Escape literal `%` as `%%` when a format
specifier is also present (warning 3376). This project sidesteps the whole category by using `sprintf`
instead of string interpolation everywhere — consider doing the same in a new project rather than
managing these case by case.

### Security: parameterized queries
If a database is added: never build query strings via interpolation; always use parameterized query
APIs (`.WithParameter("@x", value)` or equivalent) to avoid injection.

### Naming
Never bake implementation-phase references ("Phase1", "Phase2") into file/type/function names or
comments — they lose meaning once the phase is history. Name things after what they do.

### Logging
If structured logging is added: pass values as structured parameters (`Log.Information("... {Id}", id)`),
not pre-formatted into the message string.
