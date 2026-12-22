# VectorizeME

A clean-room bitmap → vector tracer: a PNG goes in, an SVG or EPS comes out. Written in
C#/.NET 8 with **zero third-party imaging or vectoriser dependencies** — no Skia, no
ImageSharp, no potrace. PNG decoding, quantisation, segmentation, contour tracing and
Bézier fitting are all implemented here.

```
PNG ──► downscale ──► alpha composite ──► quantise ──► segment ──► trace ──► fit ──► SVG/EPS
                              │              │            │          │        │
                         transparent      palette      ICM label   pixel    cubic
                         stays a hole     discovery      map       cracks   Béziers
```

## Projects

| Project | Target | Purpose |
|---------|--------|---------|
| `src/VectorizeME.Core` | `net8.0` | The pipeline: `Imaging`, `Palette`, `Segmentation`, `Tracing`, `Curves`, `Vectorizer`, `Export` |
| `src/VectorizeME.Cli` | `net8.0` | `trace` / `verify` / `probe` / `debug` commands |
| `src/VectorizeME.App` | `net8.0-windows` | WPF GUI: trace settings, live palette editor, tabbed views, export |

## Build & run

```bash
dotnet build VectorizeME.sln -c Release

# trace to SVG or EPS
dotnet src/VectorizeME.Cli/bin/Release/net8.0/VectorizeME.Cli.dll \
  trace logo.png logo.svg --auto --quality high

# measure fidelity against the source raster
dotnet src/VectorizeME.Cli/bin/Release/net8.0/VectorizeME.Cli.dll \
  verify logo.png --auto --quality high --render out.png

# GUI
src/VectorizeME.App/bin/Release/net8.0-windows/VectorizeME.App.exe logo.png
```

### CLI options

```
--colors N      palette size (implies --fixed)   --auto / --fixed
--quality q     low | medium | high | veryhigh
--smooth v      0..1 contour smoothness          (default 0.5)
--minregion N   drop regions smaller than N px   (default 4)
--corner v      corner sensitivity 0..1          (default 0.62)
--maxdim N      working resolution cap           (default 1600)
--removebg      drop background-coloured pixels
--strokes       enable the thin-stroke pass (line art)
--gradients     fit gradients/meshes to smooth regions   (on by default)
--no-gradients  disable shading fills entirely
```

Also `vme convert <in> <out.png>` (decode any supported input to PNG, so a JPEG can be inspected
losslessly), `vme probe <in>` (format, size, palette peaks) and `vme selftest` (see below).

## Pipeline stages

1. **Downscale** to `MaxDimension` with a box filter, so the tracer's cost stays bounded.
2. **Alpha handling** — partially transparent pixels are composited onto white (they trace as
   the colour they appear to be); pixels with `a < 8` get a dedicated label that is excluded
   from the palette and the export, which keeps holes exact.
3. **Quantisation** (`Palette`) — coarse 16³ RGB histogram → k-means++ seeding → Lloyd
   iterations → pixel-space refinement. With `--auto` the colour count is chosen by **measuring
   fidelity**, not by watching quantisation error plateau: a ladder of palette sizes is scored by
   painting the label map and comparing it against the source, and only the winner is traced
   (labelled "stage 3b" below).
4. **Segmentation** (`Segmentation`) — ICM over a 4-connected neighbourhood: each pixel prefers
   the palette colour that explains it but pays a smoothness cost scaled by the local gradient
   so real edges survive. Components smaller than `MinRegionPixels` are absorbed.
5. **Contour tracing** (`Tracing`) — every pixel contributes a unit edge wherever a 4-neighbour
   differs, and edges are chained into closed rings with a right-hand rule at 4-way junctions,
   which keeps diagonally touching regions distinct. Rings come out already wound for nonzero
   fill (interior on the right).
6. **Curve generation** (`Curves`) — three stages, see below.
7. **Export** (`Export`) — SVG 1.1 and EPS, both `nonzero` fill, cubic `C`/`curveto` plus
   straight `L` segments where the handle is degenerate.

