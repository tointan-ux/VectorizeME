using System;
using System.Collections.Generic;
using System.Linq;

namespace VectorizeME.Core
{
    public sealed class PointD
    {
        public double X, Y;
        public PointD(double x, double y) { X = x; Y = y; }
        public static PointD operator +(PointD a, PointD b) => new PointD(a.X + b.X, a.Y + b.Y);
        public static PointD operator -(PointD a, PointD b) => new PointD(a.X - b.X, a.Y - b.Y);
        public static PointD operator *(PointD a, double k) => new PointD(a.X * k, a.Y * k);
        public double Length => Math.Sqrt(X * X + Y * Y);
        public PointD Normalized { get { var l = Length; return l < 1e-12 ? new PointD(0, 0) : new PointD(X / l, Y / l); } }
        public double Dist2(PointD o) { double dx = X - o.X, dy = Y - o.Y; return dx * dx + dy * dy; }
        public override string ToString() => $"({X:F2},{Y:F2})";
    }

    /// <summary>Closed polygon in integer pixel-corner coordinates (a "crack" boundary).</summary>
    public sealed class Ring
    {
        public List<PointD> Points = new List<PointD>();
        public int Label;
        public double SignedArea;      // shoelace, y-down coordinates
        public double AbsArea => Math.Abs(SignedArea);
        public Ring OuterFor = null;   // set when this ring is a hole of another
        public bool IsHole;
    }

    /// <summary>
    /// Extracts exact pixel-boundary contours from a label map.
    ///
    /// Every pixel contributes a unit edge wherever its neighbour has a different label,
    /// so all region boundaries in the image are recovered in one pass. Edges are then
    /// chained into closed rings; where four edges meet at a corner (diagonal pinch) the
    /// walk always takes the most clockwise turn, which keeps touching regions distinct
    /// and never produces a self-touching ring.
    /// </summary>
    public static class ContourTracer
    {
        const int N = 1, E = 2, S = 4, W = 8;

        public static List<Ring> TraceRings(ImageBuffer img, int[] labels, IEnumerable<int> wantedLabels, int minPoints = 4)
        {
            int w = img.Width, h = img.Height;
            int cw = w + 1;
            // buckets of outgoing directions per corner
            var outs = new Dictionary<int, List<int>>();
            var rings = new List<Ring>();

            int LabelAt(int x, int y) => (uint)x >= (uint)w || (uint)y >= (uint)h ? -1 : labels[y * w + x];

            void AddEdge(int x1, int y1, int dir)
            {
                int key = y1 * cw + x1;
                if (!outs.TryGetValue(key, out var list)) { list = new List<int>(2); outs[key] = list; }
                list.Add(dir);
            }

            foreach (int lab in wantedLabels)
            {
                // rebuild edges for this label only: cheap enough, keeps memory flat
                outs.Clear();
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        if (LabelAt(x, y) != lab) continue;
                        // walk so the region interior sits on the right; y grows downward
                        if (LabelAt(x, y - 1) != lab) AddEdge(x, y, E);            // top edge, heading east
                        if (LabelAt(x + 1, y) != lab) AddEdge(x + 1, y, S);        // right edge, heading south
                        if (LabelAt(x, y + 1) != lab) AddEdge(x + 1, y + 1, W);    // bottom edge, heading west
                        if (LabelAt(x - 1, y) != lab) AddEdge(x, y + 1, N);        // left edge, heading north
                    }

                while (outs.Count > 0)
                {
                    var k0 = outs.Keys.First();
                    int cx = k0 % cw, cy = k0 / cw;
                    int dir = outs[k0][0];
                    Consume(outs, k0, dir);

                    var ring = new Ring { Label = lab };
                    ring.Points.Add(new PointD(cx, cy));
                    int guard = 0;
                    int limit = w * h * 4 + 16;
                    while (true)
                    {
                        if (++guard > limit) break;
                        cx += dir == E ? 1 : dir == W ? -1 : 0;
                        cy += dir == S ? 1 : dir == N ? -1 : 0;
                        int key = cy * cw + cx;
                        if (!outs.TryGetValue(key, out var list) || list.Count == 0) break;
                        ring.Points.Add(new PointD(cx, cy));
                        int next = PickMostClockwise(list, dir);
                        Consume(outs, key, next);
                        dir = next;
                        if (cx == ring.Points[0].X && cy == ring.Points[0].Y) break;
                    }

                    // drop the duplicated closing vertex
                    if (ring.Points.Count > 1)
                    {
                        var a = ring.Points[0]; var b = ring.Points[ring.Points.Count - 1];
                        if (Math.Abs(a.X - b.X) < 1e-9 && Math.Abs(a.Y - b.Y) < 1e-9) ring.Points.RemoveAt(ring.Points.Count - 1);
                    }
                    if (ring.Points.Count < minPoints) continue;
                    ring.SignedArea = Shoelace(ring.Points);
                    if (Math.Abs(ring.SignedArea) < 0.5) continue;
                    rings.Add(ring);
                }
            }

