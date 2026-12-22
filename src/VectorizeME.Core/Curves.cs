using System;
using System.Collections.Generic;
using System.Linq;

namespace VectorizeME.Core
{
    public sealed class CurveOptions
    {
        /// <summary>Pre-fit smoothing passes (kept for API compatibility; 0 disables smoothing).</summary>
        public int SmoothPasses { get; set; } = 1;
        /// <summary>
        /// Staircase-removal (1-2-1 binomial) passes applied before the quadratic prior.
        /// Vector Magic has the same stage separately as Preprocessor::reduce_noise_order.
        /// </summary>
        public int NoisePasses { get; set; } = 2;
        /// <summary>
        /// Weight of the second-difference (curvature) penalty in the pre-fit quadratic solve.
        /// 0 = follow the traced polyline exactly, higher = straighter/fewer nodes.
        /// </summary>
        public double PriorLambda { get; set; } = 1.5;
        /// <summary>Cosine threshold for corner detection: 1.0 = never a corner, -1.0 = always.</summary>
        public double CornerCosine { get; set; } = 0.62;
        /// <summary>Ramer-Douglas-Peucker tolerance in pixels applied before fitting.</summary>
        public double SimplifyTolerance { get; set; } = 0.35;
        /// <summary>Maximum distance a fitted cubic may stray from the traced boundary.</summary>
        public double FitTolerance { get; set; } = 0.4;
        public int MaxFitIterations { get; set; } = 12;
        public int MaxFitDepth { get; set; } = 16;
        /// <summary>Drop fitted curves whose endpoints are closer than this (pixel).</summary>
        public double MinSegmentLength { get; set; } = 0.8;
    }

    public sealed class CubicSegment
    {
        public PointD P0, C0, C1, P1;
        public bool IsLine;   // exported as L instead of C
        public CubicSegment(PointD p0, PointD c0, PointD c1, PointD p1, bool isLine = false)
        { P0 = p0; C0 = c0; C1 = c1; P1 = p1; IsLine = isLine; }
    }

    public sealed class FitPath
    {
        public List<CubicSegment> Segments = new List<CubicSegment>();
        public bool IsClosed = true;
        public int Label;
        public double MaxError;
        public double MeanError;
        public int NodeCount => Segments.Count + 1;
    }

    /// <summary>
    /// Boundary polyline -> smooth cubic path.
    ///
    /// Pipeline: corner-preserving smoothing of the pixel staircase, corner detection by
    /// turning angle, Douglas-Peucker point reduction, then independent least-squares cubic
    /// Beziers fitted between consecutive corners (Schneider's method: tangent-constrained
    /// normal equations with Newton reparameterisation and recursive splitting at the point
    /// of worst error).
    /// </summary>
    public static class CurveFitter
    {
        public static FitPath Fit(List<PointD> ring, int label, CurveOptions opt)
        {
            if (ring.Count < 3) return new FitPath { Label = label };

            var corners = FindCorners(ring, opt.CornerCosine);

            // The curvature prior is a smoothing prior: on most outlines it removes staircase
            // noise and cuts node count, but on thin or tightly curved features it can shrink the
            // ring and lose area. Rather than commit to one weight, fit with and without it and
            // keep the better result (the same "select then keep" decision the binary makes
            // explicit with BezierFitter::selectKeepers).
            var smoothed = FitWith(ring, label, opt, corners, opt.PriorLambda);
            var raw = FitWith(ring, label, opt, corners, 0.0);

            if (raw.Segments.Count == 0) return smoothed;
            if (smoothed.Segments.Count == 0) return raw;

            // Prefer the prior when it is no worse than the raw fit; it is what gives clean output.
            bool priorWins = smoothed.MaxError <= raw.MaxError + 0.02;
            var keep = priorWins ? smoothed : raw;
            keep.IsClosed = true;
            return keep;
        }

