using System;
using System.Collections.Generic;
using System.Linq;

namespace VectorizeME.Core
{
    /// <summary>
    /// Merges adjacent regions whose shared boundary is soft in the source.
    ///
    /// Why this exists: quantization necessarily slices a smooth ramp into several flat bands, and
    /// those bands are traced as separate regions. The result is a correct-but-banded vector image —
    /// the "flat-model banding ceiling". No amount of extra palette colours fixes it (measured: more
    /// colours means more, thinner steps and MORE visible edges), because the fault is structural.
    ///
    /// The fix is to put the bands back together and fill the union with one gradient. Two signals make
    /// that safe:
    ///  * a soft boundary — a real edge shows a large colour jump between adjacent source pixels,
    ///    whereas two bands of one ramp differ by only a unit or two;
    ///  * a successful gradient fit — if a single linear/radial ramp explains the union far better than
    ///    flat fills do, the union really was one shaded region. Otherwise the merge is refused, so two
    ///    legitimately separate flat areas never get welded into a fake ramp.
    /// </summary>
    public static class LabelMerge
    {
        public static int[] MergeSmooth(ImageBuffer src, int[] labels, int transparentLabel,
                                        out Dictionary<int, Rgba> groupColors,
                                        double softBoundary = 10.0, double maxGroupFraction = 0.5,
                                        int maxFits = 80)
        {
            int w = src.Width, h = src.Height, n = w * h;
            groupColors = new Dictionary<int, Rgba>();

            var pix = new Dictionary<int, List<int>>();
            for (int i = 0; i < n; i++)
            {
                int lab = labels[i];
                if (lab < 0) continue;
                if (!pix.TryGetValue(lab, out var list))
                    pix[lab] = list = new List<int>(1024);
                list.Add(i);
            }
            if (pix.Count < 2) return labels;

            // Mean colour delta across each shared boundary, in summed RGB units per adjacent pair.
            var edges = new Dictionary<long, (double Sum, int Count)>();
            void AddEdge(int a, int b, int pa, int pb)
            {
                if (a < 0 || b < 0 || a == b) return;
                long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                int oa = pa * 4, ob = pb * 4;
                double d = Math.Abs(src.Pixels[oa] - src.Pixels[ob])
                         + Math.Abs(src.Pixels[oa + 1] - src.Pixels[ob + 1])
                         + Math.Abs(src.Pixels[oa + 2] - src.Pixels[ob + 2]);
                if (edges.TryGetValue(key, out var e))
                    edges[key] = (e.Sum + d, e.Count + 1);
                else
                    edges[key] = (d, 1);
            }
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    int i = y * w + x;
                    if (x + 1 < w) AddEdge(labels[i], labels[i + 1], i, i + 1);
                    if (y + 1 < h) AddEdge(labels[i], labels[i + w], i, i + w);
                }

            int m = Math.Max(transparentLabel + 1, pix.Keys.Max() + 1) + 1;
            var parent = new int[m];
            for (int k = 0; k < m; k++) parent[k] = k;
            int Find(int x)
            {
                while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; }
                return x;
            }

            var members = new Dictionary<int, List<int>>();
            var sizes = new Dictionary<int, int>();
            foreach (var kv in pix) { members[kv.Key] = new List<int> { kv.Key }; sizes[kv.Key] = kv.Value.Count; }

            // Softest boundaries first: the interior seams of a ramp are softer than anything else in
            // the image, so they are the first unions attempted.
            var cands = edges
                .Where(kv => kv.Value.Sum / kv.Value.Count <= softBoundary)
                .Select(kv => (A: (int)(kv.Key >> 32), B: (int)(kv.Key & 0xffffffffL),
                               D: kv.Value.Sum / kv.Value.Count))
                .OrderBy(c => c.D)
                .ToList();

            int fits = 0;
            int sizeCap = (int)(n * maxGroupFraction);
            bool debug = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG"));
            if (debug)
                Console.Error.WriteLine($"[merge] candidates={cands.Count} softBoundary={softBoundary} sizeCap={sizeCap}");
            foreach (var c in cands)
            {
                if (fits >= maxFits) break;
                int ra = Find(c.A), rb = Find(c.B);
                if (ra == rb) continue;
                if (!sizes.TryGetValue(ra, out int sa) || !sizes.TryGetValue(rb, out int sb)) continue;
                if (sa + sb > sizeCap) continue;

                var union = new List<int>(sa + sb);
                foreach (int lab in members[ra]) union.AddRange(pix[lab]);
                foreach (int lab in members[rb]) union.AddRange(pix[lab]);

                fits++;
                var spec = GradientFit.TryFit(src, union, 0.75, 12.0, out double rms, out double flatRms);
                if (debug && fits <= 14)
                    Console.Error.WriteLine($"[merge] pair {c.A}+{c.B} edgeΔ={c.D:F1} px={union.Count} " +
                        $"flatRms={flatRms:F2} fitRms={(spec == null ? -1 : rms):F2} spec={(spec == null ? "none" : spec.Kind.ToString())}");
                if (spec == null) continue;
                if (flatRms < 5.0) continue;              // nothing to explain: keep both flat
                if (rms > flatRms * 0.75) continue;        // the ramp does not actually explain the union

                parent[rb] = ra;
                members[ra].AddRange(members[rb]);
                members.Remove(rb);
                sizes[ra] = sa + sb;
                sizes.Remove(rb);

                double sr = 0, sg = 0, sbb = 0;
                foreach (int p in union) { sr += src.Pixels[p * 4]; sg += src.Pixels[p * 4 + 1]; sbb += src.Pixels[p * 4 + 2]; }
                int cnt = union.Count;
                groupColors[ra] = new Rgba((byte)Math.Round(sr / cnt), (byte)Math.Round(sg / cnt), (byte)Math.Round(sbb / cnt));
            }

            if (groupColors.Count == 0) return labels;

            var outp = new int[n];
            for (int i = 0; i < n; i++)
            {
                int lab = labels[i];
                outp[i] = lab < 0 ? lab : Find(lab);
            }
            return outp;
        }
    }
}