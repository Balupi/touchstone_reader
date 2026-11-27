/// Insertion Loss Deviation (ILD) of a through path against a physical coax
/// loss model, plus the ripple envelope the two end reflections allow.
/// Pure — no UI, no Plotly — so it can be exercised from `dotnet fsi`, same
/// as LimitTest.fs and PortMap.fs.
///
/// Fit: S21_fit(f) = a0 + a1·√f + a2·f  [+ a3·f²]  (dB, f in GHz), least
/// squares over every point handed in. √f is the conductor (skin-effect)
/// loss, f the dielectric loss, a0 a frequency-independent offset. The f²
/// term (FitModel.SqrtLinearQuadratic) takes up loss that grows faster than
/// linear at the top of the band — surface roughness, a tan δ rising with
/// frequency. Without it, a cable that has such loss bends the 3-term fit:
/// on 11 real 20 GHz coax assemblies a0 came out at about −0.045 dB (loss at
/// DC, which no cable has) and the misfit surfaced as a smooth +0.04 dB bow
/// below 0.5 GHz — exactly where the envelope is narrowest, so every point
/// there failed it. With f², a0 fell to ≈ 0 and no point failed. f² can
/// only absorb ripple whose period is comparable to the fit range, so it is
/// safe when the range spans many ripple periods (see ripplePeriodsInRange;
/// those cables had about 60). With a0 in the model the residual's mean is
/// zero, so its RMS equals its standard deviation — the same number a VNA's
/// trace statistics would show on an ILD trace.
///
/// Envelope: two reflections Γ1, Γ2 at the ends of a line with one-way
/// transmission T produce a ripple of at most
///   pp = 20·log10((1 + x) / (1 - x)),  x = |Γ1|·|Γ2|·|T|²
/// (≈ 17.37·x dB for small x), centred on the smooth curve, so |ILD| should
/// stay within pp/2 (plus a margin, see `bound`). |T|² is taken from the fit, not the raw S21, or the
/// ripple would feed into its own bound.
module TouchstoneReader.Ild

open System

/// Where the envelope's |Γ1|, |Γ2| come from. Gated takes S11/S22 through
/// the TDR section's time gate, which isolates the near-end transition.
/// Ungated can't take the measured |S11| as it is: the far end's echo rides
/// on it with the same period as the ripple, alternately adding to and
/// cancelling the near-end reflection, so at its nulls |S11| understates |Γ1|
/// and the envelope pinches below the real ripple. It takes the running
/// maximum of |S11| over one ripple period instead (see upperEnvelope), which
/// is never below |Γ1| — a bound that errs generous, never tight.
type EnvelopeMode =
    | EnvelopeOff
    | EnvelopeUngated
    | EnvelopeGated

/// Which loss model the fit uses.
type FitModel =
    /// a0 + a1·√f + a2·f
    | SqrtLinear
    /// a0 + a1·√f + a2·f + a3·f²
    | SqrtLinearQuadratic

/// Fit coefficients, dB with f in GHz. A3 is 0 for the 3-term model.
type IldFit =
    { Model: FitModel
      A0: float
      A1: float
      A2: float
      A3: float }

type IldStats =
    { Rms: float
      MaxAbs: float
      PeakToPeak: float
      /// Points where |ILD| exceeds the envelope's half-width plus the
      /// margin (see `bound`); None without an envelope.
      OverEnvelope: int option
      Points: int }

/// One row of the section's statistics table: one (file, parameter) curve.
type IldRow =
    { Label: string
      Param: string
      Fit: IldFit
      Stats: IldStats
      /// How many ripple periods 1/(2τ) the fit range spans; None when the
      /// delay can't be read from the phase. Below ~10 the f² term can start
      /// absorbing ripple.
      RipplePeriods: float option }

let private basis (model: FitModel) (fGHz: float) =
    match model with
    | SqrtLinear -> [| 1.0; sqrt (max 0.0 fGHz); fGHz |]
    | SqrtLinearQuadratic -> [| 1.0; sqrt (max 0.0 fGHz); fGHz; fGHz * fGHz |]