        /// <summary>
        /// Fits an open polyline (a stroke centreline). Same machinery as the closed-ring fit,
        /// but corners include both endpoints, smoothing does not wrap, and no closing segment
        /// is produced.
        /// </summary>
        public static FitPath FitOpen(List<PointD> line, int label, CurveOptions opt)
        {
            var path = new FitPath { Label = label, IsClosed = false };
            if (line.Count < 2) return path;
            if (line.Count == 2)
            {
                var a = line[0]; var b = line[1];
                path.Segments.Add(new CubicSegment(a, a, b, b, true));
                path.MaxError = 0; path.MeanError = 0;
                return path;
            }

            var pts = new List<PointD>(line);
            // Two passes is the measured optimum for a thinned spine: fewer leaves the staircase,
            // more bends the centreline away from the ink it is supposed to run down the middle of.
            int openPasses = 2;
            for (int i = 0; i < openPasses; i++)
                pts = ReduceNoiseOpen(pts);

            var corners = FindCornersOpen(pts, opt.CornerCosine);

            for (int ci = 0; ci + 1 < corners.Count; ci++)
            {
                int first = corners[ci], last = corners[ci + 1];
                if (last - first < 1) continue;
                var piece = pts.GetRange(first, last - first + 1);
                var tangents = TangentsAt(piece);
                FitCubicRecursive(piece, 0, piece.Count - 1, tangents.start, tangents.end,
                                  opt.FitTolerance, opt, path.Segments, 0, label);
            }

            Measure(path, line);
            return path;
        }

        /// <summary>1-2-1 pass over an open polyline; endpoints stay put.</summary>
        static List<PointD> ReduceNoiseOpen(List<PointD> pts)
        {
            int n = pts.Count;
            if (n < 3) return pts;
            var outp = new List<PointD>(n) { pts[0] };
            for (int i = 1; i < n - 1; i++)
            {
                var prev = pts[i - 1];
                var next = pts[i + 1];
                outp.Add(new PointD((prev.X + 2 * pts[i].X + next.X) / 4.0,
                                    (prev.Y + 2 * pts[i].Y + next.Y) / 4.0));
            }
            outp.Add(pts[n - 1]);
            return outp;
        }

        /// <summary>Corners of an open polyline: both endpoints always qualify.</summary>
        static List<int> FindCornersOpen(List<PointD> pts, double cosThreshold)
        {
            int n = pts.Count;
            var res = new List<int> { 0 };
            int step = Math.Max(1, n / 200);
            for (int i = 1; i < n - 1; i++)
            {
                int a = Math.Max(0, i - step), b = Math.Min(n - 1, i + step);
                var u = (pts[i] - pts[a]).Normalized;
                var v = (pts[b] - pts[i]).Normalized;
                double cos = u.X * v.X + u.Y * v.Y;
                if (cos < cosThreshold) res.Add(i);
            }
            if (res[res.Count - 1] != n - 1) res.Add(n - 1);
            return res;
        }

