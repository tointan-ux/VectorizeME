using System;
using System.Collections.Generic;
using System.Linq;

namespace VectorizeME.Core
{
    public sealed class Rgba
    {
        public byte R, G, B, A;
        public Rgba(byte r, byte g, byte b, byte a = 255) { R = r; G = g; B = b; A = a; }
        public static Rgba FromRgb(int v) => new Rgba((byte)((v >> 16) & 255), (byte)((v >> 8) & 255), (byte)(v & 255));
        public int ToRgb() => (R << 16) | (G << 8) | B;
        public string Hex() => $"#{R:x2}{G:x2}{B:x2}";
        public override string ToString() => Hex();
    }

    public sealed class PaletteEntry
    {
        public Rgba Color;
        public int PixelCount;
        public bool Enabled = true;
        public int Label => LabelIndex;
        public int LabelIndex;
        public PaletteEntry(Rgba c) { Color = c; }
        public double Share(int total) => total == 0 ? 0 : (double)PixelCount / total;
    }

    /// <summary>
    /// Palette discovery. Two stages, mirroring how a tracer picks colours:
    ///  1) histogram pre-clustering in a coarse RGB grid (16 bins/channel) to find candidate peaks;
    ///  2) Lloyd (k-means) refinement on the actual pixels.
    /// When the caller asks for "auto", the colour count is chosen by minimising
    /// total squared error + costPerColor * k, i.e. a colour must earn its keep.
    /// </summary>
    public sealed class Quantizer
    {
        public int MaxColors { get; set; } = 16;
        public bool AutoColors { get; set; } = true;
        public double CostPerColor { get; set; } = 0.06;   // relative error improvement a colour must buy
        /// <summary>Auto-colour mode stops once the estimated mean RGB distance falls below this.</summary>
        public double TargetError { get; set; } = 9.0;
        public int HistogramBits { get; set; } = 4;          // 16 bins per channel
        public double MergeDistance { get; set; } = 14.0;    // Euclidean RGB distance for near-duplicate merge
        public int MaxIterations { get; set; } = 24;
        public int Seed { get; set; } = 12345;

        public List<PaletteEntry> Build(ImageBuffer img, int totalPixels, out int[] assignment)
        {
            var bins = HistogramPeaks(img, out var binColor, out var binCount);
            int k = AutoColors ? ChooseColorCount(img, bins, binColor, binCount, totalPixels) : Math.Max(1, MaxColors);
            var centers = KMeans(img, bins, binColor, binCount, k);
            centers = MergeClose(centers);

            assignment = new int[totalPixels];
            var palette = centers.Select(c => new PaletteEntry(c)).ToList();
            var counts = new int[palette.Count];

            // Final refinement: re-centre each palette entry on the pixels it actually owns,
            // then reassign. This pulls flat regions onto their exact source colour instead of
            // the histogram-weighted estimate (which anti-aliased edges otherwise bias).
            for (int pass = 0; pass < 3; pass++)
            {
                AssignNearest(img, totalPixels, palette, assignment, counts);
                bool moved = false;
                for (int c = 0; c < palette.Count; c++)
                {
                    if (counts[c] == 0) continue;
                    double sr = 0, sg = 0, sb = 0; int n = 0;
                    for (int i = 0; i < totalPixels; i++)
                    {
                        if (assignment[i] != c) continue;
                        if (img.Pixels[i * 4 + 3] < 8) continue;
                        sr += img.Pixels[i * 4]; sg += img.Pixels[i * 4 + 1]; sb += img.Pixels[i * 4 + 2]; n++;
                    }
                    if (n == 0) continue;
                    byte nr = (byte)Math.Round(sr / n), ng = (byte)Math.Round(sg / n), nb = (byte)Math.Round(sb / n);
                    var col = palette[c].Color;
                    if (nr != col.R || ng != col.G || nb != col.B) { col.R = nr; col.G = ng; col.B = nb; moved = true; }
                }
                if (!moved && pass > 0) break;
            }
            AssignNearest(img, totalPixels, palette, assignment, counts);

            for (int c = 0; c < palette.Count; c++)
            {
                palette[c].PixelCount = counts[c];
                palette[c].LabelIndex = c;
            }
            // Dominant colour first: painters and SVG writers both want background first.
            var order = Enumerable.Range(0, palette.Count).OrderByDescending(c => counts[c]).ToArray();
            var remap = new int[palette.Count];
            for (int i = 0; i < order.Length; i++) remap[order[i]] = i;
            for (int i = 0; i < assignment.Length; i++)
            {
                if (assignment[i] >= 0) assignment[i] = remap[assignment[i]];
            }
            var ordered = order.Select((oldI, newI) => { var e = palette[oldI]; e.LabelIndex = newI; return e; }).ToList();
            return ordered;
        }