/// Solves the m x m system a·c = b by Gaussian elimination with partial
/// pivoting. None if it's singular (too few distinct frequencies).
let private solve (a: float[,]) (b: float[]) =
    let m = b.Length
    let a = Array2D.copy a
    let b = Array.copy b
    let mutable ok = true

    for col in 0 .. m - 1 do
        let piv = [ col .. m - 1 ] |> List.maxBy (fun r -> abs a.[r, col])

        if abs a.[piv, col] < 1e-12 then
            ok <- false
        else
            for k in 0 .. m - 1 do
                let t = a.[col, k]
                a.[col, k] <- a.[piv, k]
                a.[piv, k] <- t

            let t = b.[col]
            b.[col] <- b.[piv]
            b.[piv] <- t

            for r in col + 1 .. m - 1 do
                let f = a.[r, col] / a.[col, col]
                for k in col .. m - 1 do
                    a.[r, k] <- a.[r, k] - f * a.[col, k]
                b.[r] <- b.[r] - f * b.[col]

    if not ok then
        None
    else
        let c = Array.zeroCreate m
        for r in m - 1 .. -1 .. 0 do
            let s = b.[r] - (seq { r + 1 .. m - 1 } |> Seq.sumBy (fun k -> a.[r, k] * c.[k]))
            c.[r] <- s / a.[r, r]
        Some c

/// Least-squares fit of `s21Db` (dB, negative for a lossy line) over
/// `freqGHz` with `model`. None for fewer points than coefficients plus one
/// or a degenerate frequency set.
let fit (model: FitModel) (freqGHz: float[]) (s21Db: float[]) =
    let m = (basis model 1.0).Length

    if freqGHz.Length <= m || freqGHz.Length <> s21Db.Length then
        None
    else
        let a = Array2D.zeroCreate m m
        let b = Array.zeroCreate m

        for k in 0 .. freqGHz.Length - 1 do
            let phi = basis model freqGHz.[k]
            for r in 0 .. m - 1 do
                b.[r] <- b.[r] + phi.[r] * s21Db.[k]
                for c in 0 .. m - 1 do
                    a.[r, c] <- a.[r, c] + phi.[r] * phi.[c]

        solve a b
        |> Option.map (fun c ->
            { Model = model
              A0 = c.[0]
              A1 = c.[1]
              A2 = c.[2]
              A3 = if m > 3 then c.[3] else 0.0 })

let evalFit (f: IldFit) (fGHz: float) =
    f.A0 + f.A1 * sqrt (max 0.0 fGHz) + f.A2 * fGHz + f.A3 * fGHz * fGHz

/// Measured minus fitted S21, in dB, at every point. Positive means less
/// loss than the smooth curve.
let deviation (f: IldFit) (freqGHz: float[]) (s21Db: float[]) =
    Array.init freqGHz.Length (fun k -> s21Db.[k] - evalFit f freqGHz.[k])

/// Peak-to-peak ripple envelope (dB) at every point, from the two end
/// reflections' magnitudes (linear) and the fitted S21 (dB). x is clamped
/// below 1 so a pathological |Γ| ≈ 1 gives a large finite bound, not ∞.
let envelopePp (gammaIn: float[]) (gammaOut: float[]) (fitS21Db: float[]) =
    Array.init fitS21Db.Length (fun k ->
        let t2 = 10.0 ** (fitS21Db.[k] / 10.0)
        let x = min 0.999 (gammaIn.[k] * gammaOut.[k] * t2)
        20.0 * log10 ((1.0 + x) / (1.0 - x)))

/// The limit |ILD| is tested against: half the peak-to-peak envelope plus
/// `marginDb`. The margin is not optional decoration — the fit itself leaks a
/// few µdB to mdB of the ripple into its coefficients, so a physically exact
/// two-reflection ripple grazes pp/2 by that much at a handful of points, and
/// a real measurement adds de-embedding residue on top. A margin of 0 turns
/// those into false "over envelope" counts.
let bound (marginDb: float) (envPp: float) = envPp / 2.0 + marginDb

/// Running maximum of `ys` over a centred window of 2·halfWidth+1 points
/// (clipped at the ends). O(n·halfWidth), which for the ripple periods and
/// point counts of real sweeps is a few tens of thousands of comparisons.
let upperEnvelope (halfWidth: int) (ys: float[]) =
    if halfWidth <= 0 then
        Array.copy ys
    else
        let n = ys.Length

        Array.init n (fun k ->
            // The bounds are bound before the loop on purpose. Written inline
            // as `for q in max 0 (k - halfWidth) .. min (n - 1) (...)`, the
            // inlined max/min bind locals inside the range expression, which
            // trips dotnet/fsharp#20732: in an optimized build the F# compiler
            // (SDK 10.0.404, which the Pages workflow uses) reuses that local's
            // slot for the loop and this threw IndexOutOfRangeException in the
            // deployed app on every render — while the 10.0.1xx compiler here
            // produced correct code, so no local build or test could see it.
            let lo = max 0 (k - halfWidth)
            let hi = min (n - 1) (k + halfWidth)
            let mutable m = ys.[k]

            for q in lo .. hi do
                if ys.[q] > m then m <- ys.[q]

            m)

