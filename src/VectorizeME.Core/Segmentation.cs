using System;
using System.Collections.Generic;
using System.Linq;

namespace VectorizeME.Core
{
    public sealed class SegmentationOptions
    {
        /// <summary>Spatial smoothness (higher = straighter, fewer islands).</summary>
        public double Lambda { get; set; } = 1.0;
        /// <summary>Pixels below this are folded into a neighbouring region.</summary>
        public int MinRegionPixels { get; set; } = 4;
        /// <summary>ICM passes over the label map.</summary>
        public int Iterations { get; set; } = 6;
        /// <summary>Weight of image gradient when smoothing labels (edge-respecting).</summary>
        public double EdgeWeight { get; set; } = 6.0;
        /// <summary>Optional median-style pre-smoothing radius (0 = off).</summary>
        public int PreSmoothRadius { get; set; } = 0;
    }

    public sealed class SegmentationResult
    {
        public int[] Labels = Array.Empty<int>();
        public int Width, Height;
        public List<PaletteEntry> Palette = new List<PaletteEntry>();
        public int RegionCount;
        public double MeanColorError;
    }

    /// <summary>
    /// Turns a colour-assigned pixel map into flat, connected regions.
    ///
    /// Stage A - iterated conditional modes over the label map: a pixel prefers the
    /// palette colour that explains it, but pays a cost for disagreeing with its
    /// neighbours, scaled by the local image gradient so strong edges are respected.
    /// Stage B - connected components per label (4-connected), then absorb components
    /// smaller than MinRegionPixels into whichever neighbour best explains their pixels.
    /// </summary>
    public static class Segmenter
    {
        public static SegmentationResult Run(ImageBuffer img, List<PaletteEntry> palette, int[] assignment,
                                             SegmentationOptions opt)
        {
            int w = img.Width, h = img.Height, n = w * h;
            var labels = (int[])assignment.Clone();

            if (opt.PreSmoothRadius > 0) img = MedianFilter(img, opt.PreSmoothRadius);

            var grad = Gradient(img);

            // precompute colour distance table: pixel -> each palette colour
            // (kept implicit: computed on demand, palette sizes are small)
            var pcol = palette.Select(p => p.Color).ToArray();

            for (int it = 0; it < opt.Iterations; it++)
            {
                bool changed = false;
                // alternate scan direction so the field does not drift
                bool rev = (it & 1) == 1;
                for (int yi = 0; yi < h; yi++)
                {
                    int y = rev ? h - 1 - yi : yi;
                    for (int xi = 0; xi < w; xi++)
                    {
                        int x = rev ? w - 1 - xi : xi;
                        int pi = y * w + x;
                        if (img.Pixels[pi * 4 + 3] < 8) continue;

                        double bestCost = double.MaxValue; int best = labels[pi];
                        for (int c = 0; c < pcol.Length; c++)
                        {
                            double cost = ColorCost(img, pi, pcol[c]);
                            double smooth = 0;
                            for (int k = 0; k < 4; k++)
                            {
                                int nx = x + (k == 0 ? -1 : k == 1 ? 1 : 0);
                                int ny = y + (k == 2 ? -1 : k == 3 ? 1 : 0);
                                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                                int ni = ny * w + nx;
                                if (labels[ni] != c)
                                    smooth += 1.0 - Math.Min(1.0, grad[ni] * opt.EdgeWeight);
                            }
                            cost += opt.Lambda * smooth;
                            if (cost < bestCost) { bestCost = cost; best = c; }
                        }
                        if (best != labels[pi]) { labels[pi] = best; changed = true; }
                    }
                }
                if (!changed) break;
            }

            var result = new SegmentationResult { Labels = labels, Width = w, Height = h, Palette = palette };
            MergeSmallRegions(img, labels, w, h, palette, opt.MinRegionPixels);
            result.RegionCount = CountRegions(labels);

            double err = 0; int cnt = 0;
            for (int i = 0; i < n; i++)
            {
                if (img.Pixels[i * 4 + 3] < 8) continue;
                if (labels[i] >= palette.Count) continue;
                var c = palette[labels[i]].Color;
                double dr = img.Pixels[i * 4] - c.R, dg = img.Pixels[i * 4 + 1] - c.G, db = img.Pixels[i * 4 + 2] - c.B;
                err += Math.Sqrt(dr * dr + dg * dg + db * db); cnt++;
            }
            result.MeanColorError = cnt == 0 ? 0 : err / cnt;
            return result;
        }

        static double ColorCost(ImageBuffer img, int pi, Rgba c)
        {
            double dr = img.Pixels[pi * 4] - c.R, dg = img.Pixels[pi * 4 + 1] - c.G, db = img.Pixels[pi * 4 + 2] - c.B;
            return 0.30 * dr * dr + 0.59 * dg * dg + 0.11 * db * db;
        }