        static FitPath FitWith(List<PointD> ring, int label, CurveOptions opt, List<int> corners, double lambda)
        {
            var path = new FitPath { Label = label };
            var pts = new List<PointD>(ring);

            // Stage 1: staircase removal (Preprocessor::reduce_noise_order in the original). This
            // is what collapses the pixel-crack jaggies cheaply; without it the later fitter has
            // to spend a node per staircase step.
            for (int i = 0; i < opt.NoisePasses; i++)
                pts = ReduceNoise(pts, corners);

            // Stage 2: quadratic curvature prior (ContourSmoother::findQuadraticPriorJacobian).
            for (int i = 0; i < opt.SmoothPasses; i++)
                pts = SmoothQuadraticPrior(pts, lambda, corners);

            if (corners.Count == 0) corners = new List<int> { 0 };

            var ordered = corners.OrderBy(c => c).ToList();

            // The piece loop is a local function so the fallback can run only when the normal corner
            // set yields nothing. Corner detection can fire on every vertex of a jittery staircase
            // ring; each 2-point piece then fails the minimum-length test and the ring fits to ZERO
            // segments — which silently deleted an entire outer boundary (the black layer of a
            // line-art logo lost its frame, so the hole rings filled the background instead).
            void Build(List<int> cornerList, List<CubicSegment> into)
            {
                for (int ci = 0; ci < cornerList.Count; ci++)
                {
                    int start = cornerList[ci];
                    int end = cornerList[(ci + 1) % cornerList.Count];
                    bool wrap = ci == cornerList.Count - 1;
                    var piece = ExtractPiece(pts, start, end, wrap);
                    if (piece.Count < 2) continue;

                    var reduced = Simplify(piece, opt.SimplifyTolerance);
                    if (reduced.Count < 2) continue;

                    var tangents = TangentsAt(reduced);
                    var t1 = tangents.start; var t2 = tangents.end;
                    double dist = reduced[0].Dist2(reduced[reduced.Count - 1]);
                    // A single-corner ring is one closed loop whose endpoints coincide by
                    // construction, so the minimum-length test does not apply to it.
                    bool fullLoop = start == end;
                    if (!fullLoop && dist < opt.MinSegmentLength * opt.MinSegmentLength) continue;

                    FitCubicRecursive(reduced, 0, reduced.Count - 1, t1, t2,
                                      Math.Sqrt(dist) * opt.FitTolerance > 0 ? opt.FitTolerance : 0.4,
                                      opt, into, 0, label);
                }
            }

            var segs = new List<CubicSegment>();
            Build(ordered, segs);
            if (segs.Count == 0 && ordered.Count != 1)
            {
                // Retry as one smooth closed loop rather than returning geometry-less.
                segs.Clear();
                Build(new List<int> { 0 }, segs);
            }
            path.Segments.AddRange(segs);

            path.IsClosed = true;
            // Measure against the ORIGINAL traced ring, never the smoothed copy: a prior that
            // shrinks the outline must show up as error, otherwise it always looks good.
            Measure(path, ring);
            return path;
        }

        /// <summary>
        /// Fallback geometry for a ring the fitter could not handle: straight segments through the
        /// simplified points. Ugly but never empty — a dropped ring is worse than a polygonal one,
        /// because a missing outer boundary makes nonzero fill paint the hole solid.
        /// </summary>
        public static FitPath Polyline(List<PointD> pts, int label, double tolerance)
        {
            var path = new FitPath { Label = label, IsClosed = true };
            var reduced = Simplify(pts, tolerance);
            if (reduced.Count < 3) return path;
            for (int i = 0; i < reduced.Count; i++)
            {
                var a = reduced[i];
                var b = reduced[(i + 1) % reduced.Count];
                path.Segments.Add(new CubicSegment(a, a, b, b, true));
            }
            return path;
        }

        static void Measure(FitPath path, List<PointD> reference)
        {
            if (path.Segments.Count == 0) return;
            double max = 0, sum = 0; int n = 0;
            foreach (var s in path.Segments)
            {
                for (int k = 1; k < 8; k++)
                {
                    var p = EvalCubic(s, k / 8.0);
                    double d2 = double.MaxValue;
                    foreach (var r in reference) d2 = Math.Min(d2, p.Dist2(r));
                    double d = Math.Sqrt(d2);
                    max = Math.Max(max, d); sum += d; n++;
                }
            }
            path.MaxError = max;
            path.MeanError = n == 0 ? 0 : sum / n;
        }

        static List<PointD> ExtractPiece(List<PointD> pts, int start, int end, bool wrap)
        {
            var piece = new List<PointD>();
            int i = start;
            while (true)
            {
                piece.Add(pts[i]);
                if (i == end && !(wrap && piece.Count == 1)) break;
                i = (i + 1) % pts.Count;
                if (piece.Count > pts.Count) break;
            }
            if (!wrap && end > start) { /* already complete */ }
            return piece;
        }