            AssignHoles(rings, labels, img.Width, img.Height);

            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
            {
                // Sanity: winding must be non-zero on this label's ink and zero on background.
                foreach (int lab in wantedLabels)
                {
                    int inkPx = -1, bgPx = -1;
                    for (int i = 0; i < w * h && (inkPx < 0 || bgPx < 0); i++)
                    {
                        if (labels[i] == lab && inkPx < 0) inkPx = i;
                        else if (labels[i] != lab && labels[i] < 1000 && bgPx < 0) bgPx = i;
                    }
                    foreach (var (name, idx) in new[] { ("ink", inkPx), ("bg", bgPx) })
                    {
                        if (idx < 0) continue;
                        var p = new PointD(idx % w + 0.5, idx / w + 0.5);
                        double wind = 0;
                        int contains = 0;
                        foreach (var r in rings)
                        {
                            if (r.Label != lab) continue;
                            if (!PointInPolygon(p, r.Points)) continue;
                            contains++;
                            wind += r.SignedArea > 0 ? 1 : -1;
                        }
                        Console.Error.WriteLine($"[wind] label {lab} {name}px=({p.X:F0},{p.Y:F0}) inside={contains} winding={wind:F0}");
                    }
                }
            }
            return rings;
        }

        static void Consume(Dictionary<int, List<int>> outs, int key, int dir)
        {
            var list = outs[key];
            list.Remove(dir);
            if (list.Count == 0) outs.Remove(key);
        }

        static readonly int[] ClockwiseOrder = { N, E, S, W };

        static int Idx(int dir) => dir == E ? 1 : dir == S ? 2 : dir == W ? 3 : 0;
        static int Dir(int idx) => idx == 0 ? N : idx == 1 ? E : idx == 2 ? S : W;

        static int PickMostClockwise(List<int> available, int incoming)
        {
            // Right-hand rule (interior kept on the right): at a junction turn right first,
            // then go straight, then left, then reverse. Turning right at diagonal pinches is
            // what keeps two touching regions as separate rings.
            int i = Idx(incoming);
            int[] priority = { (i + 1) % 4, i, (i + 3) % 4, (i + 2) % 4 };
            foreach (int p in priority)
            {
                int d = Dir(p);
                if (available.Contains(d)) return d;
            }
            return available[0];
        }