        static void AssignNearest(ImageBuffer img, int totalPixels, List<PaletteEntry> palette, int[] assignment, int[] counts)
        {
            Array.Clear(counts, 0, counts.Length);
            for (int i = 0; i < totalPixels; i++)
            {
                int b = i * 4;
                if (img.Pixels[b + 3] < 8) { assignment[i] = -1; continue; }
                int best = 0; double bestD = double.MaxValue;
                for (int c = 0; c < palette.Count; c++)
                {
                    var col = palette[c].Color;
                    double dr = img.Pixels[b] - col.R, dg = img.Pixels[b + 1] - col.G, db = img.Pixels[b + 2] - col.B;
                    double d = 0.30 * dr * dr + 0.59 * dg * dg + 0.11 * db * db;
                    if (d < bestD) { bestD = d; best = c; }
                }
                assignment[i] = best;
                counts[best]++;
            }
        }

        // ---- stage 1: coarse histogram peaks -------------------------------------------
        List<int> HistogramPeaks(ImageBuffer img, out List<Rgba> colors, out List<int> counts)
        {
            int bits = Math.Clamp(HistogramBits, 2, 6);
            int levels = 1 << bits;
            int shift = 8 - bits;
            var map = new Dictionary<int, int>();
            int n = img.Width * img.Height;
            for (int i = 0; i < n; i++)
            {
                int b = i * 4;
                if (img.Pixels[b + 3] < 8) continue;
                int key = ((img.Pixels[b] >> shift) << (bits * 2)) | ((img.Pixels[b + 1] >> shift) << bits) | (img.Pixels[b + 2] >> shift);
                map.TryGetValue(key, out int c);
                map[key] = c + 1;
            }

            colors = new List<Rgba>();
            counts = new List<int>();
            var peaks = new List<int>();
            foreach (var kv in map.OrderByDescending(kv => kv.Value).Take(4096))
            {
                peaks.Add(kv.Key);
                int r = ((kv.Key >> (bits * 2)) << shift) + (1 << (shift - 1));
                int g = (((kv.Key >> bits) & (levels - 1)) << shift) + (1 << (shift - 1));
                int bl = ((kv.Key & (levels - 1)) << shift) + (1 << (shift - 1));
                colors.Add(new Rgba((byte)Math.Min(255, r), (byte)Math.Min(255, g), (byte)Math.Min(255, bl)));
                counts.Add(kv.Value);
            }
            return peaks;
        }

