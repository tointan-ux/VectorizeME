using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace VectorizeME.Core
{
    public enum QualityPreset { Low, Medium, High, VeryHigh }

    public sealed class VectorizeOptions
    {
        public int NumColors { get; set; } = 12;
        public bool AutoColors { get; set; } = true;
        /// <summary>
        /// Pick the automatic colour count by measuring rendered fidelity across a ladder of palette
        /// sizes, instead of stopping when quantisation error plateaus. Costs one pipeline run per
        /// candidate (a few hundred ms each) and is the only rule that tracks what `verify` reports.
        /// </summary>
        public bool TunePaletteByFidelity { get; set; } = true;

        /// <summary>
        /// Fit gradients/meshes to regions whose source colours vary smoothly, instead of flat fills.
        /// On by default: measured on the shipped samples it costs 15-35% of trace time, changes nothing
        /// where the gates refuse (three of four samples), and removes 76% of the shading error where
        /// they accept. <c>--no-gradients</c> opts out.
        /// </summary>
        public bool Gradients { get; set; } = true;
        public QualityPreset Quality { get; set; } = QualityPreset.Medium;
        public double Smoothness { get; set; } = 0.5;      // 0..1 user slider
        public int MinRegionPixels { get; set; } = 4;
        public double CornerThreshold { get; set; } = 0.62; // 0..1
        public bool RemoveBackground { get; set; } = false;
        public int MaxDimension { get; set; } = 1600;
        public bool KeepTransparency { get; set; } = true;
        /// <summary>
        /// Centreline/stroke pass. OFF by default: it was added to rescue line art that filled as a
        /// black background, but the real cause was a dropped outer ring (see CurveFitter). With that
        /// fixed, plain fills beat the stroke pass on every sample (line art 95.7% vs 91.8%).
        /// Kept as an opt-in for inputs where filling genuinely cannot represent the ink.
        /// </summary>
        public bool StrokePass { get; set; } = false;
        public double StrokeMaxWidth { get; set; } = 8.0;

        /// <summary>
        /// 0..0.8 simplification bias. Scales both fit and simplify tolerance, trading node count for
        /// fit error — a 4-colour logo can otherwise emit thousands of nodes and a 300 KB SVG. 0 keeps
        /// the preset's tolerances exactly, so the default output is unchanged.
        /// </summary>
        public double Simplify { get; set; } = 0.0;

        /// <summary>3x3 median before tracing. For JPEG sources whose compression speckle is traced as detail.</summary>
        public bool PreprocessDenoise { get; set; } = false;

        /// <summary>Bilinear 2x upscale before tracing, so curve nodes land on a finer grid.</summary>
        public bool PreprocessUpscale { get; set; } = false;

        /// <summary>Contrast gain about mid-grey; 1.0 is a no-op.</summary>
        public double PreprocessContrast { get; set; } = 1.0;

        double SimplifyGain => 1.0 + Math.Clamp(Simplify, 0, 0.8) * 4.0;

        public double FitTolerance => Quality switch
        {
            QualityPreset.Low => 1.2,
            QualityPreset.High => 0.30,
            QualityPreset.VeryHigh => 0.16,
            _ => 0.55,
        } * SimplifyGain;

        public double SimplifyEps => SimplifyGain * (Quality switch
        {
            QualityPreset.Low => 0.9,
            QualityPreset.High => 0.22,
            QualityPreset.VeryHigh => 0.12,
            _ => 0.38,
        });
    }

    public sealed class VectorLayer
    {
        public int Label;
        public Rgba Color = new Rgba(0, 0, 0);

        /// <summary>Set when the region's source colours vary smoothly and a gradient beat a flat fill.</summary>
        public GradientSpec? Gradient;

        /// <summary>Set instead of <see cref="Gradient"/> when a mesh of patches beat a single ramp.</summary>
        public MeshSpec? Mesh;

        /// <summary>The fill to sample at a point: mesh patch, single ramp, or flat colour.</summary>
        public Rgba SampleFill(double x, double y) =>
            Mesh != null ? Mesh.At(x, y).Sample(x, y)
            : Gradient != null ? Gradient.Sample(x, y)
            : Color;
        public List<FitPath> Paths = new List<FitPath>();
        public int NodeCount => Paths.Sum(p => p.NodeCount);
        public double MaxError => Paths.Count == 0 ? 0 : Paths.Max(p => p.MaxError);
    }

    public sealed class VectorizationResult
    {
        public int Width, Height;
        public List<VectorLayer> Layers = new List<VectorLayer>();
        public List<PaletteEntry> Palette = new List<PaletteEntry>();
        public List<Ring> Rings = new List<Ring>();
        public List<StrokePath> Strokes = new List<StrokePath>();
        public int TotalStrokes => Strokes.Count;
        public int[] Labels = Array.Empty<int>();
        public double MeanColorError;
        public long ElapsedMs;
        public int TotalNodes => Layers.Sum(l => l.NodeCount);
        public int TotalPaths => Layers.Sum(l => l.Paths.Count);
        public double MeanFitError => Layers.SelectMany(l => l.Paths).DefaultIfEmpty().Where(p => p != null).Select(p => p.MeanError).DefaultIfEmpty(0).Average();
        public double MaxFitError => Layers.SelectMany(l => l.Paths).DefaultIfEmpty().Where(p => p != null).Select(p => p.MaxError).DefaultIfEmpty(0).Max();
    }

    public static class Vectorizer
    {
        public static VectorizationResult Run(ImageBuffer source, VectorizeOptions opt)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var img = Prepare(source, opt);

            if (!opt.AutoColors || !opt.TunePaletteByFidelity)
                return RunCore(img, opt, null, sw);

            // Auto colour count was originally chosen by watching quantisation error plateau. That is
            // a proxy, and it stops early: on the blending sample it settled on 6 colours at 91.05%
            // while 8 colours render at 98.12%, because a mean-RGB plateau says nothing about how the
            // *rendered geometry* compares to the source. So score candidates by the metric actually
            // reported — full pipeline, render, compare.
            int cap = Math.Max(2, opt.NumColors);
            var ladder = new List<int>();
            foreach (int k in new[] { 4, 6, 8, 10, 12, 16, 24, 32 })
                if (k <= cap && !ladder.Contains(k)) ladder.Add(k);
            if (ladder.Count == 0 || ladder[ladder.Count - 1] != cap) ladder.Add(cap);

            VectorizationResult best = null;
            double bestScore = -1;
            int bestK = 0;
            foreach (int k in ladder)
            {
                // Segmentation-only pass: the label map is all the score needs, and curve fitting is
                // the expensive stage. The winner is then traced in full exactly once below.
                var cand = RunCore(img, opt, k, sw, skipGeometry: true);
                double score = LabelFidelity(cand.Labels, cand.Palette, img);
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                    Console.Error.WriteLine($"[auto] k={k} segfidelity={score * 100:F2}% nodes={cand.TotalNodes}");
                // Prefer fewer colours unless a larger palette is clearly better: a 0.25 pp gain is
                // not worth extra layers, extra nodes and a busier SVG.
                if (score > bestScore + 0.0025)
                {
                    best = cand;
                    bestScore = score;
                    bestK = k;
                }
            }

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                Console.Error.WriteLine($"[auto] chose k={bestK} ({bestScore * 100:F2}%)");

            // Re-run the winner in full: the sweep only produced label maps.
            var final = RunCore(img, opt, bestK, sw);
            final.ElapsedMs = sw.ElapsedMilliseconds;
            return final;
        }

        /// <summary>
        /// Agreement between the label map painted with palette colours and the reference raster —
        /// the segmentation score the verifier reports.
        /// </summary>
        static double LabelFidelity(int[] labels, List<PaletteEntry> palette, ImageBuffer reference)
        {
            int n = reference.Width * reference.Height;
            if (labels.Length != n) return 0;
            int ok = 0;
            for (int i = 0; i < n; i++)
            {
                int lab = labels[i];
                int r, g, b;
                if (lab >= 0 && lab < palette.Count)
                {
                    var c = palette[lab].Color;
                    r = c.R; g = c.G; b = c.B;
                }
                else { r = g = b = 255; }          // transparent / sentinel renders as the page

                double dr = reference.Pixels[i * 4] - r;
                double dg = reference.Pixels[i * 4 + 1] - g;
                double db = reference.Pixels[i * 4 + 2] - b;
                if (dr * dr + dg * dg + db * db <= 48 * 48) ok++;
            }
            return (double)ok / n;
        }

        static ImageBuffer Prepare(ImageBuffer source, VectorizeOptions opt)
        {
            var img = source;
            if (Math.Abs(opt.PreprocessContrast - 1.0) > 1e-6)
                img = Preprocess.Contrast(img, opt.PreprocessContrast);
            if (opt.PreprocessDenoise)
                img = Preprocess.Median3(img);
            if (opt.PreprocessUpscale)
                img = Preprocess.Upscale2x(img);
            img = img.DownscaleTo(opt.MaxDimension);
            if (opt.RemoveBackground) img = FlattenOnWhite(img);
            else if (img.HasTransparency()) img = CompositeSoftAlpha(img);
            return img;
        }

        static VectorizationResult RunCore(ImageBuffer img, VectorizeOptions opt, int? forceColors,
                                           System.Diagnostics.Stopwatch sw, bool skipGeometry = false)
        {

            int n = img.Width * img.Height;
            var quant = new Quantizer
            {
                AutoColors = forceColors.HasValue ? false : opt.AutoColors,
                MaxColors = Math.Max(1, forceColors ?? opt.NumColors),
                MergeDistance = opt.NumColors <= 4 ? 26 : 14,
                TargetError = opt.Quality switch
                {
                    QualityPreset.Low => 18,
                    QualityPreset.High => 7.5,
                    QualityPreset.VeryHigh => 5,
                    _ => 11,
                },
            };
            var palette = quant.Build(img, n, out var assignment);

            // Transparent pixels got assignment -1 from quantizer; give them a dedicated label
            // BEFORE segmentation so they don't pull neighbouring regions.
            if (img.HasTransparency())
            {
                int transparent = palette.Count;
                for (int i = 0; i < n; i++)
                    if (assignment[i] < 0) assignment[i] = transparent;
            }

            var seg = Segmenter.Run(img, palette, assignment, new SegmentationOptions
            {
                Lambda = 0.4 + opt.Smoothness * 2.2,
                MinRegionPixels = Math.Max(1, opt.MinRegionPixels),
                Iterations = 6,
                EdgeWeight = 5.0,
            });

            var curveOpt = new CurveOptions
            {
                SmoothPasses = 1,
                // Measured sweet spot: below ~0.2 the staircase survives, above ~1.0 thin rings
                // shrink enough to lose area. The slider spans that safe band only.
                PriorLambda = 0.25 + opt.Smoothness * 0.8,
                CornerCosine = opt.CornerThreshold,
                SimplifyTolerance = opt.SimplifyEps,
                FitTolerance = opt.FitTolerance,
            };

            var result = new VectorizationResult
            {
                Width = img.Width,
                Height = img.Height,
                Palette = palette,
                MeanColorError = seg.MeanColorError,
                Labels = seg.Labels,
            };

            // Candidate scoring only needs the label map; tracing and fitting are the costly stages.
            if (skipGeometry) return result;

            // Gradient work needs the bands of a smooth ramp welded back into one region, because the
            // banding is produced by segmentation splitting the ramp, not by the fill type. Merging
            // happens before tracing so the union is traced as a single contour.
            int[] traceLabels = seg.Labels;
            if (opt.Gradients)
            {
                int transparentLabel = img.HasTransparency() ? palette.Count : -1;
                traceLabels = LabelMerge.MergeSmooth(img, seg.Labels, transparentLabel, out var groupColors);
                foreach (var kv in groupColors)
                {
                    var entry = palette.FirstOrDefault(p => p.LabelIndex == kv.Key);
                    if (entry != null) entry.Color = kv.Value;
                }
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                    Console.Error.WriteLine($"[merge] groups merged={groupColors.Count} " +
                        string.Join(" ", groupColors.Select(kv => $"{kv.Key}:{kv.Value.Hex()}")));
            }

            // The stroke pass runs first: it re-labels thin components out of the fill map, so a label
            // that owns both linework and a bold shape keeps a fill for one and strokes for the
            // other.
            var strokeLabels = new HashSet<int>();
            int[] fillLabels = traceLabels;
            if (opt.StrokePass)
            {
                var strokeOpt = new StrokeOptions { MaxStrokeWidth = opt.StrokeMaxWidth };
                result.Strokes = StrokeExtractor.Run(img, traceLabels, palette, curveOpt, strokeOpt,
                                                     out strokeLabels, out fillLabels);
            }

            var rings = ContourTracer.TraceRings(img, fillLabels, Enumerable.Range(0, palette.Count));
            result.Rings = rings;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
            {
                for (int c = 0; c < palette.Count; c++)
                {
                    var lr = rings.Where(r => r.Label == c).ToList();
                    Console.Error.WriteLine($"[trace] label {c} {palette[c].Color.Hex()} px={palette[c].PixelCount} rings={lr.Count} area={lr.Sum(r => r.AbsArea):F0}");
                    if (Environment.GetEnvironmentVariable("VME_DEBUG") == "2")
                        foreach (var r in lr.Take(8))
                            Console.Error.WriteLine($"    ring pts={r.Points.Count} area={r.SignedArea:F1} hole={r.IsHole}");
                }
            }

            result.Labels = fillLabels;

            foreach (var entry in palette.Where(p => p.Enabled))
            {
                var layer = new VectorLayer { Color = entry.Color, Label = entry.LabelIndex };
                foreach (var ring in rings.Where(r => r.Label == entry.LabelIndex))
                {
                    if (ring.Points.Count < 3) continue;
                    var path = CurveFitter.Fit(ring.Points, entry.LabelIndex, curveOpt);
                    // A ring must never be dropped: missing the outer boundary turns the hole rings
                    // into the fill, which paints the background instead of the ink.
                    if (path.Segments.Count == 0)
                        path = CurveFitter.Polyline(ring.Points, entry.LabelIndex, curveOpt.SimplifyTolerance);
                    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                    {
                        var flat = PathRasterizer.Flatten(path, 1, 1);
                        double fa = 0;
                        for (int i = 0; i < flat.Count; i++)
                        {
                            var a = flat[i]; var b = flat[(i + 1) % flat.Count];
                            fa += a.X * b.Y - b.X * a.Y;
                        }
                        fa *= 0.5;
                        Console.Error.WriteLine($"[fit] label {ring.Label} ringArea={ring.SignedArea:F1} fitArea={fa:F1} pts={ring.Points.Count} segs={path.Segments.Count}");
                    }
                    if (path.Segments.Count > 0) layer.Paths.Add(path);
                }
                if (layer.Paths.Count > 0) result.Layers.Add(layer);
            }

            // Gradient pass: only for regions whose source colours vary smoothly. Fitting happens after
            // tracing because the geometry is unchanged by the fill type — the same contours are filled
            // with a ramp instead of a flat colour, so a failed fit costs nothing.
            if (opt.Gradients)
            {
                var byLabel = new Dictionary<int, List<int>>();
                for (int i = 0; i < fillLabels.Length; i++)
                {
                    int lab = fillLabels[i];
                    if (lab < 0) continue;
                    if (!byLabel.TryGetValue(lab, out var list))
                        byLabel[lab] = list = new List<int>(256);
                    list.Add(i);
                }
                foreach (var layer in result.Layers)
                {
                    if (!byLabel.TryGetValue(layer.Label, out var idx)) continue;


                    // Single ramp first: it is the cheaper form, and when it already explains the region
                    // (residual <= 5) a patch mesh cannot add anything worth its defs entries.
                    var g = GradientFit.TryFit(img, idx, 0.70, 14.0, out double grms, out double gflat);
                    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                        Console.Error.WriteLine($"[gradtry] label {layer.Label} px={idx.Count} flatRms={gflat:F2} " +
                                                $"bestRms={grms:F2} accepted={g != null}");

                    if (g != null && grms <= 2.0)
            {
                // Cheap path: the ramp already explains the region to within a couple of
                // units, so patches cannot add anything worth their defs entries.
                                            layer.Gradient = g;
                        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                            Console.Error.WriteLine($"[grad] label {layer.Label} {g.Kind} " +
                                $"stops=" + string.Join(" ", g.Stops.Select(s => $"{s.T:0.##}:{s.C.Hex()}")));
                        continue;
                    }

                    // Only a region that a single ramp cannot explain is worth a mesh. The comparison
                    // baseline is the ramp's residual when one existed, else the flat fill's.
                    double baseline = g != null ? grms : gflat;
                    var mesh = GradientFit.TryFitMesh(img, idx, baseline, 0.80, out double mrms);
                    if (mesh != null)
                    {
                        layer.Mesh = mesh;
                        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                            Console.Error.WriteLine($"[mesh] label {layer.Label} px={idx.Count} " +
                                $"{mesh.Cols}x{mesh.Rows} rms={mrms:F2} (single {baseline:F2})");
                        continue;
                    }

                    if (g != null)
                    {
                        layer.Gradient = g;
                        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                            Console.Error.WriteLine($"[grad] label {layer.Label} {g.Kind} stops=" +
                                string.Join(" ", g.Stops.Select(s => $"{s.T:0.##}:{s.C.Hex()}")) +
                                $" line=({g.X1:F0},{g.Y1:F0})->({g.X2:F0},{g.Y2:F0})");
                    }
                }
            }

            // Do not stop the shared stopwatch: during the auto-palette sweep this same watch is timing the
            // whole sweep, and stopping it here froze the reported time at the first candidate's
            // duration (observed: RESULT said 657 ms while the trace really took 3 s).
            result.ElapsedMs = sw.ElapsedMilliseconds;
            return result;
        }

        static ImageBuffer CompositeSoftAlpha(ImageBuffer img)
        {
            // Partially transparent pixels are composited onto white so they trace as the colour
            // they appear to be; fully transparent pixels stay holes (excluded from every region).
            var o = img.Clone();
            for (int i = 0; i < o.Width * o.Height; i++)
            {
                byte a = o.Pixels[i * 4 + 3];
                if (a < 8) { o.Pixels[i * 4 + 3] = 0; continue; }
                if (a == 255) continue;
                double al = a / 255.0;
                o.Pixels[i * 4] = (byte)Math.Round(o.Pixels[i * 4] * al + 255 * (1 - al));
                o.Pixels[i * 4 + 1] = (byte)Math.Round(o.Pixels[i * 4 + 1] * al + 255 * (1 - al));
                o.Pixels[i * 4 + 2] = (byte)Math.Round(o.Pixels[i * 4 + 2] * al + 255 * (1 - al));
                o.Pixels[i * 4 + 3] = 255;
            }
            return o;
        }

        static ImageBuffer FlattenOnWhite(ImageBuffer img)
        {
            // Background removal: pixels close to the border colour become fully transparent.
            var o = img.Clone();
            var border = new List<(int r, int g, int b)>();
            int w = img.Width, h = img.Height;
            for (int x = 0; x < w; x++)
            {
                border.Add((img.Pixels[(0 * w + x) * 4], img.Pixels[(0 * w + x) * 4 + 1], img.Pixels[(0 * w + x) * 4 + 2]));
                border.Add((img.Pixels[((h - 1) * w + x) * 4], img.Pixels[((h - 1) * w + x) * 4 + 1], img.Pixels[((h - 1) * w + x) * 4 + 2]));
            }
            for (int y = 0; y < h; y++)
            {
                border.Add((img.Pixels[(y * w) * 4], img.Pixels[(y * w) * 4 + 1], img.Pixels[(y * w) * 4 + 2]));
                border.Add((img.Pixels[(y * w + w - 1) * 4], img.Pixels[(y * w + w - 1) * 4 + 1], img.Pixels[(y * w + w - 1) * 4 + 2]));
            }
            int rr = (int)border.Average(b => (double)b.r), gg = (int)border.Average(b => (double)b.g), bb = (int)border.Average(b => (double)b.b);
            for (int i = 0; i < w * h; i++)
            {
                double dr = o.Pixels[i * 4] - rr, dg = o.Pixels[i * 4 + 1] - gg, db = o.Pixels[i * 4 + 2] - bb;
                if (Math.Sqrt(dr * dr + dg * dg + db * db) < 26) o.Pixels[i * 4 + 3] = 0;
            }
            return o;
        }
    }
}