        static double Shoelace(List<PointD> pts)
        {
            double a = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                var p = pts[i]; var q = pts[(i + 1) % pts.Count];
                a += p.X * q.Y - q.X * p.Y;
            }
            return a * 0.5;
        }

        /// <summary>Marks nested rings as holes and normalises winding so nonzero fill is correct.</summary>
        static void AssignHoles(List<Ring> rings, int[] labels, int w, int h)
        {
            // depth by containment count (point-in-polygon of a ring vertex against the others)
            foreach (var r in rings)
            {
                int depth = 0;
                foreach (var o in rings)
                {
                    if (ReferenceEquals(r, o)) continue;
                    if (o.Label != r.Label) continue;        // containment is only meaningful inside one colour layer
                    if (o.AbsArea <= r.AbsArea) continue;
                    if (PointInPolygon(r.Points[0], o.Points)) depth++;
                }
                r.IsHole = (depth % 2) == 1;
            }

            // Orientation is decided from the label map, not from nesting depth. Depth parity is a
            // reliable *hole* flag but says nothing about which winding the tracer actually emitted,
            // and nonzero fill needs the two to disagree: an outer boundary and its hole must have
            // opposite signs or the hole subtracts nothing. On the line-art sample the frame band
            // came out with the same sign on both rings, so the fill painted the background and left
            // the ink empty (37.9% coverage, verified by a red/blue diff: missing ink exactly on the
            // linework, excess exactly in the negative space).
            //
            // Per ring: find an edge whose two sides disagree about belonging to this label, then ask
            // which side the ring's own polygon encloses. If the ring contains the background side but
            // not the adjacent ink, it is a hole and must wind negative; otherwise it is an outer
            // boundary and winds positive.
            foreach (var r in rings)
            {
                int want = r.IsHole ? -1 : +1;
                int byLabel = OrientFromLabels(r, labels, w, h);
                if (byLabel != 0) want = byLabel;

                r.SignedArea = Shoelace(r.Points);
                bool negative = r.SignedArea < 0;
                if ((want < 0) != negative)
                {
                    r.Points.Reverse();
                    r.SignedArea = -r.SignedArea;
                }
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VME_DEBUG")))
                    Console.Error.WriteLine($"[ring] label {r.Label} pts={r.Points.Count} area={r.SignedArea:F1} hole={r.IsHole} orient={byLabel}");
            }
        }

        /// <summary>
        /// +1 if this ring must wind positive (it encloses its own ink), -1 if it must wind negative
        /// (a hole), 0 when no edge gave an unambiguous answer.
        /// </summary>
        static int OrientFromLabels(Ring r, int[] labels, int w, int h)
        {
            int n = r.Points.Count;
            if (n < 3) return 0;
            int stride = Math.Max(1, n / 64);

            for (int i = 0; i < n; i += stride)
            {
                var a = r.Points[i];
                var b = r.Points[(i + 1) % n];
                double ex = b.X - a.X, ey = b.Y - a.Y;
                double len = Math.Sqrt(ex * ex + ey * ey);
                if (len < 1e-9) continue;

                double mx = (a.X + b.X) * 0.5, my = (a.Y + b.Y) * 0.5;
                double nx = -ey / len, ny = ex / len;             // unit normal

                foreach (double d in new[] { 1.5, 2.0, 3.0 })
                {
                    var pIn = new PointD(mx + nx * d, my + ny * d);
                    var pOut = new PointD(mx - nx * d, my - ny * d);
                    bool inIsLabel = SampleIsLabel(pIn, labels, w, h, r.Label);
                    bool outIsLabel = SampleIsLabel(pOut, labels, w, h, r.Label);
                    if (inIsLabel == outIsLabel) continue;         // both ink or both background: no info

                    // One side is this label's ink, the other is background. Which side does this
                    // ring's polygon enclose?
                    bool holdsP = PointInPolygon(pIn, r.Points);
                    bool holdsQ = PointInPolygon(pOut, r.Points);

                    if (holdsP && !holdsQ) return +1;              // encloses the ink → outer
                    if (holdsQ && !holdsP) return -1;              // encloses only background → hole
                    if (holdsP && holdsQ) return +1;               // both: outer boundary of a band
                    return 0;
                }
            }
            return 0;
        }

        static bool SampleIsLabel(PointD p, int[] labels, int w, int h, int label)
        {
            int x = (int)Math.Floor(p.X), y = (int)Math.Floor(p.Y);
            if ((uint)x >= (uint)w || (uint)y >= (uint)h) return false;
            return labels[y * w + x] == label;
        }

        public static bool PointInPolygon(PointD p, List<PointD> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                double xi = poly[i].X, yi = poly[i].Y, xj = poly[j].X, yj = poly[j].Y;
                bool intersect = ((yi > p.Y) != (yj > p.Y)) &&
                                 (p.X < (xj - xi) * (p.Y - yi) / (yj - yi + 1e-12) + xi);
                if (intersect) inside = !inside;
            }
            return inside;
        }
    }
}