using System;
using System.Collections.Generic;
using System.Linq;

namespace VectorizeME.Core
{
    public sealed class StrokeOptions
    {
        /// <summary>
        /// A label whose mean ink thickness (twice the distance to background) is at or below
        /// this is treated as a stroke rather than a filled region. In working-resolution pixels.
        /// </summary>
        public double MaxStrokeWidth { get; set; } = 8.0;
        /// <summary>Labels thinner than this many pixels are ignored as noise.</summary>
        public int MinStrokePixels { get; set; } = 12;
        /// <summary>
        /// Minimum area/thickness² ratio for a component to count as a line rather than a blob.
        /// A 2 px wide, 50 px long stroke scores ~25; a round dot scores ~1.5-2.5, and without
        /// this test small filled shapes get skeletonised into thick fake strokes.
        /// </summary>
        public double MinElongation { get; set; } = 2.5;
        /// <summary>Drop centrelines shorter than this after simplification.</summary>
        public double MinStrokeLength { get; set; } = 2.5;
        /// <summary>Clamp on the exported width so a blob cannot become a fat stroke.</summary>
        public double MaxExportedWidth { get; set; } = 12.0;
        public double MinExportedWidth { get; set; } = 0.75;
        /// <summary>
        /// Skeletonise on a nearest-neighbour upsampled mask, then map the result back. Ink that
        /// is only 1-2 px wide at source resolution gives a stuttering centreline; at 2-3x the
        /// thinning has room to produce a stable one. Coordinates and widths are divided back
        /// down, so the output stays in the original coordinate space.
        /// </summary>
        public int Upscale { get; set; } = 1;
    }

    /// <summary>A fitted centreline plus the width measured from the source ink.</summary>
    public sealed class StrokePath
    {
        public FitPath Path = new FitPath { IsClosed = false };
        public double Width = 1.0;
        public int Label;
        public Rgba Color = new Rgba(0, 0, 0);
    }

    /// <summary>
    /// Line-art support: a filled-region tracer reproduces a thin stroke as a band whose two
    /// sides are a pixel or two apart, which curve fitting then rounds away. Instead, thin
    /// labels are reduced to a one-pixel skeleton (their centreline), the stroke width is read
    /// off the distance transform, and the result is exported as a *stroked* path.
    /// </summary>
    public static class StrokeExtractor
    {
        /// <summary>Exact Euclidean distance from each ink pixel to the nearest background pixel.</summary>
        public static double[] DistanceTransform(bool[] mask, int w, int h)
        {
            const double INF = 1e20;
            int n = w * h;
            var grid = new double[n];
            for (int i = 0; i < n; i++) grid[i] = mask[i] ? INF : 0.0;

            int m = Math.Max(w, h);
            var f = new double[m]; var d = new double[m];
            var v = new int[m]; var z = new double[m + 1];

            for (int x = 0; x < w; x++)
            {
                for (int y = 0; y < h; y++) f[y] = grid[y * w + x];
                Edt1D(f, d, h, v, z);
                for (int y = 0; y < h; y++) grid[y * w + x] = d[y];
            }
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++) f[x] = grid[y * w + x];
                Edt1D(f, d, w, v, z);
                for (int x = 0; x < w; x++) grid[y * w + x] = d[x];
            }