        // ---- smoothing ---------------------------------------------------------------
        /// <summary>
        /// 1-2-1 binomial pass that removes the pixel staircase but leaves anchored corners
        /// untouched. Cheap and local, so it runs before the global curvature solve.
        /// </summary>
        static List<PointD> ReduceNoise(List<PointD> pts, List<int> corners)
        {
            int n = pts.Count;
            if (n < 5) return pts;
            var isCorner = new bool[n];
            foreach (int c in corners)
                if ((uint)c < (uint)n) isCorner[c] = true;

            var outp = new List<PointD>(n);
            for (int i = 0; i < n; i++)
            {
                if (isCorner[i]) { outp.Add(pts[i]); continue; }
                var prev = pts[(i - 1 + n) % n];
                var next = pts[(i + 1) % n];
                outp.Add(new PointD((prev.X + 2 * pts[i].X + next.X) / 4.0,
                                    (prev.Y + 2 * pts[i].Y + next.Y) / 4.0));
            }
            return outp;
        }
        // Vector Magic's ContourSmoother exposes "findQuadraticPriorJacobian" and a Hessian
        // solve (computeHessianAmub -> LAPACK). That is a regularised least-squares problem,
        // not an iterative filter, so this does the same thing here: minimise
        //     E(x) = sum_i w_i |x_i - p_i|^2  +  lambda * sum_i |x_{i-1} - 2x_i + x_{i+1}|^2
        // over the closed ring. The data term pins corners (large w), the curvature term
        // removes the pixel staircase. Solved with conjugate gradients on the SPD system,
        // which is the tridiagonal-plus-corners analogue of the banded Hessian solve.
        static List<PointD> SmoothQuadraticPrior(List<PointD> pts, double lambda, List<int> corners)
        {
            int n = pts.Count;
            if (n < 5 || lambda <= 1e-9) return pts;

            var w = new double[n];
            for (int i = 0; i < n; i++) w[i] = 1.0;
            foreach (int c in corners)
                if ((uint)c < (uint)n) w[c] = 40.0;   // anchors: the prior must not round corners off

            var px = new double[n]; var py = new double[n];
            for (int i = 0; i < n; i++) { px[i] = pts[i].X; py[i] = pts[i].Y; }

            double[] sx = SolveSmoothing(px, w, lambda, n);
            double[] sy = SolveSmoothing(py, w, lambda, n);

            var outp = new List<PointD>(n);
            for (int i = 0; i < n; i++) outp.Add(new PointD(sx[i], sy[i]));
            return outp;
        }

        /// <summary>CG solve of (W + lambda*D'D) x = W p for a closed ring.</summary>
        static double[] SolveSmoothing(double[] p, double[] w, double lambda, int n)
        {
            double[] Apply(double[] v)
            {
                var r = new double[n];
                for (int i = 0; i < n; i++) r[i] = w[i] * v[i];
                // curvature term: (D'D v)_i = v_{i-2} - 4v_{i-1} + 6v_i - 4v_{i+1} + v_{i+2}
                for (int i = 0; i < n; i++)
                {
                    int im2 = (i - 2 + n) % n, im1 = (i - 1 + n) % n;
                    int ip1 = (i + 1) % n, ip2 = (i + 2) % n;
                    r[i] += lambda * (v[im2] - 4 * v[im1] + 6 * v[i] - 4 * v[ip1] + v[ip2]);
                }
                return r;
            }

            var target = new double[n];
            for (int i = 0; i < n; i++) target[i] = w[i] * p[i];

            var x = (double[])p.Clone();
            var r0 = new double[n];
            for (int i = 0; i < n; i++) r0[i] = target[i] - Apply(x)[i];
            var dir = (double[])r0.Clone();
            double rs = Dotv(r0, r0);
            double tol = 1e-10 * Math.Max(1.0, Dotv(target, target));
            int maxIter = Math.Min(200, Math.Max(20, n / 4));

            for (int it = 0; it < maxIter && rs > tol; it++)
            {
                var ad = Apply(dir);
                double dAd = Dotv(dir, ad);
                if (Math.Abs(dAd) < 1e-18) break;
                double alpha = rs / dAd;
                for (int i = 0; i < n; i++) { x[i] += alpha * dir[i]; r0[i] -= alpha * ad[i]; }
                double rsNew = Dotv(r0, r0);
                double beta = rsNew / rs;
                for (int i = 0; i < n; i++) dir[i] = r0[i] + beta * dir[i];
                rs = rsNew;
            }
            return x;
        }