        int ChooseColorCount(ImageBuffer img, List<int> bins, List<Rgba> colors, List<int> counts, int totalPixels)
        {
            if (colors.Count <= 1) return Math.Max(1, colors.Count);

            // Error sums are weighted by histogram population so they are comparable across k.
            // A colour survives if it lowers the *estimated mean colour distance* by at least
            // CostPerColor (relative). k-means is run to convergence here: with a few
            // iterations the SSE barely moves between k and k+1 and the test stops too early.
            double wsum = counts.Sum();
            double WeightedSse(List<Rgba> centers)
            {
                double s = 0;
                for (int i = 0; i < colors.Count; i++)
                {
                    double d = double.MaxValue;
                    foreach (var c in centers) d = Math.Min(d, Dist2(colors[i], c));
                    s += d * counts[i];
                }
                return s;
            }
            double EstError(double sse) => wsum <= 0 ? 0 : Math.Sqrt(sse / wsum);

            double prevSse = WeightedSse(KMeans(img, bins, colors, counts, 1));
            int best = colors.Count == 1 ? 1 : 2;
            int max = Math.Min(MaxColors, colors.Count);
            if (max <= 1) return Math.Max(1, max);

            // The histogram is a lossy proxy: quantised peaks understate the error a palette
            // really leaves behind. Candidate counts are therefore scored on the pixels
            // themselves (stride-sampled so large images stay fast).
            int stride = Math.Max(1, totalPixels / 60000);
            double prevErr = double.MaxValue;

            for (int k = 2; k <= max; k++)
            {
                var centers = KMeans(img, bins, colors, counts, k);
                RefineOnPixels(img, centers, totalPixels, stride, 2);
                double err = MeanErrorOnPixels(img, centers, totalPixels, stride);
                if (Environment.GetEnvironmentVariable("VME_DEBUG") == "1")
                    Console.Error.WriteLine($"[quant] k={k,2} meanErr={err:F2} (target {TargetError:F1})");
                best = k;
                if (err <= TargetError) break;
                if (k > 2 && (prevErr - err) / prevErr < CostPerColor) break;
                prevErr = err;
            }
            return Math.Max(1, best);
        }

        static void RefineOnPixels(ImageBuffer img, List<Rgba> centers, int totalPixels, int stride, int passes)
        {
            if (centers.Count == 0) return;
            for (int pass = 0; pass < passes; pass++)
            {
                var sr = new double[centers.Count]; var sg = new double[centers.Count];
                var sb = new double[centers.Count]; var w = new double[centers.Count];
                for (int i = 0; i < totalPixels; i += stride)
                {
                    if (img.Pixels[i * 4 + 3] < 8) continue;
                    int best = Nearest(img, i, centers);
                    sr[best] += img.Pixels[i * 4]; sg[best] += img.Pixels[i * 4 + 1]; sb[best] += img.Pixels[i * 4 + 2];
                    w[best]++;
                }
                for (int c = 0; c < centers.Count; c++)
                {
                    if (w[c] <= 0) continue;
                    centers[c].R = (byte)Math.Round(sr[c] / w[c]);
                    centers[c].G = (byte)Math.Round(sg[c] / w[c]);
                    centers[c].B = (byte)Math.Round(sb[c] / w[c]);
                }
            }
        }

        static double MeanErrorOnPixels(ImageBuffer img, List<Rgba> centers, int totalPixels, int stride)
        {
            double sum = 0; int n = 0;
            for (int i = 0; i < totalPixels; i += stride)
            {
                if (img.Pixels[i * 4 + 3] < 8) continue;
                var c = centers[Nearest(img, i, centers)];
                double dr = img.Pixels[i * 4] - c.R, dg = img.Pixels[i * 4 + 1] - c.G, db = img.Pixels[i * 4 + 2] - c.B;
                sum += Math.Sqrt(dr * dr + dg * dg + db * db); n++;
            }
            return n == 0 ? 0 : sum / n;
        }

        static int Nearest(ImageBuffer img, int i, List<Rgba> centers)
        {
            int b = i * 4, best = 0; double bestD = double.MaxValue;
            for (int c = 0; c < centers.Count; c++)
            {
                double dr = img.Pixels[b] - centers[c].R, dg = img.Pixels[b + 1] - centers[c].G, db = img.Pixels[b + 2] - centers[c].B;
                double d = 0.30 * dr * dr + 0.59 * dg * dg + 0.11 * db * db;
                if (d < bestD) { bestD = d; best = c; }
            }
            return best;
        }

        static double Dist2(Rgba a, Rgba b) => Dist2(a.R, a.G, a.B, b.R, b.G, b.B);