### Curve generation

- **Staircase reduction** — 1-2-1 binomial passes that skip anchored corner vertices. This is
  the single biggest node-count saver; without it the fitter spends a node per staircase step.
- **Quadratic curvature prior** — minimise
  `E(x) = Σ wᵢ|xᵢ - pᵢ|² + λ Σ|xᵢ₋₁ - 2xᵢ + xᵢ₊₁|²` over the closed ring and solve the SPD
  system with conjugate gradients. Corners carry weight 40 so the prior cannot round them off.
- **Bézier fit** — RDP simplification, chord-length parameterisation, endpoint/tangent least
  squares, recursive split at the worst-error point, with handle clamping so an antiparallel
  tangent pair cannot ask for an enormous control point.

Two rules make the difference between "works" and "drifts":

- Corners are detected **once** on the raw trace and those exact indices are reused for both
  anchoring and piece splitting. Re-detecting on smoothed points feeds back on itself and makes
  quality non-monotonic in λ.
- Fit error is always measured against the **original** ring, never the smoothed copy — a
  shrinking prior otherwise scores itself perfectly.

### Line art

Line art originally scored 37.9% — and the cause was **not** line art at all. The outer ring of the
black layer fitted to **zero segments** (corner detection had fired on every vertex, so every piece
failed the minimum-length test), and `Vectorizer` silently dropped a ring whose fit came back
empty. With only the hole rings emitted, nonzero fill painted the *complement* of the ink: a black
background with white linework.

Two fixes, both in the fit path:

- `CurveFitter.FitWith` retries a ring as one smooth closed loop when the corner set yields
  nothing, and skips the minimum-length test for that single-corner case (its endpoints coincide by
  construction).
- `Vectorizer` falls back to a simplified **polyline** if a fit still returns no segments. A
  polygonal ring is better than a missing one, because a missing outer boundary inverts the fill.

Line art now scores **95.65%**, better than any stroke-based approach achieved.

### Optional: per-component stroke/fill pass

`Strokes.cs` remains available behind `StrokePass` (off by default, `--strokes` on the CLI, a
checkbox in the GUI). It splits each label into 4-connected components and routes thin ones to a
stroked centreline instead of a fill: two-level thickness test (component mean and per-chain, 8 px),
elongation `area/thickness² ≥ 2.5`, and a dominance test (thin components ≥ 60% of the label, so
anti-aliasing slivers inside a filled logo are not stroked).

It reaches 91.75%, which is why it is not the default. It was built to work around the ring bug and
is kept only for inputs where filling genuinely cannot represent the ink.

## User interface

The app is a three-column WPF window: settings and results on the left, canvas in the middle, palette
on the right.

Double-clicking the executable opens the window on an empty state — launching with no arguments is the
most common way in, and it used to fall through every startup branch, leaving a windowless process that
held the exe and blocked the next build.

**State is never contradictory.** With automatic colour count on, the Colours slider is disabled and the
value reads `Auto: 8` (the count actually used) instead of a stale slider number. The result panel has a
`Gradients` row that says `none found` when the option is on but every region failed the gates, so you
can tell the option ran rather than guessing from the picture. When the dominant palette colour is
near-white and covers most of the canvas, an inline hint offers *Remove background* with the hex and
share it found.

**The canvas is the point.** Scroll-wheel zoom about the cursor, drag to pan, `Fit` / `100%` buttons with
a live zoom indicator, and a transparency checkerboard drawn behind the image so white artwork is not
mistaken for canvas background. The Original view keeps the alpha channel for this reason; comparison
paths still flatten onto white, because there the common backdrop is what makes a difference meaningful.