        static double[] Gradient(ImageBuffer img)
        {
            int w = img.Width, h = img.Height;
            var g = new double[w * h];
            double max = 1e-6;
            for (int y = 1; y < h - 1; y++)
                for (int x = 1; x < w - 1; x++)
                {
                    int i = y * w + x;
                    double lx = Luma(img, i + 1) - Luma(img, i - 1);
                    double ly = Luma(img, i + w) - Luma(img, i - w);
                    double m = Math.Sqrt(lx * lx + ly * ly);
                    g[i] = m;
                    if (m > max) max = m;
                }
            for (int i = 0; i < g.Length; i++) g[i] /= max;
            return g;
        }

        static double Luma(ImageBuffer img, int pi)
        {
            int b = pi * 4;
            return 0.299 * img.Pixels[b] + 0.587 * img.Pixels[b + 1] + 0.114 * img.Pixels[b + 2];
        }

        public static ImageBuffer MedianFilter(ImageBuffer src, int radius)
        {
            var dst = new ImageBuffer(src.Width, src.Height);
            int w = src.Width, h = src.Height;
            var r = new List<byte>(9);
            var g = new List<byte>(9);
            var b = new List<byte>(9);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    r.Clear(); g.Clear(); b.Clear();
                    for (int dy = -radius; dy <= radius; dy++)
                        for (int dx = -radius; dx <= radius; dx++)
                        {
                            int nx = Math.Clamp(x + dx, 0, w - 1), ny = Math.Clamp(y + dy, 0, h - 1);
                            int i = (ny * w + nx) * 4;
                            r.Add(src.Pixels[i]); g.Add(src.Pixels[i + 1]); b.Add(src.Pixels[i + 2]);
                        }
                    r.Sort(); g.Sort(); b.Sort();
                    int m = r.Count / 2;
                    dst.Set(x, y, r[m], g[m], b[m], src.Pixels[(y * w + x) * 4 + 3]);
                }
            return dst;
        }

        static void MergeSmallRegions(ImageBuffer img, int[] labels, int w, int h, List<PaletteEntry> palette, int minPixels)
        {
            if (minPixels <= 1) return;
            int n = w * h;
            var seen = new bool[n];
            var stack = new Stack<int>();
            var comp = new List<int>();
            // iterate small components first so absorbed pixels can join bigger ones
            for (int pass = 0; pass < 3; pass++)
            {
                Array.Clear(seen, 0, n);
                bool any = false;
                for (int start = 0; start < n; start++)
                {
                    if (seen[start] || img.Pixels[start * 4 + 3] < 8) continue;
                    int lab = labels[start];
                    comp.Clear();
                    stack.Clear();
                    stack.Push(start);
                    seen[start] = true;
                    while (stack.Count > 0)
                    {
                        int p = stack.Pop();
                        comp.Add(p);
                        int x = p % w, y = p / w;
                        for (int k = 0; k < 4; k++)
                        {
                            int nx = x + (k == 0 ? -1 : k == 1 ? 1 : 0);
                            int ny = y + (k == 2 ? -1 : k == 3 ? 1 : 0);
                            if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                            int ni = ny * w + nx;
                            if (seen[ni] || labels[ni] != lab || img.Pixels[ni * 4 + 3] < 8) continue;
                            seen[ni] = true; stack.Push(ni);
                        }
                    }
                    if (comp.Count >= minPixels) continue;
                    // choose the neighbouring label that best explains this component's pixels
                    var votes = new Dictionary<int, double>();
                    foreach (int p in comp)
                    {
                        int x = p % w, y = p / w;
                        for (int k = 0; k < 4; k++)
                        {
                            int nx = x + (k == 0 ? -1 : k == 1 ? 1 : 0);
                            int ny = y + (k == 2 ? -1 : k == 3 ? 1 : 0);
                            if ((uint)nx >= (uint)w || (uint)ny >= (uint)h) continue;
                            int nl = labels[ny * w + nx];
                            if (nl == lab) continue;
                            votes.TryGetValue(nl, out double v);
                            votes[nl] = v + 1.0;
                        }
                    }
                    if (votes.Count == 0) continue;
                    // Never merge into the transparent label (palette.Count or higher)
                    var validVotes = votes.Where(kv => kv.Key < palette.Count).ToDictionary(kv => kv.Key, kv => kv.Value);
                    if (validVotes.Count == 0) continue;
                    int target = validVotes.OrderByDescending(kv => kv.Value).First().Key;
                    foreach (int p in comp) labels[p] = target;
                    any = true;
                }
                if (!any) break;
            }
        }

        static int CountRegions(int[] labels)
        {
            var set = new HashSet<int>(labels);
            return set.Count;
        }
    }
}