        static double Dotv(double[] a, double[] b)
        {
            double s = 0;
            for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
            return s;
        }

        public static List<int> FindCorners(List<PointD> pts, double cosThreshold)
        {
            int n = pts.Count;
            var res = new List<int>();
            int step = Math.Max(1, n / 400);
            for (int i = 0; i < n; i++)
            {
                var prev = pts[(i - step + n) % n];
                var next = pts[(i + step) % n];
                var a = (pts[i] - prev).Normalized;
                var b = (next - pts[i]).Normalized;
                double cos = a.X * b.X + a.Y * b.Y;
                if (cos < cosThreshold) res.Add(i);
            }
            // thin the corner list so corners are not 2px apart
            var thinned = new List<int>();
            foreach (int c in res)
            {
                if (thinned.Count == 0) { thinned.Add(c); continue; }
                int last = thinned[thinned.Count - 1];
                int gap = c - last;
                if (gap > Math.Max(2, n / 200)) thinned.Add(c);
                else
                {
                    // keep the sharper one
                    if (Sharpness(pts, c, step) > Sharpness(pts, last, step)) thinned[thinned.Count - 1] = c;
                }
            }
            return thinned;
        }

        static double Sharpness(List<PointD> pts, int i, int step)
        {
            int n = pts.Count;
            var a = (pts[i] - pts[(i - step + n) % n]).Normalized;
            var b = (pts[(i + step) % n] - pts[i]).Normalized;
            return -(a.X * b.X + a.Y * b.Y);
        }

        // ---- simplification ----------------------------------------------------------
        public static List<PointD> Simplify(List<PointD> pts, double eps)
        {
            if (pts.Count < 3 || eps <= 0) return pts;
            var keep = new bool[pts.Count];
            keep[0] = keep[pts.Count - 1] = true;
            var stack = new Stack<(int, int)>();
            stack.Push((0, pts.Count - 1));
            while (stack.Count > 0)
            {
                var (a, b) = stack.Pop();
                double maxD = 0; int idx = -1;
                for (int i = a + 1; i < b; i++)
                {
                    double d = PointLineDistance(pts[i], pts[a], pts[b]);
                    if (d > maxD) { maxD = d; idx = i; }
                }
                if (idx >= 0 && maxD > eps)
                {
                    keep[idx] = true;
                    stack.Push((a, idx));
                    stack.Push((idx, b));
                }
            }
            var outp = new List<PointD>();
            for (int i = 0; i < pts.Count; i++) if (keep[i]) outp.Add(pts[i]);
            return outp;
        }

        static double PointLineDistance(PointD p, PointD a, PointD b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-12) return Math.Sqrt(p.Dist2(a));
            return Math.Abs(dy * p.X - dx * p.Y + b.X * a.Y - b.Y * a.X) / len;
        }

        static (PointD start, PointD end) TangentsAt(List<PointD> pts)
        {
            var start = (pts[1] - pts[0]).Normalized;
            int n = pts.Count;
            var end = (pts[n - 2] - pts[n - 1]).Normalized;
            if (start.Length < 1e-9) start = new PointD(1, 0);
            if (end.Length < 1e-9) end = new PointD(-1, 0);
            return (start, end);
        }

