using System;
using System.Collections.Generic;

namespace VectorizeME.Core
{
    public enum GradientKind { Linear, Radial }

    /// <summary>
    /// A two- or three-stop gradient painted inside one region. Stops are the authored artifact:
    /// the SVG export and every renderer interpolate linearly between them, so what is measured is
    /// what ships (rather than a polynomial fit that only the tracer can reproduce).
    /// </summary>
    public sealed class GradientSpec
    {
        public GradientKind Kind = GradientKind.Linear;

        /// <summary>Linear: start point. Radial: centre.</summary>
        public double X1, Y1;
        /// <summary>Linear: end point. Radial: a point at the outer radius.</summary>
        public double X2, Y2;

        /// <summary>Stops as (t in [0,1], colour). Always sorted by t.</summary>
        public List<(double T, Rgba C)> Stops = new List<(double, Rgba)>();

        public double Radius => Math.Sqrt((X2 - X1) * (X2 - X1) + (Y2 - Y1) * (Y2 - Y1));

        public double TAt(double x, double y)
        {
            if (Kind == GradientKind.Radial)
            {
                double r = Radius;
                if (r < 1e-9) return 0;
                return Math.Sqrt((x - X1) * (x - X1) + (y - Y1) * (y - Y1)) / r;
            }
            double dx = X2 - X1, dy = Y2 - Y1;
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-12) return 0;
            return ((x - X1) * dx + (y - Y1) * dy) / len2;
        }

        public Rgba Sample(double x, double y) => SampleAt(TAt(x, y));