**The trace loop.** Settings re-trace automatically after a 300 ms pause, so the Trace button is optional
(T is the shortcut). While tracing, the overlay reports elapsed seconds — honest, because the tracer
cannot report partial progress and a fake percentage would be a lie. Result metrics are label-left,
value-right pairs, with a quality badge (Excellent ≥ 97%, Good ≥ 93%, else Rough), an estimated SVG size,
and a warning when the node count is heavy. Coverage is scored with the same rasteriser and tolerance as
`vme verify`, so the window and the CLI quote the same number; scoring through WPF instead read 1-3 pp
lower and made the app disagree with its own documentation.

**Export honours the palette.** Unticking a colour now removes its layer from the SVG *and* the EPS. Before
this change the ticks only affected the preview, so the panel's own instruction was false. After writing a
file a toast offers *Open folder*.

### What the knobs actually measure

Measured on a real 455×446 JPEG logo (4 colours, 394 paths, 8,187 nodes, 330 KB SVG):

| change | nodes | coverage | note |
|---|---|---|---|
| default (Medium) | 8,187 | 96.41% | |
| Simplify 0.2 | 7,982 | — | −2.5% nodes |
| Simplify 0.8 | 7,945 | 95.09% (with Min region 12) | **only −3% nodes** |
| Min region 24 | 9,874 | 95.96% | more nodes, not fewer |
| Denoise | 13,606 | 96.99% | +0.6 pp coverage, **+66% nodes** |
| Upscale 2× | 68,403 | 97.01% | +0.6 pp for 8× the nodes and ~4× the time |
| Denoise + Upscale | 19,852 | 97.17% | best coverage measured, very heavy |

Two honest conclusions. First, **the node count on that logo is not over-fitting**: 394 small paths
averaging ~20 nodes each, mostly laurel detail and JPEG speckle, so a tolerance knob barely moves it
(3%). Second, **denoise helps coverage and hurts size** on this image, the opposite of the intuitive
assumption — the switch is labelled with its measured trade rather than a promise. Both pre-processing
options are off by default.

### Not implemented

Deliberately left out rather than half-built: a before/after split slider, undo/redo and
compare-with-previous, palette colour editing and merge-by-drag, an export dialog with format/size
options, a pixel-grid view, and cancellation of an in-flight trace (which needs a cancellation token
threaded through the pipeline, not a UI button). Multi-select-and-merge and PDF export are the two most
likely next steps.

## Verification

`verify` renders the resulting paths with the project's own nonzero-winding scanline rasteriser
and compares to the source on a white backdrop (48 RGB units Euclidean). Two numbers are
reported: `segmentation` (the label map rendered flat, i.e. how good the regions are) and
`round-trip` (the actual fitted curves, i.e. how good the output is).

The GUI's `--selftest` path renders the same paths through **WPF's** geometry engine instead.
That is an independent implementation, so a winding or fill-rule mistake cannot agree with
itself.

The WPF figure is **antialiased** and the verifier's is not, so on hard-edged art WPF reads 1–3 pp
lower (96.28% vs 99.47% on the crown sample). That is not a geometry disagreement: comparing the two
renders directly showed **100% of differing pixels lie on edge bands and every one is an intermediate
grey** — what antialiasing produces, and what a geometry error does not. `RenderOptions.EdgeMode.Aliased`
does *not* disable it for filled geometry inside `RenderTargetBitmap` (verified: it changed nothing on
any sample), so the pair should be read as "same geometry, different edge treatment" rather than as a
budget to close.

### Continuous integration

`vme selftest` generates its own fixtures — flat shapes, a ring with a nested disc, 2 px line art, a
soft-alpha disc and a gradient panel — then traces each one, rasterises the result and compares it to
the source. Floors are calibrated per case (99.3–99.5%), so ordinary noise passes and a real drop does
not. It also asserts that both exporters produce a well-formed header and that the PNG encoder round
trips bit-exactly, which the pixel comparisons cannot see.

Because the fixtures are generated, CI needs no sample images:

| job | runner | checks |
|---|---|---|
| `build-windows` | windows-latest | the **full solution** builds, including the WPF app |
| `selftest` | ubuntu-latest | trace fidelity floors, exporter headers, PNG round trip |
| `decoders` | ubuntu-latest | every decoder against PIL on 28 fixtures |

The `decoders` job is the one worth reading: PIL writes each fixture *and* supplies the reference
pixels, so it compares our decode against an independent decode of the same file. Two fixtures are
built by hand because PIL cannot express them — a 16-bit grayscale ramp, and a `BITMAPV4HEADER` bitmap
with a real alpha mask. Both exist because the first CI run proved the claims in the table below were
optimistic: 1/2/4-bit palette PNG, 16-bit PNG and V4/V5 bit masks were all broken. A CI that only
repeats what already works is decoration; these two caught four bugs.

### Input decoders

Both decoders are checked against an independent implementation (PIL) on the same fixtures, comparing
every pixel — not by eyeballing the output. Progressive JPEG is decoded by accumulating quantised
coefficients across scans and running a single IDCT pass, and matches PIL to the same rounding level as
baseline:

| Fixture | mean abs error | max | note |
|---|---|---|---|
| JPEG 4:4:4 q95 | 0.00 | 2 | IDCT rounding only |
| JPEG 4:2:0 q90 | 0.02 | 3 | chroma upsampling differs slightly |
| JPEG 4:2:2 q85 | 0.02 | 3 | |
| JPEG grayscale | 0.00 | 1 | |
| BMP 24 / 32 / 8 bpp | 0.00 | 0 | bit-exact |
| BMP V4 header + alpha mask | 0.00 | 0 | hand-built fixture; masks read inside the header |
| PNG palette 1/2/4/8 bpp, tRNS | 0.00 | 0 | packed sub-byte pixels, MSB first |
| PNG 16-bit grayscale | 0.00 | 0 | high byte, so an 8-bit preview |
| PNG 1-bit grayscale | 0.00 | 0 | |
| progressive JPEG (4:4:4, 4:2:0, grayscale, q85–q100) | 0.02 | 3 | refinement scans verified against libjpeg |

The first version of the JPEG decoder measured mean 3.5 and **max 185**: it sampled components at
`x * scale - 0.5` instead of the pixel centre `(x + 0.5) * scale - 0.5`, shifting the whole image half
a pixel and blurring every edge. Sample-plane indexing is the kind of error that survives a visual
check on a photo and destroys a logo trace, so the comparison is numeric and per-pixel.

Measured on the sample images that ship with the original tool:

| Sample | colours | segmentation | round-trip | nodes |
|--------|---------|--------------|------------|-------|
| Logo Without Blending | 2 | 100.00% | **99.47%** | 1209 |
| Logo With Blending Small | 4 | 98.75% | **98.71%** | 1099 |
| Logo With Blending | 8 | 98.39% | **98.12%** | 1432 |
| Logo With Transparency (line art) | 4 | 96.33% | **95.72%** | 1229 |

Two of these rows moved a long way from their first measurements: line art read 37.90% until the
dropped-ring bug was fixed, and `Logo With Blending` read 91.05% until auto colour count was scored
by fidelity instead of quantisation error. WPF's geometry engine and an independent Python SVG
rasteriser confirm every row within a percentage point (95.72 / 94.10 WPF; 99.47 / 98.71 / 98.12 /
95.72 for the exported files).

## What was learned from the original binary

`vmde.exe` (PE32, MSVC 9.0, Qt 4.7.3, imports LAPACK `dgesv_`) was inspected with Ghidra to
recover architecture only — no decompiled code was copied, and every line here was written from
the stage descriptions below.

- `ContourSmoother::findQuadraticPriorJacobian` plus `computeHessianAmub` (and that LAPACK
  import) show smoothing is a **Hessian/least-squares solve**, not an iterative filter. That
  single fact is why this project uses a curvature-prior solve rather than a smoothing kernel.