        // ---- Schneider cubic fitting --------------------------------------------------
        static void FitCubicRecursive(List<PointD> d, int first, int last, PointD t1, PointD t2,
                                      double error, CurveOptions opt, List<CubicSegment> outp, int depth, int label)
        {
            int count = last - first + 1;
            if (count == 2)
            {
                double dist = Math.Sqrt(d[first].Dist2(d[last]));
                double k = dist / 3.0;
                outp.Add(new CubicSegment(d[first], d[first] + t1 * k, d[last] + t2 * k, d[last]));
                return;
            }

            if (depth > opt.MaxFitDepth)
            {
                outp.Add(new CubicSegment(d[first], d[first] + t1 * (Math.Sqrt(d[first].Dist2(d[last])) / 3), d[last] + t2 * (Math.Sqrt(d[first].Dist2(d[last])) / 3), d[last]));
                return;
            }

            var u = ChordLengthParameterize(d, first, last);
            var bez = GenerateBezier(d, first, last, u, t1, t2);
            var (maxErr, splitIdx) = ComputeMaxError(d, first, last, bez, u);

            if (maxErr < error) { outp.Add(bez); return; }

            if (maxErr < error * 4)
            {
                for (int it = 0; it < opt.MaxFitIterations; it++)
                {
                    var uPrime = Reparameterize(d, first, last, u, bez);
                    var nb = GenerateBezier(d, first, last, uPrime, t1, t2);
                    var (ne, ns) = ComputeMaxError(d, first, last, nb, uPrime);
                    if (ne < maxErr) { u = uPrime; bez = nb; maxErr = ne; splitIdx = ns; }
                    else break;
                    if (maxErr < error) break;
                }
                if (maxErr < error) { outp.Add(bez); return; }
            }

            splitIdx = Math.Clamp(splitIdx, first + 1, last - 1);
            var centerTangent = (d[splitIdx - 1] - d[splitIdx + 1]).Normalized;
            FitCubicRecursive(d, first, splitIdx, t1, centerTangent, error, opt, outp, depth + 1, label);
            FitCubicRecursive(d, splitIdx, last, centerTangent * -1, t2, error, opt, outp, depth + 1, label);
        }

        static double[] ChordLengthParameterize(List<PointD> d, int first, int last)
        {
            var u = new double[last - first + 1];
            u[0] = 0;
            for (int i = first + 1; i <= last; i++)
                u[i - first] = u[i - first - 1] + Math.Sqrt(d[i].Dist2(d[i - 1]));
            double total = u[u.Length - 1];
            if (total <= 1e-12) total = 1;
            for (int i = 0; i < u.Length; i++) u[i] /= total;
            return u;
        }

        static CubicSegment GenerateBezier(List<PointD> d, int first, int last, double[] u, PointD t1, PointD t2)
        {
            int n = u.Length;
            var a1 = new PointD[n];
            var a2 = new PointD[n];
            for (int i = 0; i < n; i++)
            {
                a1[i] = t1 * B1(u[i]);
                a2[i] = t2 * B2(u[i]);
            }

            double c00 = 0, c01 = 0, c11 = 0, x0 = 0, x1 = 0;
            var p0 = d[first]; var p3 = d[last];
            for (int i = 0; i < n; i++)
            {
                c00 += Dot(a1[i], a1[i]);
                c01 += Dot(a1[i], a2[i]);
                c11 += Dot(a2[i], a2[i]);
                var tmp = d[first + i] - (p0 * B0(u[i]) + p0 * B1(u[i]) + p3 * B2(u[i]) + p3 * B3(u[i]));
                x0 += Dot(a1[i], tmp);
                x1 += Dot(a2[i], tmp);
            }

            double det = c00 * c11 - c01 * c01;
            double alphaL = 0, alphaR = 0;
            if (Math.Abs(det) > 1e-12)
            {
                alphaL = (x0 * c11 - x1 * c01) / det;
                alphaR = (c00 * x1 - c01 * x0) / det;
            }

            double segLen = Math.Sqrt(p0.Dist2(p3));
            double eps = 1e-6 * segLen;
            double maxAlpha = Math.Max(eps * 10, segLen * 2.5);
            if (alphaL < eps || alphaR < eps)
            {
                double d3 = segLen / 3.0;
                alphaL = alphaR = d3;
            }
            // A near-antiparallel tangent pair can ask for enormous handles; capping them keeps
            // the curve inside the neighbourhood of the segment so the error test can split it.
            alphaL = Math.Clamp(alphaL, eps, maxAlpha);
            alphaR = Math.Clamp(alphaR, eps, maxAlpha);
            return new CubicSegment(p0, p0 + t1 * alphaL, p3 + t2 * alphaR, p3);
        }