            var res = new double[n];
            for (int i = 0; i < n; i++) res[i] = Math.Sqrt(grid[i]);
            return res;
        }

        /// <summary>Lower envelope of parabolas (Felzenszwalb &amp; Huttenlocher).</summary>
        static void Edt1D(double[] f, double[] d, int n, int[] v, double[] z)
        {
            if (n <= 0) return;
            int k = 0;
            v[0] = 0; z[0] = double.NegativeInfinity; z[1] = double.PositiveInfinity;
            for (int q = 1; q < n; q++)
            {
                double s;
                while (true)
                {
                    int p = v[k];
                    s = ((f[q] + (double)q * q) - (f[p] + (double)p * p)) / (2.0 * q - 2.0 * p);
                    if (s <= z[k] && k > 0) { k--; continue; }
                    break;
                }
                if (s <= z[k])
                {
                    // q becomes the only site
                    k = 0; v[0] = q; z[0] = double.NegativeInfinity; z[1] = double.PositiveInfinity;
                    continue;
                }
                k++;
                v[k] = q;
                z[k] = s;
                z[k + 1] = double.PositiveInfinity;
            }
            k = 0;
            for (int q = 0; q < n; q++)
            {
                while (z[k + 1] < q) k++;
                double dq = q - v[k];
                d[q] = dq * dq + f[v[k]];
            }
        }

        /// <summary>Zhang-Suen thinning to a one-pixel skeleton.</summary>
        public static bool[] Thin(bool[] mask, int w, int h)
        {
            var img = (bool[])mask.Clone();
            bool changed = true;
            int guard = 0;
            int limit = Math.Max(8, w + h);

            bool P(bool[] a, int x, int y) =>
                (uint)x < (uint)w && (uint)y < (uint)h && a[y * w + x];

            while (changed && guard++ < limit)
            {
                changed = false;
                for (int sub = 0; sub < 2; sub++)
                {
                    var kill = new List<int>();
                    for (int y = 1; y < h - 1; y++)
                        for (int x = 1; x < w - 1; x++)
                        {
                            if (!img[y * w + x]) continue;
                            bool p2 = P(img, x, y - 1), p3 = P(img, x + 1, y - 1), p4 = P(img, x + 1, y);
                            bool p5 = P(img, x + 1, y + 1), p6 = P(img, x, y + 1), p7 = P(img, x - 1, y + 1);
                            bool p8 = P(img, x - 1, y), p9 = P(img, x - 1, y - 1);

                            int bp = (p2 ? 1 : 0) + (p3 ? 1 : 0) + (p4 ? 1 : 0) + (p5 ? 1 : 0)
                                   + (p6 ? 1 : 0) + (p7 ? 1 : 0) + (p8 ? 1 : 0) + (p9 ? 1 : 0);
                            if (bp < 2 || bp > 6) continue;

                            int a = 0;
                            if (!p2 && p3) a++;
                            if (!p3 && p4) a++;
                            if (!p4 && p5) a++;
                            if (!p5 && p6) a++;
                            if (!p6 && p7) a++;
                            if (!p7 && p8) a++;
                            if (!p8 && p9) a++;
                            if (!p9 && p2) a++;
                            if (a != 1) continue;

                            if (sub == 0)
                            {
                                if (p2 && p4 && p6) continue;
                                if (p4 && p6 && p8) continue;
                            }
                            else
                            {
                                if (p2 && p4 && p8) continue;
                                if (p2 && p6 && p8) continue;
                            }
                            kill.Add(y * w + x);
                        }
                    if (kill.Count > 0)
                    {
                        changed = true;
                        foreach (int i in kill) img[i] = false;
                    }
                }
            }
            return img;
        }

        static readonly int[] Dx = { 1, 1, 0, -1, -1, -1, 0, 1 };
        static readonly int[] Dy = { 0, 1, 1, 1, 0, -1, -1, -1 };

        /// <summary>
        /// Turns the skeleton into open polylines: chains are walked out of endpoints and
        /// junctions first, then whatever remains is a closed loop.
        /// </summary>
        public static List<List<int>> Polylines(bool[] skel, int w, int h)
        {
            int n = w * h;
            var deg = new int[n];
            var used = new bool[n];
            var pix = new List<int>();
            for (int i = 0; i < n; i++)
            {
                if (!skel[i]) continue;
                pix.Add(i);
                int x = i % w, y = i / w, c = 0;
                for (int k = 0; k < 8; k++)
                {
                    int nx = x + Dx[k], ny = y + Dy[k];
                    if ((uint)nx < (uint)w && (uint)ny < (uint)h && skel[ny * w + nx]) c++;
                }
                deg[i] = c;
            }

            var chains = new List<List<int>>();

            List<int> Walk(int start, int firstStep)
            {
                var chain = new List<int> { start };
                int cur = firstStep;
                int prev = start;
                used[cur] = true;
                chain.Add(cur);
                int guard = 0;
                while (deg[cur] == 2 && guard++ < n)
                {
                    int nx = -1, best = int.MaxValue;
                    int cx = cur % w, cy = cur / w;
                    int hx = cx - prev % w, hy = cy - prev / w;
                    for (int k = 0; k < 8; k++)
                    {
                        int tx = cx + Dx[k], ty = cy + Dy[k];
                        if ((uint)tx >= (uint)w || (uint)ty >= (uint)h) continue;
                        int ni = ty * w + tx;
                        if (!skel[ni] || used[ni]) continue;
                        int sx = Dx[k], sy = Dy[k];
                        // prefer continuing straight ahead so chains follow the pen direction
                        int score = Math.Abs(sx - hx) + Math.Abs(sy - hy);
                        if (score < best) { best = score; nx = ni; }
                    }
                    if (nx < 0) break;
                    used[nx] = true;
                    chain.Add(nx);
                    prev = cur;
                    cur = nx;
                }
                return chain;
            }

            foreach (int start in pix)
            {
                if (used[start] || deg[start] == 2) continue;
                int sx = start % w, sy = start / w;
                for (int k = 0; k < 8; k++)
                {
                    int tx = sx + Dx[k], ty = sy + Dy[k];
                    if ((uint)tx >= (uint)w || (uint)ty >= (uint)h) continue;
                    int ni = ty * w + tx;
                    if (!skel[ni] || used[ni]) continue;
                    chains.Add(Walk(start, ni));
                }
                used[start] = true;
            }

            // remaining degree-2 pixels form closed loops
            foreach (int start in pix)
            {
                if (used[start] || deg[start] == 0) continue;
                int sx = start % w, sy = start / w;
                int nb = -1;
                for (int k = 0; k < 8; k++)
                {
                    int tx = sx + Dx[k], ty = sy + Dy[k];
                    if ((uint)tx >= (uint)w || (uint)ty >= (uint)h) continue;
                    int ni = ty * w + tx;
                    if (skel[ni] && !used[ni]) { nb = ni; break; }
                }
                if (nb < 0) { used[start] = true; continue; }
                used[start] = true;
                var loop = Walk(start, nb);
                loop.Add(start);       // close it
                chains.Add(loop);
            }
            return chains;
        }

        /// <summary>
        /// Skeleton chains arrive fragmented: thinned corners leave short spurs, and chains stop
        /// at every junction. This drops the spurs and then stitches chains back together where
        /// their ends meet, preferring continuations that run straight through the junction.
        /// Without this the exported strokes look dotted and doubled.
        /// </summary>
        static void CleanChains(ref List<List<int>> chains, ref List<double> widths, bool[] skel, int w, int h)
        {
            int n = w * h;
            var deg = new int[n];
            for (int i = 0; i < n; i++)
            {
                if (!skel[i]) continue;
                int x = i % w, y = i / w, c = 0;
                for (int k = 0; k < 8; k++)
                {
                    int nx = x + Dx[k], ny = y + Dy[k];
                    if ((uint)nx < (uint)w && (uint)ny < (uint)h && skel[ny * w + nx]) c++;
                }
                deg[i] = c;
            }

            // 1. spurs: a short chain hanging off a junction or the outer edge
            var kept = new List<List<int>>();
            var kw = new List<double>();
            for (int i = 0; i < chains.Count; i++)
            {
                var c = chains[i];
                bool tip = deg[c[0]] <= 1 || deg[c[c.Count - 1]] <= 1;
                if (tip && c.Count < 4) continue;
                kept.Add(c);
                kw.Add(widths[i]);
            }

            // 2. stitch chains whose ends touch, best continuation first. Chains are only joined
            //    when their ink widths agree: a thin outline must never acquire the frame's weight.
            bool doStitch = Environment.GetEnvironmentVariable("VME_STROKE_STITCH") == "1";
            for (int guard = 0; doStitch && guard < 4 * kept.Count; guard++)
            {
                int bi = -1, bj = -1, mode = 0;
                double bestScore = -2;
                for (int i = 0; i < kept.Count; i++)
                {
                    if (kept[i] == null) continue;
                    for (int j = i + 1; j < kept.Count; j++)
                    {
                        if (kept[j] == null) continue;
                        double ratio = Math.Max(kw[i], kw[j]) / Math.Max(1e-6, Math.Min(kw[i], kw[j]));
                        if (ratio > 1.25) continue;
                        for (int m = 0; m < 4; m++)
                        {
                            var (pa, pb) = Ends(kept[i], kept[j], m, w);
                            if (pa == null || pb == null) continue;
                            double dx = pa.Value.x - pb.Value.x, dy = pa.Value.y - pb.Value.y;
                            if (dx * dx + dy * dy > 6.25) continue;          // within 2.5 px
                            double score = Continuity(kept[i], kept[j], m, w);
                            if (score > bestScore) { bestScore = score; bi = i; bj = j; mode = m; }
                        }
                    }
                }
                if (bi < 0 || bestScore < 0.15) break;
                kept[bi] = Merge(kept[bi], kept[bj], mode);
                kw[bi] = (kw[bi] + kw[bj]) / 2.0;
                kept[bj] = null;
            }

            var outc = new List<List<int>>();
            var outw = new List<double>();
            for (int i = 0; i < kept.Count; i++)
            {
                if (kept[i] == null || kept[i].Count < 2) continue;
                outc.Add(kept[i]);
                outw.Add(kw[i]);
            }
            chains = outc;
            widths = outw;
        }

        /// <summary>Endpoints of the two chains for join mode 0..3.</summary>
        static ((int x, int y)?, (int x, int y)?) Ends(List<int> a, List<int> b, int mode, int w)
        {
            int ai = (mode & 1) == 0 ? 0 : a.Count - 1;
            int bi = (mode & 2) == 0 ? 0 : b.Count - 1;
            int pa = a[ai], pb = b[bi];
            return ((pa % w, pa / w), (pb % w, pb / w));
        }

        /// <summary>How straight the join would be: 1 = perfectly collinear, -1 = doubling back.</summary>
        static double Continuity(List<int> a, List<int> b, int mode, int w)
        {
            // A leaves its own end outward; B is entered from its end inward. A good join has
            // those two aligned, so the stroke runs straight through the junction.
            bool aAtStart = (mode & 1) == 0;
            bool bAtStart = (mode & 2) == 0;

            (double x, double y) Outward(List<int> c, bool atStart)
            {
                int iEnd = atStart ? 0 : c.Count - 1;
                int iIn = atStart ? Math.Min(c.Count - 1, 1) : Math.Max(0, c.Count - 2);
                if (iEnd == iIn) return (0, 0);
                double vx = (c[iEnd] % w) - (c[iIn] % w);
                double vy = (c[iEnd] / w) - (c[iIn] / w);
                double l = Math.Sqrt(vx * vx + vy * vy);
                return l < 1e-9 ? (0, 0) : (vx / l, vy / l);
            }

            var oa = Outward(a, aAtStart);
            var ob = Outward(b, bAtStart);
            // entering B means travelling opposite to B's own outward direction
            return oa.x * (-ob.x) + oa.y * (-ob.y);
        }

        static List<int> Merge(List<int> a, List<int> b, int mode)
        {
            bool revA = (mode & 1) == 1;
            bool revB = (mode & 2) == 1;
            var ra = new List<int>(a);
            var rb = new List<int>(b);
            if (revA) ra.Reverse();
            if (revB) rb.Reverse();
            ra.AddRange(rb);
            return ra;
        }

        // Anti-aliasing colours sit *between* two real palette colours in RGB space. Stroking them
            // invents ink that was never there, so they stay on the fill path.
            static bool IsBlendColor(Rgba c, List<PaletteEntry> pal, int self)
            {
                for (int i = 0; i < pal.Count; i++)
                {
                    if (i == self) continue;
                    for (int j = i + 1; j < pal.Count; j++)
                    {
                        if (j == self) continue;
                        var a = pal[i].Color; var b = pal[j].Color;
                        double abx = b.R - a.R, aby = b.G - a.G, abz = b.B - a.B;
                        double len2 = abx * abx + aby * aby + abz * abz;
                        if (len2 < 100) continue;                     // too close to define a line
                        double t = ((c.R - a.R) * abx + (c.G - a.G) * aby + (c.B - a.B) * abz) / len2;
                        if (t < 0.12 || t > 0.88) continue;           // not between them
                        double pr = a.R + t * abx, pg = a.G + t * aby, pb = a.B + t * abz;
                        double dr = c.R - pr, dg = c.G - pg, db = c.B - pb;
                        if (Math.Sqrt(dr * dr + dg * dg + db * db) < 14) return true;
                    }
                }
                return false;
            }

        /// <summary>One 4-connected piece of a palette label, with its own ink thickness.</summary>
        public sealed class RegionComponent
        {
            public int Label;
            public List<int> Pixels = new List<int>();
            public double MeanWidth;
            public double MaxWidth;
            public double P90Width;
            public bool IsStroke;
        }

        /// <summary>
        /// Splits every enabled label into 4-connected components and decides stroke-vs-fill
        /// <em>per component</em>. A label can legitimately be both: an outlined badge is thin
        /// linework around a thick border, and treating the whole label one way gives either a
        /// fat frame or broken outlines.
        /// </summary>
        public static List<RegionComponent> Classify(int[] labels, int w, int h,
                                                    List<PaletteEntry> palette, StrokeOptions opt)
        {
            int n = w * h;
            var outp = new List<RegionComponent>();
            var visited = new bool[n];

            for (int li = 0; li < palette.Count; li++)
            {
                var entry = palette[li];
                if (!entry.Enabled || entry.PixelCount < opt.MinStrokePixels) continue;
                bool blend = IsBlendColor(entry.Color, palette, li);

                var mask = new bool[n];
                for (int i = 0; i < n; i++) if (labels[i] == li) mask[i] = true;
                var edt = DistanceTransform(mask, w, h);

                var comps = new List<RegionComponent>();
                for (int start = 0; start < n; start++)
                {
                    if (!mask[start] || visited[start]) continue;
                    var pixels = new List<int>();
                    var stack = new Stack<int>();
                    stack.Push(start);
                    visited[start] = true;
                    while (stack.Count > 0)
                    {
                        int p = stack.Pop();
                        pixels.Add(p);
                        int x = p % w, y = p / w;
                        if (x > 0) { int q = p - 1; if (mask[q] && !visited[q]) { visited[q] = true; stack.Push(q); } }
                        if (x < w - 1) { int q = p + 1; if (mask[q] && !visited[q]) { visited[q] = true; stack.Push(q); } }
                        if (y > 0) { int q = p - w; if (mask[q] && !visited[q]) { visited[q] = true; stack.Push(q); } }
                        if (y < h - 1) { int q = p + w; if (mask[q] && !visited[q]) { visited[q] = true; stack.Push(q); } }
                    }

                    double sum = 0, max = 0;
                    var allW = new List<double>(pixels.Count);
                    foreach (int p in pixels)
                    {
                        sum += edt[p];
                        if (edt[p] > max) max = edt[p];
                        allW.Add(2.0 * edt[p]);
                    }
                    double meanWidth = 2.0 * sum / pixels.Count;
                    double maxWidth = 2.0 * max;
                    allW.Sort();
                    // 90th percentile thickness: robust to the EDT spike at a stroke crossing while
                    // still catching a genuine bulge that the mean would average away.
                    double p90Width = allW[(int)((allW.Count - 1) * 0.90)];
                    double elongation = meanWidth > 1e-6 ? pixels.Count / (meanWidth * meanWidth) : 0;

                    comps.Add(new RegionComponent
                    {
                        Label = li,
                        Pixels = pixels,
                        MeanWidth = meanWidth,
                        MaxWidth = maxWidth,
                        P90Width = p90Width,
                        // Two-level test: the component must look like linework overall (mean thickness under the
                    // stroke limit) and each individual chain must also fit under it. The chain test is
                    // what protects a bold shape that happens to share a component with thin linework.
                    IsStroke = !blend
                                && meanWidth <= opt.MaxStrokeWidth
                                && elongation >= opt.MinElongation
                                && pixels.Count >= opt.MinStrokePixels,
                    });
                }

                // Dominance test: a label only counts as linework if its thin components are the bulk
                // of it. Anti-aliasing slivers and small chunks of a filled shape pass the thickness
                // test individually, so without this they get stroked and cost coverage (measured:
                // -0.12 pp on a blending sample from 17 two-pixel slivers).
                long total = 0, thin = 0;
                foreach (var c in comps)
                {
                    total += c.Pixels.Count;
                    if (c.IsStroke) thin += c.Pixels.Count;
                }
                bool linework = total > 0 && thin >= total * 0.6;
                foreach (var c in comps)
                {
                    if (!linework) c.IsStroke = false;
                    outp.Add(c);
                }
            }
            return outp;
        }

        /// <summary>
        /// Runs the stroke pass. Thin components become stroked centrelines; their pixels are
        /// re-labelled to a sentinel in <paramref name="workingLabels"/> so the fill tracer no
        /// longer sees them, while thick components of the same label keep their fill rings.
        /// Additive strokes (painting over the fill) were measured and are worse: a fill that
        /// mis-renders a thin band fights the stroke instead of being replaced by it.
        /// </summary>
        public static List<StrokePath> Run(ImageBuffer img, int[] labels, List<PaletteEntry> palette,
                                           CurveOptions curveOpt, StrokeOptions opt,
                                           out HashSet<int> converted, out int[] workingLabels)
        {
            converted = new HashSet<int>();
            var result = new List<StrokePath>();
            int w = img.Width, h = img.Height;

            int sentinel = palette.Count + 1;          // never palette.Count (that is transparency)
            workingLabels = (int[])labels.Clone();

            foreach (var comp in Classify(labels, w, h, palette, opt))
            {
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                    Console.Error.WriteLine($"[stroke] label {comp.Label} px={comp.Pixels.Count} mean={comp.MeanWidth:F2} max={comp.MaxWidth:F2} p90={comp.P90Width:F2} stroke={comp.IsStroke}");
                if (!comp.IsStroke) continue;

                var strokes = ExtractComponent(comp, palette, curveOpt, opt, w, h);
                if (strokes.Count == 0) continue;      // keep the ink as a fill rather than drop it

                foreach (int p in comp.Pixels) workingLabels[p] = sentinel;
                result.AddRange(strokes);
                converted.Add(comp.Label);
            }
            return result;
        }

        /// <summary>Skeletonise one component and fit its centrelines.</summary>
        static List<StrokePath> ExtractComponent(RegionComponent comp, List<PaletteEntry> palette,
                                                 CurveOptions curveOpt, StrokeOptions opt, int w, int h)
        {
            var outp = new List<StrokePath>();

            // The mask is built on a nearest-neighbour upsampled grid; geometry is scaled back
            // before export. Defaults to 1x (see StrokeOptions.Upscale for why).
            int S = Math.Max(1, opt.Upscale);
            int sw = w * S, sh = h * S, sn = sw * sh;
            var mask = new bool[sn];
            foreach (int p in comp.Pixels)
            {
                int x = p % w, y = p / w;
                for (int dy = 0; dy < S; dy++)
                {
                    int row = (y * S + dy) * sw + x * S;
                    for (int dx = 0; dx < S; dx++) mask[row + dx] = true;
                }
            }

            var edt = DistanceTransform(mask, sw, sh);
            var skel = Thin(mask, sw, sh);
            var chains = Polylines(skel, sw, sh);
            if (chains.Count == 0) return outp;

            var chainWidths = new List<double>(chains.Count);
            foreach (var chain in chains)
            {
                var wl = new List<double>(chain.Count);
                foreach (int idx in chain) wl.Add(2.0 * Math.Max(edt[idx], 0.5) / S);
                wl.Sort();
                chainWidths.Add(wl[wl.Count / 2]);
            }

            CleanChains(ref chains, ref chainWidths, skel, sw, sh);

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
            {
                var hist = chainWidths.OrderBy(x => x).ToList();
                Console.Error.WriteLine($"[stroke]   comp label {comp.Label}: chains={chains.Count} " +
                    $"widths min={hist.FirstOrDefault():F2} med={hist.ElementAtOrDefault(hist.Count / 2):F2} max={hist.LastOrDefault():F2}");
            }

            var color = palette[comp.Label].Color;
            for (int ci = 0; ci < chains.Count; ci++)
            {
                var chain = chains[ci];
                if (chain.Count < 2) continue;
                var pts = new List<PointD>(chain.Count);
                foreach (int idx in chain)
                    pts.Add(new PointD((idx % sw + 0.5) / S, (idx / sw + 0.5) / S));

                double width = chainWidths[ci];
                // Per-chain decision: a chain wider than the stroke limit belongs to a bold shape
                // that the fill already renders correctly (the frame around these gears), so it is
                // left alone instead of being stroked into a fat fake line.
                if (width > opt.MaxStrokeWidth) continue;
                width = Math.Clamp(width, opt.MinExportedWidth, opt.MaxExportedWidth);

                var simplified = CurveFitter.Simplify(pts, Math.Max(0.15, curveOpt.SimplifyTolerance * 0.8));
                if (simplified.Count < 2) continue;
                double len = 0;
                for (int i = 1; i < simplified.Count; i++) len += Math.Sqrt(simplified[i].Dist2(simplified[i - 1]));
                if (len < opt.MinStrokeLength) continue;

                var fitted = CurveFitter.FitOpen(simplified, comp.Label, curveOpt);
                if (fitted.Segments.Count == 0) continue;

                outp.Add(new StrokePath
                {
                    Path = fitted,
                    Width = width,
                    Label = comp.Label,
                    Color = color,
                });
            }
            return outp;
        }
    }
}