- `Preprocessor::reduce_noise_order` exists *alongside* the smoother, so staircase removal and
  curvature smoothing are two separate stages — reproduced as stages 4a and 4b.
- `PixelMap::floodFill` → connected components come from flood fill, as in `MergeSmallRegions`.
- `BezierFitter::selectKeepers` → fit candidates are selected and kept rather than one global
  parameter being tuned; each ring is fitted with and without the prior and the better kept.
- Class names (`PaletteFinder`, `Segmenter`, `BoundaryTracer`, `EdgeImage`, `Optimizer`) gave
  the pipeline order; the `Class::param` strings turned out to be assert payloads that all
  cross-reference one logging helper, so they yielded stage names but **no numeric constants**.
  Every constant in this project was calibrated by measurement against the sample images.

## Gradient fills

**On by default** (`--no-gradients` opts out, as does unticking the GUI box). It became the default
only after measurement: it costs 15–35% of trace time, changes nothing on three of the four shipped
samples because the gates refuse, and removes 76% of the shading error on the fourth. Leaving a
working model behind an opt-in flag means almost nobody gets it.

The gates are deliberately conservative, so an image with no smooth shading traces exactly as before:
regions are only given a fill when the model explains them decisively.

The flat model has a structural ceiling. Quantisation must slice a smooth ramp into flat bands, and
those bands are traced as separate regions: correct, but visibly stepped. More palette colours make
this **worse** (measured spurious edges on locally-smooth source pixels: 132 at 6 colours, 346 at 16),
so the fix is not colour count but putting the bands back together and filling the union with a ramp.

Two stages:

1. **Merge** (`LabelMerge`) — weld adjacent regions whose shared boundary is *soft* in the source
   (mean colour delta ≤ 10 summed RGB units, i.e. the seam is a quantisation artefact rather than a
   real edge), and accept each union only if one gradient explains it decisively (RMS ≤ 12 and
   ≤ 75% of a flat fill's RMS). If not, the regions stay separate, so two genuinely different flat
   areas are never fused into a fake ramp.
2. **Fit** (`GradientFit`) — search linear directions and radial centres, fit each channel as a
   quadratic in *t*, then emit three stops at t = 0 / 0.5 / 1. The stops are the artifact: the SVG
   and all three renderers interpolate between them, so the score reflects the shipped file.

Measured on synthetic ramps where the correct answer is unambiguous:

| Case | flat | gradient | banding pixels (flat → grad) |
|---|---|---|---|
| linear ramp, 4 colours | 81.19% | **99.92%** | 295 → 81 |
| radial ramp, 2 colours | 75.29% | **99.89%** | n/a (flat collapses to one tone) |

Confirmed independently three ways: the pipeline's rasteriser, WPF's brush engine (81.09 → 99.79,
75.21 → 99.76), and the from-scratch Python SVG reader (81.19 → 99.92, 75.29 → 99.89).

**It does not improve the four shipped samples, and the reason is measured rather than guessed.**
On `Logo With Blending` nothing is fitted, because every candidate fails the quality gate:

```
[merge]  candidates=0                     (no soft seams: the glow is inside single labels)
[gradtry] label 0  px=49348  flatRms=16.52  bestRms=16.48  accepted=False
[gradtry] label 2  px=40961  flatRms=9.92   bestRms=7.31   accepted=False
```

A linear or radial ramp explains essentially none of that glow's variation (16.52 → 16.48). The
shading is multi-lobe — a highlight plus vignetting — which no single SVG 1.1 primitive can express;
a mesh gradient would be needed. The gate therefore declines instead of shipping a wrong ramp, and
all four samples score identically with and without `--gradients`.

EPS has no gradient primitive: the exporter fills with the mid stop and says so in a PostScript
comment, while the SVG carries the real ramp.

### Excluding edge fringes is what makes the fit work

Both the ramp and the mesh fit **interior pixels only** — pixels whose 4-neighbourhood has no strong
source edge. Fringes are blends between a region and its neighbour, not shading, and including them
was the single biggest error in this model:

| Fit on the shipped glow | flat baseline | best single ramp |
|---|---|---|
| all pixels (earlier) | 19.2 | 16.5 — looked like "no model fits" |
| interior only (now) | 8.07 | **4.02** |

The glow is not unmodellable; it was being measured through a curtain of antialiasing. With fringes
excluded a plain single ramp explains it, and the measured error inside the glow falls from **3.20
(flat) to 1.87** — a 42% reduction, with no extra XML at all.

### Mesh: available, but refused when marginal

`MeshSpec` can fill a region with a grid of plane-fit patches, exported as one `<clipPath>` plus a
`<rect>` per patch with `userSpaceOnUse` linearGradients — plain SVG 1.1, no `<meshgradient>`. Each
patch is a per-channel plane fit `c(x,y) = a + bx·x + by·y`, which a linear gradient represents
exactly.

It fires only where a single ramp cannot cope. On a synthetic multi-lobe field it wins (rms 4.64 vs
5.96) and ships. On the shipped glow it is now **refused**: with fringes properly excluded the mesh's
3.39 only beats the ramp's 4.02 by 0.63, below the 1.0-colour-unit floor, so the simpler form wins.
An earlier version of this section reported 0.78 for a 2×2 mesh — that number was a mesh fitted *to
the fringe-contaminated data*, i.e. partly overfitting antialiasing, and it also carried a visible
32–40 RGB-unit seam. Both defects are recorded below.

Two seam problems were found and fixed on the way:

- **Independent planes do not agree, and shifting cannot fix a cycle.** Four separately fitted planes
  met with steps of up to 40 units along their shared edges. Shifting each patch's constant removed
  two seams but left the other two at 32–36, because the disagreement goes around a loop and cannot be
  cancelled in one pass. Each patch is now re-fitted with weighted "pins" that pull its values along a
  seam towards the mean of both sides, which converges and keeps the interior fit.
- **A mesh cell must not be fitted from a cell that is mostly fringe.** The gate abandons the grid when
  a cell has fewer than 40 interior samples rather than inventing a plane for it.

### The rasteriser was scoring its own polygon

`PathRasterizer.Render` flattened every cubic into a fixed 10 chords, so on long curves the
"round-trip" number was partly measuring that polygon. It disagreed with an independent SVG renderer
on ~6 500 edge pixels of curve-dense art. Subdividing by control-polygon length (~1.5 px per chord)
brought the two to **12 pixels**, and every sample now agrees to 0.01 between the tracer's rasteriser,
WPF and the from-scratch Python reader. Worth knowing because a headroom of ~1 pp was being hidden
inside the measurement.

## Known limitations

- **A ring with an empty fit must never be dropped.** A missing outer boundary leaves only the hole
  rings, and nonzero fill then paints the complement of the ink. Guard it: fall back to a polyline
  and verify winding numerically.
- **Soft shading bands without the gradient model.** On `Logo With Blending` the orange glow is flat
  steps in `--no-gradients` output; the default shading pass cuts the error inside that glow from 3.20
  to 1.87. EPS cannot express any of this and degrades to a flat approximation with a comment.
  Remaining limit: shading that is neither locally planar nor radially symmetric (e.g. two equal
  highlights) can fall below the mesh's acceptance floor and stay flat.
- The λ slider spans the calibrated-safe band (0.25–1.05). Above ~1.0 thin rings lose visible
  area, so the UI does not offer it.
- Input decode: **PNG** (all colour types), **JPEG** (baseline SOF0/SOF1 and progressive SOF2, 8-bit,
  1 or 3 components, any subsampling) and **uncompressed BMP** (8/24/32 bpp, BI_RGB and BI_BITFIELDS).
  Arithmetic-coded JPEG, CMYK and GIF are refused with a message naming the unsupported feature rather
  than being mis-decoded — a wrong image that looks plausible is worse than a clear refusal.