        static (double, int) ComputeMaxError(List<PointD> d, int first, int last, CubicSegment bez, double[] u)
        {
            double maxDist = 0; int splitIdx = (first + last) / 2;
            for (int i = 1; i < u.Length - 1; i++)
            {
                var p = EvalCubic(bez, u[i]);
                double dist = p.Dist2(d[first + i]);
                if (dist >= maxDist) { maxDist = dist; splitIdx = first + i; }
            }
            return (Math.Sqrt(maxDist), splitIdx);
        }

        static double[] Reparameterize(List<PointD> d, int first, int last, double[] u, CubicSegment bez)
        {
            var outp = new double[u.Length];
            for (int i = 0; i < u.Length; i++)
                outp[i] = NewtonRaphson(bez, d[first + i], u[i]);
            return outp;
        }

        static double NewtonRaphson(CubicSegment q, PointD p, double u)
        {
            var qu = EvalCubic(q, u);
            var q1 = Derivative1(q, u);   // first derivative
            var q2 = Derivative2(q, u);   // second derivative
            double num = (qu.X - p.X) * q1.X + (qu.Y - p.Y) * q1.Y;
            double den = q1.X * q1.X + q1.Y * q1.Y + (qu.X - p.X) * q2.X + (qu.Y - p.Y) * q2.Y;
            if (Math.Abs(den) < 1e-12) return u;
            double r = u - num / den;
            return Math.Clamp(r, 0, 1);
        }

        public static PointD EvalCubic(CubicSegment s, double t)
        {
            double mt = 1 - t;
            double b0 = mt * mt * mt, b1 = 3 * mt * mt * t, b2 = 3 * mt * t * t, b3 = t * t * t;
            return new PointD(b0 * s.P0.X + b1 * s.C0.X + b2 * s.C1.X + b3 * s.P1.X,
                              b0 * s.P0.Y + b1 * s.C0.Y + b2 * s.C1.Y + b3 * s.P1.Y);
        }

        static PointD Derivative1(CubicSegment s, double t)
        {
            double mt = 1 - t;
            double b0 = 3 * mt * mt, b1 = 6 * mt * t, b2 = 3 * t * t;
            return new PointD(b0 * (s.C0.X - s.P0.X) + b1 * (s.C1.X - s.C0.X) + b2 * (s.P1.X - s.C1.X),
                              b0 * (s.C0.Y - s.P0.Y) + b1 * (s.C1.Y - s.C0.Y) + b2 * (s.P1.Y - s.C1.Y));
        }

        static PointD Derivative2(CubicSegment s, double t)
        {
            double mt = 1 - t;
            return new PointD(6 * mt * (s.C1.X - 2 * s.C0.X + s.P0.X) + 6 * t * (s.P1.X - 2 * s.C1.X + s.C0.X),
                              6 * mt * (s.C1.Y - 2 * s.C0.Y + s.P0.Y) + 6 * t * (s.P1.Y - 2 * s.C1.Y + s.C0.Y));
        }

        static double Dot(PointD a, PointD b) => a.X * b.X + a.Y * b.Y;
        static double B0(double u) { double m = 1 - u; return m * m * m; }
        static double B1(double u) { double m = 1 - u; return 3 * u * m * m; }
        static double B2(double u) { double m = 1 - u; return 3 * u * u * m; }
        static double B3(double u) => u * u * u;
    }
}