        static double Dist2(double r1, double g1, double b1, double r2, double g2, double b2)
        {
            // perceptual-ish weighting (Rec.601 luma influence) keeps mid-tones from collapsing
            double dr = r1 - r2, dg = g1 - g2, db = b1 - b2;
            return 0.30 * dr * dr + 0.59 * dg * dg + 0.11 * db * db;
        }

        // ---- stage 2: Lloyd refinement ---------------------------------------------------
        List<Rgba> KMeans(ImageBuffer img, List<int> bins, List<Rgba> colors, List<int> counts, int k, bool quick = false)
        {
            k = Math.Max(1, Math.Min(k, colors.Count));
            var rnd = new Random(Seed);
            var centers = new List<Rgba>();

            // k-means++ seeding over the weighted histogram
            double total = counts.Sum();
            var firstIdx = WeightedPick(counts, total, rnd);
            centers.Add(Clone(colors[firstIdx]));
            var bestD = new double[colors.Count];
            for (int i = 0; i < colors.Count; i++) bestD[i] = Dist2(colors[i], centers[0]);

            while (centers.Count < k)
            {
                double sum = 0;
                for (int i = 0; i < colors.Count; i++) sum += bestD[i] * counts[i];
                if (sum <= 1e-9) break;
                double r = rnd.NextDouble() * sum, acc = 0; int pick = 0;
                for (int i = 0; i < colors.Count; i++)
                {
                    acc += bestD[i] * counts[i];
                    if (acc >= r) { pick = i; break; }
                }
                centers.Add(Clone(colors[pick]));
                for (int i = 0; i < colors.Count; i++) bestD[i] = Math.Min(bestD[i], Dist2(colors[i], centers[centers.Count - 1]));
            }

            int iters = quick ? 6 : MaxIterations;
            for (int it = 0; it < iters; it++)
            {
                var sr = new double[centers.Count]; var sg = new double[centers.Count]; var sb = new double[centers.Count];
                var w = new double[centers.Count];
                for (int i = 0; i < colors.Count; i++)
                {
                    int best = 0; double bd = double.MaxValue;
                    for (int c = 0; c < centers.Count; c++)
                    {
                        double d = Dist2(colors[i], centers[c]);
                        if (d < bd) { bd = d; best = c; }
                    }
                    double wt = counts[i];
                    sr[best] += colors[i].R * wt; sg[best] += colors[i].G * wt; sb[best] += colors[i].B * wt;
                    w[best] += wt;
                }
                bool moved = false;
                for (int c = 0; c < centers.Count; c++)
                {
                    if (w[c] <= 0) continue;
                    var nr = (byte)Math.Round(sr[c] / w[c]);
                    var ng = (byte)Math.Round(sg[c] / w[c]);
                    var nb = (byte)Math.Round(sb[c] / w[c]);
                    if (nr != centers[c].R || ng != centers[c].G || nb != centers[c].B) moved = true;
                    centers[c].R = nr; centers[c].G = ng; centers[c].B = nb;
                }
                if (!moved) break;
            }
            return centers;
        }

        static Rgba Clone(Rgba c) => new Rgba(c.R, c.G, c.B, c.A);

        static int WeightedPick(List<int> counts, double total, Random rnd)
        {
            double r = rnd.NextDouble() * total, acc = 0;
            for (int i = 0; i < counts.Count; i++) { acc += counts[i]; if (acc >= r) return i; }
            return counts.Count - 1;
        }

        List<Rgba> MergeClose(List<Rgba> centers)
        {
            var kept = new List<Rgba>();
            foreach (var c in centers)
            {
                bool merged = false;
                foreach (var k in kept)
                {
                    double dr = c.R - k.R, dg = c.G - k.G, db = c.B - k.B;
                    if (Math.Sqrt(dr * dr + dg * dg + db * db) < MergeDistance)
                    {
                        k.R = (byte)((k.R + c.R) / 2); k.G = (byte)((k.G + c.G) / 2); k.B = (byte)((k.B + c.B) / 2);
                        merged = true; break;
                    }
                }
                if (!merged) kept.Add(new Rgba(c.R, c.G, c.B));
            }
            return kept;
        }
    }
}