/// The line's one-way delay τ (s) from a straight-line fit of S21's
/// unwrapped phase against frequency, which is robust to the ripple itself
/// riding on the phase. None when it can't be read (too few points, or a
/// non-positive slope).
let oneWayDelay (freqsHz: float[]) (unwrappedPhase: float[]) =
    let n = freqsHz.Length

    if n < 3 then
        None
    else
        let mf = Array.average freqsHz
        let mp = Array.average unwrappedPhase
        let sxy = Array.fold2 (fun acc f p -> acc + (f - mf) * (p - mp)) 0.0 freqsHz unwrappedPhase
        let sxx = freqsHz |> Array.sumBy (fun f -> (f - mf) * (f - mf))
        let tau = if sxx > 0.0 then -sxy / sxx / (2.0 * Math.PI) else 0.0
        if tau > 0.0 then Some tau else None

/// How many ripple periods 1/(2τ) the frequency range spans.
let ripplePeriodsInRange (freqsHz: float[]) (unwrappedPhase: float[]) =
    oneWayDelay freqsHz unwrappedPhase
    |> Option.map (fun tau -> (freqsHz.[freqsHz.Length - 1] - freqsHz.[0]) * 2.0 * tau)

/// Half-width in points of a window spanning one ripple period: two
/// reflections a delay τ apart repeat every 1/(2τ) in frequency. 0 (no
/// widening) when the delay or the step can't be read.
let ripplePeriodHalfWidth (freqsHz: float[]) (unwrappedPhase: float[]) =
    let n = freqsHz.Length

    match oneWayDelay freqsHz unwrappedPhase with
    | Some tau when n >= 3 ->
        let step = (freqsHz.[n - 1] - freqsHz.[0]) / float (n - 1)

        if step <= 0.0 then
            0
        else
            let period = 1.0 / (2.0 * tau)
            min (n / 2) (int (ceil (period / 2.0 / step)))
    | _ -> 0

let stats (marginDb: float) (ild: float[]) (envelope: float[] option) =
    let n = ild.Length

    if n = 0 then
        { Rms = 0.0
          MaxAbs = 0.0
          PeakToPeak = 0.0
          OverEnvelope = envelope |> Option.map (fun _ -> 0)
          Points = 0 }
    else
        { Rms = sqrt ((ild |> Array.sumBy (fun d -> d * d)) / float n)
          MaxAbs = ild |> Array.map abs |> Array.max
          PeakToPeak = Array.max ild - Array.min ild
          OverEnvelope =
            envelope
            |> Option.map (fun env -> Array.fold2 (fun acc d e -> if abs d > bound marginDb e then acc + 1 else acc) 0 ild env)
          Points = n }

/// The statistics table as CSV, one line per row, same columns as the web
/// table plus the fit model and point count. Numbers in invariant culture
/// ("." decimal), like every other CSV this app writes; fields are quoted
/// only where a file name could break the format.
let rowsToCsv (rows: IldRow list) =
    let quote (v: string) =
        if v.Contains "," || v.Contains "\"" || v.Contains "\n" then
            "\"" + v.Replace("\"", "\"\"") + "\""
        else
            v

    let num (v: float) = v.ToString("R", Globalization.CultureInfo.InvariantCulture)

    let header =
        "File,Path,Fit model,ILD rms (dB),max |ILD| (dB),pk-pk (dB),Points over envelope,Points,"
        + "a0 (dB),a1 (dB/sqrt(GHz)),a2 (dB/GHz),a3 (dB/GHz^2),Ripple periods"

    let line (r: IldRow) =
        [ quote r.Label
          r.Param
          (match r.Fit.Model with
           | SqrtLinear -> "a0+a1*sqrt(f)+a2*f"
           | SqrtLinearQuadratic -> "a0+a1*sqrt(f)+a2*f+a3*f^2")
          num r.Stats.Rms
          num r.Stats.MaxAbs
          num r.Stats.PeakToPeak
          (r.Stats.OverEnvelope |> Option.map string |> Option.defaultValue "")
          string r.Stats.Points
          num r.Fit.A0
          num r.Fit.A1
          num r.Fit.A2
          (match r.Fit.Model with
           | SqrtLinear -> ""
           | SqrtLinearQuadratic -> num r.Fit.A3)
          (r.RipplePeriods |> Option.map num |> Option.defaultValue "") ]
        |> String.concat ","

    header + "\n" + (rows |> List.map line |> String.concat "\n")