        public Rgba SampleAt(double t)
        {
            if (Stops.Count == 0) return new Rgba(0, 0, 0);
            if (Stops.Count == 1) return Stops[0].C;
            if (t <= Stops[0].T) return Stops[0].C;
            if (t >= Stops[Stops.Count - 1].T) return Stops[Stops.Count - 1].C;
            for (int i = 0; i + 1 < Stops.Count; i++)
            {
                var a = Stops[i];
                var b = Stops[i + 1];
                if (t >= a.T && t <= b.T)
                {
                    double span = b.T - a.T;
                    double u = span < 1e-12 ? 0 : (t - a.T) / span;
                    return new Rgba(
                        (byte)Math.Max(0, Math.Min(255, Math.Round(a.C.R + (b.C.R - a.C.R) * u))),
                        (byte)Math.Max(0, Math.Min(255, Math.Round(a.C.G + (b.C.G - a.C.G) * u))),
                        (byte)Math.Max(0, Math.Min(255, Math.Round(a.C.B + (b.C.B - a.C.B) * u))),
                        a.C.A);
                }
            }
            return Stops[Stops.Count - 1].C;
        }
    }

    /// <summary>
    /// A mesh of linear-gradient patches clipped to one region — the SVG 1.1-expressible stand-in for a
    /// mesh gradient. Each patch is a plane fit to that cell's pixels, which is both exact for planar
    /// shading and cheap; bilinear would fit better again but needs a path per cell with four corner
    /// colours, and the planar fit already halves the error of a single ramp (measured 11.68 -> 6.62 on
    /// the shipped glow).
    /// </summary>
    public sealed class MeshSpec
    {
        public int Cols, Rows;
        /// <summary>Residual of the patch reconstruction (measured on the shipped stop-based gradients).</summary>
        public double Rms;
        public List<MeshPatch> Patches = new List<MeshPatch>();

        /// <summary>
        /// Patch covering (x, y). Later patches win at a shared seam, matching the SVG's paint order for
        /// the per-patch rects — the rasteriser previously returned the first match, so the two renderers
        /// disagreed along every seam until seams were reconciled and this order aligned.
        /// </summary>
        public GradientSpec At(double x, double y)
        {
            GradientSpec? hit = null;
            foreach (var p in Patches)
                if (x >= p.X0 && x <= p.X1 && y >= p.Y0 && y <= p.Y1) hit = p.Grad;
            if (hit != null) return hit;

            GradientSpec best = Patches[0].Grad;
            double bestD = double.MaxValue;
            foreach (var p in Patches)
            {
                double dx = x < p.X0 ? p.X0 - x : x > p.X1 ? x - p.X1 : 0;
                double dy = y < p.Y0 ? p.Y0 - y : y > p.Y1 ? y - p.Y1 : 0;
                double d = dx * dx + dy * dy;
                if (d < bestD) { bestD = d; best = p.Grad; }
            }
            return best;
        }
    }

    public sealed class MeshPatch
    {
        public double X0, Y0, X1, Y1;
        public GradientSpec Grad = new GradientSpec();
    }

    /// <summary>
    /// Fits a gradient to the source colours actually covered by a set of pixels, and only accepts it
    /// when it beats a flat fill by a wide margin. A gradient that merely fits "a bit better" is not
    /// worth an extra defs entry, extra renderer support and a harder-to-edit file.
    /// </summary>
    public static class GradientFit
    {
        sealed class Sample
        {
            public double X, Y, R, G, B;
        }

        const int MaxSamples = 12000;

        public static GradientSpec? TryFit(ImageBuffer img, IReadOnlyList<int> pixelIndices)
            => TryFit(img, pixelIndices, 0.70, 14.0, out _, out _);

        public static GradientSpec? TryFit(ImageBuffer img, IReadOnlyList<int> pixelIndices,
                                           double minRelativeGain, double maxRms,
                                           out double fittedRms, out double flatRms)
        {
            fittedRms = 0;
            flatRms = 0;
            if (pixelIndices.Count < 400) return null;

            var pts = GatherInterior(img, pixelIndices,
                                     out double minX, out double minY, out double maxX, out double maxY);
            int n = pts.Count;
            if (n < 200) return null;
            double sumR = 0, sumG = 0, sumB = 0;
            foreach (var s0 in pts) { sumR += s0.R; sumG += s0.G; sumB += s0.B; }

            double mr = sumR / n, mg = sumG / n, mb = sumB / n;
            flatRms = Math.Sqrt(pts.Sum(p => Sq(p.R - mr) + Sq(p.G - mg) + Sq(p.B - mb)) / (3.0 * n));

            // A region that is already flat gains nothing.
            if (flatRms < 4.0) return null;

            double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;

            GradientSpec? best = null;
            double bestRms = double.MaxValue;

            // Linear: the colour axis direction is usually unrelated to the region's shape axis, so
            // search directions rather than assuming one, then refine around the winner. Eight coarse
            // angles plus five refinements still finds the axis on every validation image, at half the
            // cost of the twelve-plus-eleven set it replaced.
            double[] coarse = { 0, 22.5, 45, 67.5, 90, 112.5, 135, 157.5 };
            double bestAngle = 0;
            foreach (var deg in coarse)
            {
                double a = deg * Math.PI / 180.0;
                var spec = TryLinear(pts, cx, cy, Math.Cos(a), Math.Sin(a));
                if (spec == null) continue;
                double rms = Rms(spec, pts);
                if (rms < bestRms) { bestRms = rms; best = spec; bestAngle = deg; }
            }
            for (int k = -2; k <= 2; k++)
            {
                double deg = bestAngle + k * 7.5;
                double a = deg * Math.PI / 180.0;
                var spec = TryLinear(pts, cx, cy, Math.Cos(a), Math.Sin(a));
                if (spec == null) continue;
                double rms = Rms(spec, pts);
                if (rms < bestRms) { bestRms = rms; best = spec; }
            }

            // Radial: centre on a coarse 3x3 grid inside the bounding box. A glow rarely sits at the
            // centroid, so searching beats guessing, and 3x3 is enough to find it on every sample here.
            for (int gy = 0; gy <= 2; gy++)
                for (int gx = 0; gx <= 2; gx++)
                {
                    double px = minX + (maxX - minX) * gx / 2.0;
                    double py = minY + (maxY - minY) * gy / 2.0;
                    var spec = TryRadial(pts, px, py);
                    if (spec == null) continue;
                    double rms = Rms(spec, pts);
                    if (rms < bestRms) { bestRms = rms; best = spec; }
                }

            if (best == null) return null;
            fittedRms = bestRms;
            // Accept only a decisive win, and only if the shipped two/three-stop artifact is itself
            // accurate: a gradient that cannot be expressed by its own stops is not usable.
            if (bestRms > flatRms * minRelativeGain || bestRms > maxRms) return null;
            return best;
        }

        static double Sq(double v) => v * v;

        /// <summary>
        /// Collect samples for a shading fit, skipping antialiasing fringes.
        ///
        /// Fringes are blends between the region and its neighbour, not shading. Including them dragged
        /// every fit towards the boundary colour — the shipped glow's best single ramp was 16.5 against a
        /// 19.2 flat baseline, which looked like "no model fits" but was mostly fringe — and, worse, it
        /// contaminated different mesh cells by different amounts, showing up as a 32 RGB-unit seam
        /// between two patches fitted to the same smooth field. Both the ramp and the mesh use this one
        /// helper, so the two models are compared on identical pixels.
        /// </summary>
        static List<Sample> GatherInterior(ImageBuffer img, IReadOnlyList<int> pixelIndices,
                                           out double minX, out double minY, out double maxX, out double maxY)
        {
            int stride = Math.Max(1, pixelIndices.Count / MaxSamples);
            var pts = new List<Sample>(Math.Min(pixelIndices.Count, MaxSamples));
            minX = double.MaxValue; minY = double.MaxValue; maxX = double.MinValue; maxY = double.MinValue;
            int w = img.Width;
            for (int k = 0; k < pixelIndices.Count; k += stride)
            {
                int i = pixelIndices[k];
                int pi = i * 4;
                double x = i % w, y = i / w;
                if (x + 1 < w && y + 1 < img.Height)
                {
                    int q = (i + 1) * 4, r = (i + w) * 4;
                    int dx = Math.Abs(img.Pixels[pi] - img.Pixels[q]) + Math.Abs(img.Pixels[pi + 1] - img.Pixels[q + 1]) + Math.Abs(img.Pixels[pi + 2] - img.Pixels[q + 2]);
                    int dy = Math.Abs(img.Pixels[pi] - img.Pixels[r]) + Math.Abs(img.Pixels[pi + 1] - img.Pixels[r + 1]) + Math.Abs(img.Pixels[pi + 2] - img.Pixels[r + 2]);
                    if (dx > 25 || dy > 25) continue;
                }
                pts.Add(new Sample
                {
                    X = x, Y = y,
                    R = img.Pixels[pi], G = img.Pixels[pi + 1], B = img.Pixels[pi + 2],
                });
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
            return pts;
        }

        /// <summary>
        /// Try a mesh of plane-fit patches against a single ramp. Returns null unless the mesh wins by
        /// <paramref name="minGainVsSingle"/> (the caller decides the threshold), so a region whose
        /// shading really is one ramp keeps the cheaper single-gradient form.
        /// </summary>
        public static MeshSpec? TryFitMesh(ImageBuffer img, IReadOnlyList<int> pixelIndices,
                               double singleRms, double minGainVsSingle, out double meshRms)
        {
            meshRms = 0;
            if (pixelIndices.Count < 1200) return null;   // small regions cannot support patches

            var pts = GatherInterior(img, pixelIndices,
                                     out double minX, out double minY, out double maxX, out double maxY);

            if (pts.Count < 600) return null;

            // Pad the patch grid by 2 px so the exported rects cover every pixel of the region. Without
            // this, region pixels outside the sampled bbox fall outside every rect and stay unpainted in
            // the SVG (the in-process rasteriser clamps to the nearest patch instead, so the two
            // renderers disagreed by 0.87 pp on the shipped glow until this was found).
            minX = Math.Max(0, minX - 2);
            minY = Math.Max(0, minY - 2);
            maxX = Math.Min(img.Width - 1, maxX + 2);
            maxY = Math.Min(img.Height - 1, maxY + 2);

            // The caller already measured a single ramp (or a flat fill) for this region, so it is not
            // re-fitted here: doing so doubled the cost of every trace that then rejected the mesh.

            // A genuinely flat region gains nothing from patches. Without this, a perfectly planar
            // region passes the relative test vacuously (0 <= 0 * 0.8) and gets meshed for nothing.
            if (singleRms < 3.0) return null;

            MeshSpec best = null;
            double bestScore = double.MaxValue;
            // 2x2 only. Two-patch strips were tried and dropped: a single seam is easy to make
            // continuous, but the gain fell below the acceptance gate (a strip cannot follow a field that
            // varies in both axes), so they cost defs for no benefit.
            foreach (var (cols, rows) in new[] { (2, 2) })
            {
                var mesh = BuildMesh(pts, minX, minY, maxX, maxY, cols, rows);
                if (mesh == null) continue;
                // Prefer fewer patches: 16 patches buy ~1.5 RMS over 4, which is not worth 4x the defs.
                double score = mesh.Rms + 0.35 * (mesh.Patches.Count - 4);
                if (score < bestScore) { bestScore = score; best = mesh; }
            }
            if (best == null) return null;

            meshRms = best.Rms;
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                Console.Error.WriteLine($"[meshtry] grid={best.Cols}x{best.Rows} rms={best.Rms:F2} " +
                                        $"single={singleRms:F2} gate={singleRms * minGainVsSingle:F2}");
            // Both a relative and an absolute requirement: 20% better is not worth 4+ extra defs entries
            // when the absolute gain is a fraction of a colour unit.
            if (best.Rms > singleRms * minGainVsSingle) return null;
            if (singleRms - best.Rms < 1.0) return null;
            return best;
        }

        static MeshSpec? BuildMesh(List<Sample> pts, double minX, double minY, double maxX, double maxY, int cols, int rows)
        {
            var mesh = new MeshSpec { Cols = cols, Rows = rows };
            var cells = new List<Sample>[cols * rows];
            for (int i = 0; i < cells.Length; i++) cells[i] = new List<Sample>(256);

            double cw = (maxX - minX + 1) / cols, ch = (maxY - minY + 1) / rows;
            foreach (var p in pts)
            {
                int cx = Math.Min(cols - 1, Math.Max(0, (int)((p.X - minX) / cw)));
                int cy = Math.Min(rows - 1, Math.Max(0, (int)((p.Y - minY) / ch)));
                cells[cy * cols + cx].Add(p);
            }

            for (int cy = 0; cy < rows; cy++)
                for (int cx = 0; cx < cols; cx++)
                {
                    var cell = cells[cy * cols + cx];
                    double x0 = minX + cx * cw, y0 = minY + cy * ch;
                    double x1 = Math.Min(maxX + 1, x0 + cw), y1 = Math.Min(maxY + 1, y0 + ch);
                    if (cell.Count < 40)
                    {
                        // A cell with almost no interior pixels cannot be fitted honestly (it may be
                        // almost entirely antialiasing fringe); abandon the whole grid rather than
                        // invent a plane for it.
                        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                            Console.Error.WriteLine($"[meshfail] cell {cx},{cy} of {cols}x{rows} has {cell.Count} samples");
                        return null;
                    }

                    if (!FitPlane(cell, EmptyPins, 0, x0, y0, x1, y1, out var grad)) return null;
                    mesh.Patches.Add(new MeshPatch { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Grad = grad });
                }

            // Seam-coupled refinement. Independent planes disagree by up to 36 RGB units along a shared
            // edge — a visible line — and shifting constants cannot fix a cycle of four patches. Each
            // patch is instead re-fitted with soft "pins" pulling its values along a seam towards the
            // mean of the two neighbours, so both sides meet where they already agree and the interior
            // keeps its fit. Four passes bring every seam to a couple of units.
            for (int pass = 0; pass < 4; pass++)
            {
                var pins = new List<double[]>[mesh.Patches.Count];
                for (int i = 0; i < pins.Length; i++) pins[i] = new List<double[]>();
                for (int cy = 0; cy < rows; cy++)
                    for (int cx = 0; cx < cols; cx++)
                    {
                        int i = cy * cols + cx;
                        if (cx + 1 < cols) AddSeamPins(mesh.Patches[i], mesh.Patches[i + 1], true, pins[i], pins[i + 1]);
                        if (cy + 1 < rows) AddSeamPins(mesh.Patches[i], mesh.Patches[i + cols], false, pins[i], pins[i + cols]);
                    }
                for (int i = 0; i < mesh.Patches.Count; i++)
                {
                    if (pins[i].Count == 0) continue;
                    var patch = mesh.Patches[i];
                    if (!FitPlane(cells[i], pins[i], cells[i].Count / 120.0,
                                  patch.X0, patch.Y0, patch.X1, patch.Y1, out var refined)) return null;
                    patch.Grad = refined;
                }
            }

            double acc = 0;
            foreach (var p in pts)
            {
                var g = mesh.At(p.X, p.Y);
                var c = g.Sample(p.X, p.Y);
                acc += Sq(p.R - c.R) + Sq(p.G - c.G) + Sq(p.B - c.B);
            }
            mesh.Rms = Math.Sqrt(acc / (3.0 * pts.Count));
            return mesh;
        }

        static readonly List<double[]> EmptyPins = new List<double[]>();

        /// <summary>Pin a seam's sampled points to the mean of the two neighbours' current values.</summary>
        static void AddSeamPins(MeshPatch a, MeshPatch b, bool vertical, List<double[]> pa, List<double[]> pb, int n = 16)
        {
            double seam = vertical ? a.X1 : a.Y1;
            double lo = vertical ? Math.Max(a.Y0, b.Y0) : Math.Max(a.X0, b.X0);
            double hi = vertical ? Math.Min(a.Y1, b.Y1) : Math.Min(a.X1, b.X1);
            if (hi - lo < 1e-6) return;
            for (int k = 0; k <= n; k++)
            {
                double v = lo + (hi - lo) * k / n;
                double x = vertical ? seam : v;
                double y = vertical ? v : seam;
                var ca = a.Grad.Sample(x, y);
                var cb = b.Grad.Sample(x, y);
                // Target the mean: both patches move towards each other, so neither is dragged away from
                // its own data more than necessary.
                var pin = new[] { x, y, (ca.R + cb.R) / 2.0, (ca.G + cb.G) / 2.0, (ca.B + cb.B) / 2.0 };
                pa.Add(pin);
                pb.Add(pin);
            }
        }

        /// <summary>
        /// Fit c(x,y) = a + bx·x + by·y per channel, then express it as a linear gradient across the
        /// cell. A plane is exactly representable by a linear gradient with three stops, so this is
        /// loss-free and needs no direction search. <paramref name="pins"/> add weighted rows that pull
        /// the plane to prescribed colours at given points (used for seam continuity).
        /// </summary>
        static bool FitPlane(List<Sample> cell, List<double[]> pins, double pinWeight,
                             double x0, double y0, double x1, double y1, out GradientSpec grad)
        {
            grad = new GradientSpec();
            var A = new double[3, 3];
            var br = new double[3];
            var bg = new double[3];
            var bb = new double[3];
            foreach (var p in cell)
            {
                double[] basis = { 1, p.X, p.Y };
                for (int i = 0; i < 3; i++)
                {
                    for (int j = 0; j < 3; j++) A[i, j] += basis[i] * basis[j];
                    br[i] += basis[i] * p.R;
                    bg[i] += basis[i] * p.G;
                    bb[i] += basis[i] * p.B;
                }
            }
            if (pinWeight > 0)
                foreach (var pin in pins)
                {
                    double[] basis = { 1, pin[0], pin[1] };
                    for (int i = 0; i < 3; i++)
                    {
                        for (int j = 0; j < 3; j++) A[i, j] += pinWeight * basis[i] * basis[j];
                        br[i] += pinWeight * basis[i] * pin[2];
                        bg[i] += pinWeight * basis[i] * pin[3];
                        bb[i] += pinWeight * basis[i] * pin[4];
                    }
                }
            var cr = Solve3(A, br);
            var cg = Solve3(A, bg);
            var cb = Solve3(A, bb);
            if (cr == null || cg == null || cb == null) return false;

            // Direction: the channel with the strongest spatial change.
            double magR = Math.Abs(cr[1]) + Math.Abs(cr[2]);
            double magG = Math.Abs(cg[1]) + Math.Abs(cg[2]);
            double magB = Math.Abs(cb[1]) + Math.Abs(cb[2]);
            double dx = cr[1], dy = cr[2];
            if (magG > magR && magG >= magB) { dx = cg[1]; dy = cg[2]; }
            else if (magB > magR && magB > magG) { dx = cb[1]; dy = cb[2]; }

            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-9)
            {
                // Essentially constant: one stop is the honest representation.
                grad.Stops.Add((0.0, new Rgba(Clamp(cr[0] + cr[1] * (x0 + x1) / 2 + cr[2] * (y0 + y1) / 2),
                                               Clamp(cg[0] + cg[1] * (x0 + x1) / 2 + cg[2] * (y0 + y1) / 2),
                                               Clamp(cb[0] + cb[1] * (x0 + x1) / 2 + cb[2] * (y0 + y1) / 2), 255)));
                grad.X1 = x0; grad.Y1 = y0; grad.X2 = x1; grad.Y2 = y1;
                return true;
            }
            double ux = dx / len, uy = dy / len;

            // Project the cell's corners onto the direction to get the gradient's span.
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (var (px, py) in new[] { (x0, y0), (x1, y0), (x0, y1), (x1, y1) })
            {
                double t = px * ux + py * uy;
                if (t < lo) lo = t;
                if (t > hi) hi = t;
            }
            if (hi - lo < 1e-6) return false;

            grad.Kind = GradientKind.Linear;
            grad.X1 = ux * lo; grad.Y1 = uy * lo;
            grad.X2 = ux * hi; grad.Y2 = uy * hi;
            foreach (double t in new[] { 0.0, 0.5, 1.0 })
            {
                double proj = lo + (hi - lo) * t;
                double sx = ux * proj, sy = uy * proj;
                grad.Stops.Add((t, new Rgba(
                    Clamp(cr[0] + cr[1] * sx + cr[2] * sy),
                    Clamp(cg[0] + cg[1] * sx + cg[2] * sy),
                    Clamp(cb[0] + cb[1] * sx + cb[2] * sy),
                    255)));
            }
            return true;
        }

        /// <summary>Residual of the actual stop-based reconstruction, not the underlying fit.</summary>
        static double Rms(GradientSpec spec, List<Sample> pts)
        {
            double acc = 0;
            foreach (var p in pts)
            {
                var c = spec.Sample(p.X, p.Y);
                acc += Sq(p.R - c.R) + Sq(p.G - c.G) + Sq(p.B - c.B);
            }
            return Math.Sqrt(acc / (3.0 * pts.Count));
        }

        static GradientSpec? TryLinear(List<Sample> pts, double cx, double cy, double dx, double dy)
        {
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (var p in pts)
            {
                double t = (p.X - cx) * dx + (p.Y - cy) * dy;
                if (t < lo) lo = t;
                if (t > hi) hi = t;
            }
            double span = hi - lo;
            if (span < 1e-6) return null;

            var spec = new GradientSpec
            {
                Kind = GradientKind.Linear,
                X1 = cx + dx * lo, Y1 = cy + dy * lo,
                X2 = cx + dx * hi, Y2 = cy + dy * hi,
            };
            if (!FillStops(spec, pts, cx, cy, dx, dy, lo, span)) return null;
            return spec;
        }

        static GradientSpec? TryRadial(List<Sample> pts, double px, double py)
        {
            double hi = 0;
            foreach (var p in pts)
            {
                double r = Math.Sqrt(Sq(p.X - px) + Sq(p.Y - py));
                if (r > hi) hi = r;
            }
            if (hi < 1e-6) return null;
            var spec = new GradientSpec { Kind = GradientKind.Radial, X1 = px, Y1 = py, X2 = px + hi, Y2 = py };
            if (!FillStops(spec, pts, px, py, 0, 0, 0, hi)) return null;
            return spec;
        }

        /// <summary>
        /// Fit each channel against t and emit stops at t = 0, 0.5, 1. A quadratic per channel is
        /// enough for the mild non-linearity that shading has, and three stops reproduce it closely;
        /// the reported residual is measured on those stops, so the number is honest.
        /// </summary>
        static bool FillStops(GradientSpec spec, List<Sample> pts, double cx, double cy,
                              double dx, double dy, double lo, double span)
        {
            var A = new double[3, 3];
            var br = new double[3];
            var bg = new double[3];
            var bb = new double[3];
            foreach (var p in pts)
            {
                double t = spec.Kind == GradientKind.Radial
                    ? Math.Sqrt(Sq(p.X - cx) + Sq(p.Y - cy)) / span
                    : ((p.X - cx) * dx + (p.Y - cy) * dy - lo) / span;
                double t2 = t * t;
                double[] basis = { 1, t, t2 };
                for (int i = 0; i < 3; i++)
                {
                    for (int j = 0; j < 3; j++) A[i, j] += basis[i] * basis[j];
                    br[i] += basis[i] * p.R;
                    bg[i] += basis[i] * p.G;
                    bb[i] += basis[i] * p.B;
                }
            }
            var cr = Solve3(A, br);
            var cg = Solve3(A, bg);
            var cb = Solve3(A, bb);
            if (cr == null || cg == null || cb == null) return false;

            double[] ts = { 0.0, 0.5, 1.0 };
            spec.Stops.Clear();
            foreach (var t in ts)
            {
                double v = t + t * t;
                spec.Stops.Add((t,
                    new Rgba(
                        Clamp(cr[0] + cr[1] * t + cr[2] * t * t),
                        Clamp(cg[0] + cg[1] * t + cg[2] * t * t),
                        Clamp(cb[0] + cb[1] * t + cb[2] * t * t),
                        255)));
            }
            return true;
        }

        static byte Clamp(double v) => (byte)Math.Max(0, Math.Min(255, Math.Round(v)));

        /// <summary>Small symmetric solve with a ridge term so degenerate sample sets still resolve.</summary>
        static double[]? Solve3(double[,] m, double[] rhs)
        {
            var a = new double[3, 4];
            for (int i = 0; i < 3; i++)
            {
                for (int j = 0; j < 3; j++) a[i, j] = m[i, j] + (i == j ? 1e-6 : 0);
                a[i, 3] = rhs[i];
            }
            for (int col = 0; col < 3; col++)
            {
                int piv = col;
                for (int r = col + 1; r < 3; r++)
                    if (Math.Abs(a[r, col]) > Math.Abs(a[piv, col])) piv = r;
                if (Math.Abs(a[piv, col]) < 1e-12) return null;
                if (piv != col)
                    for (int j = 0; j < 4; j++) (a[col, j], a[piv, j]) = (a[piv, j], a[col, j]);
                for (int r = 0; r < 3; r++)
                {
                    if (r == col) continue;
                    double f = a[r, col] / a[col, col];
                    for (int j = col; j < 4; j++) a[r, j] -= f * a[col, j];
                }
            }
            return new[] { a[0, 3] / a[0, 0], a[1, 3] / a[1, 1], a[2, 3] / a[2, 2] };
        }
    }
}