using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace VectorizeME.Core
{
    public static class Exporters
    {
        static string N(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

        /// <summary>
        /// Labels the UI has unticked. Both exporters honour this: the panel says "untick to exclude
        /// from export", and until this existed the tick only changed the preview.
        /// </summary>
        static HashSet<int> DisabledLabels(VectorizationResult res) =>
            new HashSet<int>(res.Palette.Where(p => !p.Enabled).Select(p => p.LabelIndex));

        public static void WriteSvg(Stream s, VectorizationResult res)
        {
            using var w = new StreamWriter(s, new UTF8Encoding(false), 1 << 14, leaveOpen: true);
            w.NewLine = "\n";
            w.WriteLine("<?xml version=\"1.0\" encoding=\"UTF-8\" ?>");
            w.WriteLine("<!DOCTYPE svg PUBLIC \"-//W3C//DTD SVG 1.1//EN\" \"http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd\">");
            w.WriteLine($"<svg width=\"{res.Width}pt\" height=\"{res.Height}pt\" viewBox=\"0 0 {res.Width} {res.Height}\" version=\"1.1\" xmlns=\"http://www.w3.org/2000/svg\">");
            w.WriteLine("<!-- Traced by VectorizeME; original implementation, no third-party vectoriser -->");
            // Gradient definitions must precede the paths that reference them. userSpaceOnUse keeps the ramp
            // anchored to the image, so a consumer that scales the artwork moves the fill with the shape.
            // A mesh is exported as one clipPath (the region) plus a rect per patch, each with its own
            // userSpaceOnUse linearGradient — plain SVG 1.1, no <meshgradient> needed.
            var hidden = DisabledLabels(res);
            bool anyGrad = res.Layers.Any(l => l.Paths.Count > 0 && !hidden.Contains(l.Label)
                                               && (l.Gradient != null || l.Mesh != null));
            if (anyGrad)
            {
                w.WriteLine("  <defs>");
                foreach (var layer in res.Layers)
                {
                    if (layer.Paths.Count == 0 || hidden.Contains(layer.Label)) continue;

                    if (layer.Mesh != null)
                    {
                        var dAll = new StringBuilder();
                        foreach (var p in layer.Paths) dAll.Append(' ').Append(PathData(p));
                        w.WriteLine($"    <clipPath id=\"clip{layer.Label}\"><path clip-rule=\"nonzero\" d=\"{dAll.ToString().TrimEnd()}\"/></clipPath>");
                        for (int k = 0; k < layer.Mesh.Patches.Count; k++)
                        {
                            var pg = layer.Mesh.Patches[k].Grad;
                            var heads = string.Join(" ", pg.Stops.Select(s =>
                                $"<stop offset=\"{s.T.ToString("0.####", CultureInfo.InvariantCulture)}\" stop-color=\"{s.C.Hex()}\"/>"));
                            w.WriteLine($"    <linearGradient id=\"g{layer.Label}_{k}\" gradientUnits=\"userSpaceOnUse\" " +
                                        $"x1=\"{N(pg.X1)}\" y1=\"{N(pg.Y1)}\" x2=\"{N(pg.X2)}\" y2=\"{N(pg.Y2)}\">{heads}</linearGradient>");
                        }
                        continue;
                    }

                    var g = layer.Gradient;
                    if (g == null) continue;
                    string id = $"grad{layer.Label}";
                    var heads2 = string.Join(" ", g.Stops.Select(s =>
                        $"<stop offset=\"{s.T.ToString("0.####", CultureInfo.InvariantCulture)}\" stop-color=\"{s.C.Hex()}\"/>"));
                    if (g.Kind == GradientKind.Linear)
                        w.WriteLine($"    <linearGradient id=\"{id}\" gradientUnits=\"userSpaceOnUse\" " +
                                    $"x1=\"{N(g.X1)}\" y1=\"{N(g.Y1)}\" x2=\"{N(g.X2)}\" y2=\"{N(g.Y2)}\">{heads2}</linearGradient>");
                    else
                        w.WriteLine($"    <radialGradient id=\"{id}\" gradientUnits=\"userSpaceOnUse\" " +
                                    $"cx=\"{N(g.X1)}\" cy=\"{N(g.Y1)}\" r=\"{N(g.Radius)}\">{heads2}</radialGradient>");
                }
                w.WriteLine("  </defs>");
            }

            foreach (var layer in res.Layers)
            {
                if (layer.Paths.Count == 0 || hidden.Contains(layer.Label)) continue;
                double op = layer.Color.A / 255.0;

                if (layer.Mesh != null)
                {
                    w.WriteLine($"<g clip-path=\"url(#clip{layer.Label})\" opacity=\"{op.ToString("0.00", CultureInfo.InvariantCulture)}\">");
                    for (int k = 0; k < layer.Mesh.Patches.Count; k++)
                    {
                        var mp = layer.Mesh.Patches[k];
                        w.WriteLine($"<rect x=\"{N(mp.X0)}\" y=\"{N(mp.Y0)}\" width=\"{N(mp.X1 - mp.X0)}\" " +
                                    $"height=\"{N(mp.Y1 - mp.Y0)}\" fill=\"url(#g{layer.Label}_{k})\"/>");
                    }
                    w.WriteLine("</g>");
                    continue;
                }

                var d = new StringBuilder();
                foreach (var p in layer.Paths)
                {
                    d.Append(' ').Append(PathData(p));
                }
                string fill = layer.Gradient != null ? $"url(#grad{layer.Label})" : layer.Color.Hex();
                w.WriteLine($"<path fill=\"{fill}\" fill-rule=\"nonzero\" opacity=\"{op.ToString("0.00", CultureInfo.InvariantCulture)}\" d=\"{d.ToString().TrimEnd()}\"/>");
            }
            // Stroked centrelines for line-art labels: constant width per path, round caps and joins.
            foreach (var st in res.Strokes)
            {
                var d = PathDataOpen(st.Path);
                if (d.Length == 0) continue;
                double op = st.Color.A / 255.0;
                w.WriteLine($"<path fill=\"none\" stroke=\"{st.Color.Hex()}\" stroke-width=\"{N(st.Width)}\" " +
                            $"stroke-linecap=\"round\" stroke-linejoin=\"round\" " +
                            $"opacity=\"{op.ToString("0.00", CultureInfo.InvariantCulture)}\" d=\"{d}\"/>");
            }
            w.WriteLine("</svg>");
        }

        /// <summary>Path data for an open centreline: no closing Z.</summary>
        public static string PathDataOpen(FitPath p)
        {
            var sb = new StringBuilder();
            if (p.Segments.Count == 0) return sb.ToString();
            var start = p.Segments[0].P0;
            sb.Append($"M {N(start.X)} {N(start.Y)}");
            foreach (var seg in p.Segments)
            {
                if (seg.IsLine || IsDegenerate(seg))
                    sb.Append($" L {N(seg.P1.X)} {N(seg.P1.Y)}");
                else
                    sb.Append($" C {N(seg.C0.X)} {N(seg.C0.Y)} {N(seg.C1.X)} {N(seg.C1.Y)} {N(seg.P1.X)} {N(seg.P1.Y)}");
            }
            return sb.ToString();
        }

        public static string PathData(FitPath p)
        {
            var sb = new StringBuilder();
            if (p.Segments.Count == 0) return sb.ToString();
            var start = p.Segments[0].P0;
            sb.Append($"M {N(start.X)} {N(start.Y)}");
            foreach (var seg in p.Segments)
            {
                if (seg.IsLine || IsDegenerate(seg))
                    sb.Append($" L {N(seg.P1.X)} {N(seg.P1.Y)}");
                else
                    sb.Append($" C {N(seg.C0.X)} {N(seg.C0.Y)} {N(seg.C1.X)} {N(seg.C1.Y)} {N(seg.P1.X)} {N(seg.P1.Y)}");
            }
            sb.Append(" Z");
            return sb.ToString();
        }

        static bool IsDegenerate(CubicSegment s)
        {
            double d1 = (s.C0 - s.P0).Length, d2 = (s.C1 - s.P1).Length;
            return d1 < 1e-6 && d2 < 1e-6;
        }

        public static void WriteEps(Stream s, VectorizationResult res)
        {
            using var w = new StreamWriter(s, new UTF8Encoding(false), 1 << 14, leaveOpen: true);
            w.NewLine = "\n";
            w.WriteLine("%!PS-Adobe-3.0 EPSF-3.0");
            w.WriteLine($"%%BoundingBox: 0 0 {(int)Math.Ceiling((double)res.Width)} {(int)Math.Ceiling((double)res.Height)}");
            w.WriteLine("%%Creator: VectorizeME");
            w.WriteLine("%%EndComments");
            // PostScript origin is bottom-left: flip y
            w.WriteLine($"0 {res.Height} translate");
            w.WriteLine("1 -1 scale");
            w.WriteLine("1 setlinejoin 1 setlinecap");
            var hiddenEps = DisabledLabels(res);
            foreach (var layer in res.Layers)
            {
                if (layer.Paths.Count == 0 || hiddenEps.Contains(layer.Label)) continue;
                // PostScript 3 could express this as an axial shading, but EPS consumers vary and a partially
// supported file is worse than an honest approximation. The mid stop keeps the average colour
// right; the comment tells a reader why it is flat.
                if (layer.Mesh != null)
                {
                    // EPS has no gradient primitive at all, so a mesh degrades to its average colour.
                    var centre = layer.Mesh.Patches[0].Grad;
                    w.WriteLine("% mesh fill approximated by one colour (SVG export carries the patch gradients)");
                    w.WriteLine($"{F(centre.Stops[centre.Stops.Count / 2].C.R)} {F(centre.Stops[centre.Stops.Count / 2].C.G)} {F(centre.Stops[centre.Stops.Count / 2].C.B)} setrgbcolor");
                }
                else if (layer.Gradient != null)
                {
                    var mid = layer.Gradient.SampleAt(0.5);
                    w.WriteLine($"% gradient fill approximated by its mid colour (SVG export carries the ramp)");
                    w.WriteLine($"{F(mid.R)} {F(mid.G)} {F(mid.B)} setrgbcolor");
                }
                else
                    w.WriteLine($"{F(layer.Color.R)} {F(layer.Color.G)} {F(layer.Color.B)} setrgbcolor");
                w.WriteLine("newpath");
                foreach (var p in layer.Paths)
                {
                    var st = p.Segments[0].P0;
                    w.WriteLine($"{N(st.X)} {N(st.Y)} moveto");
                    foreach (var seg in p.Segments)
                    {
                        if (seg.IsLine || IsDegenerate(seg))
                            w.WriteLine($"{N(seg.P1.X)} {N(seg.P1.Y)} lineto");
                        else
                            w.WriteLine($"{N(seg.C0.X)} {N(seg.C0.Y)} {N(seg.C1.X)} {N(seg.C1.Y)} {N(seg.P1.X)} {N(seg.P1.Y)} curveto");
                    }
                    w.WriteLine("closepath");
                }
                w.WriteLine("eofill");
            }

            // Stroked centrelines (round caps/joins are already set above).
            foreach (var st in res.Strokes)
            {
                if (st.Path.Segments.Count == 0) continue;
                w.WriteLine($"{F(st.Color.R)} {F(st.Color.G)} {F(st.Color.B)} setrgbcolor");
                w.WriteLine($"{N(st.Width)} setlinewidth");
                w.WriteLine("newpath");
                var first = st.Path.Segments[0].P0;
                w.WriteLine($"{N(first.X)} {N(first.Y)} moveto");
                foreach (var seg in st.Path.Segments)
                {
                    if (seg.IsLine || IsDegenerate(seg))
                        w.WriteLine($"{N(seg.P1.X)} {N(seg.P1.Y)} lineto");
                    else
                        w.WriteLine($"{N(seg.C0.X)} {N(seg.C0.Y)} {N(seg.C1.X)} {N(seg.C1.Y)} {N(seg.P1.X)} {N(seg.P1.Y)} curveto");
                }
                w.WriteLine("stroke");
            }

            w.WriteLine("showpage");
            w.WriteLine("%%EOF");
        }

        static string F(byte v) => (v / 255.0).ToString("0.000", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Tiny scanline renderer used to verify a trace numerically: it fills the fitted
    /// Bézier paths back into a raster so the result can be compared with the source image.
    /// </summary>
    public static class PathRasterizer
    {
        public static ImageBuffer Render(VectorizationResult res, int width, int height, bool checkered = false)
        {
            var img = new ImageBuffer(width, height);
            double sx = (double)width / res.Width, sy = (double)height / res.Height;
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int i = (y * width + x) * 4;
                    if (checkered)
                    {
                        bool odd = (((x / 8) + (y / 8)) & 1) == 1;
                        byte v = (byte)(odd ? 170 : 210);
                        img.Pixels[i] = v; img.Pixels[i + 1] = v; img.Pixels[i + 2] = v; img.Pixels[i + 3] = 255;
                    }
                    else { img.Pixels[i] = 255; img.Pixels[i + 1] = 255; img.Pixels[i + 2] = 255; img.Pixels[i + 3] = 255; }
                }

            var hiddenRaster = new HashSet<int>(res.Palette.Where(pe => !pe.Enabled).Select(pe => pe.LabelIndex));
            foreach (var layer in res.Layers)
            {
                if (layer.Paths.Count == 0 || hiddenRaster.Contains(layer.Label)) continue;
                var polys = layer.Paths.Select(p => Flatten(p, sx, sy)).ToList();
                for (int y = 0; y < height; y++)
                {
                    double py = y + 0.5;
                    var cross = new List<(double x, int dir)>();
                    foreach (var poly in polys)
                    {
                        for (int i = 0; i < poly.Count; i++)
                        {
                            var a = poly[i]; var b = poly[(i + 1) % poly.Count];
                            if (Math.Abs(a.Y - b.Y) < 1e-12) continue;
                            if ((a.Y <= py && b.Y > py) || (b.Y <= py && a.Y > py))
                            {
                                double t = (py - a.Y) / (b.Y - a.Y);
                                cross.Add((a.X + t * (b.X - a.X), b.Y > a.Y ? 1 : -1));
                            }
                        }
                    }
                    if (cross.Count == 0) continue;
                    cross.Sort((p, q) => p.x.CompareTo(q.x));

                    // nonzero winding: a span is filled when the winding number after its left
                    // crossing is non-zero. (Testing only transitions from zero drops spans that
                    // are nested inside a double-wound ring.)
                    int winding = 0;
                    for (int k = 0; k + 1 < cross.Count; k++)
                    {
                        winding += cross[k].dir;
                        if (winding == 0) continue;
                        int x0 = (int)Math.Ceiling(cross[k].x - 0.5);
                        int x1 = (int)Math.Floor(cross[k + 1].x - 0.5);
                        var grad = layer.Gradient;
                        bool meshMode = layer.Mesh != null;
                        for (int x = Math.Max(0, x0); x <= Math.Min(width - 1, x1); x++)
                        {
                            int i = (y * width + x) * 4;
                            if (meshMode || grad != null)
                            {
                                // Gradient coordinates live in result space; convert to this render's
                                // pixel space so a rescaled render still maps the ramp correctly.
                                var c = layer.SampleFill(x / sx, y / sy);
                                img.Pixels[i] = c.R;
                                img.Pixels[i + 1] = c.G;
                                img.Pixels[i + 2] = c.B;
                                img.Pixels[i + 3] = c.A;
                            }
                            else
                            {
                                img.Pixels[i] = layer.Color.R;
                                img.Pixels[i + 1] = layer.Color.G;
                                img.Pixels[i + 2] = layer.Color.B;
                                img.Pixels[i + 3] = layer.Color.A;
                            }
                        }
                    }
                }
            }

            // Strokes are painted after the fills: they are ink on top of the regions.
            double sAvg = (sx + sy) / 2.0;
            foreach (var st in res.Strokes)
            {
                if (st.Path.Segments.Count == 0) continue;
                var pts = FlattenOpen(st.Path, sx, sy);
                DrawStroke(img, pts, st.Width * sAvg / 2.0, st.Color);
            }

            return img;
        }

        /// <summary>Flattens an open centreline (no wrap-around segment).</summary>
        static List<PointD> FlattenOpen(FitPath p, double sx, double sy)
        {
            var pts = new List<PointD>();
            foreach (var seg in p.Segments)
            {
                pts.Add(new PointD(seg.P0.X * sx, seg.P0.Y * sy));
                for (int k = 1; k <= 10; k++)
                {
                    var q = CurveFitter.EvalCubic(seg, k / 10.0);
                    pts.Add(new PointD(q.X * sx, q.Y * sy));
                }
            }
            return pts;
        }

        /// <summary>Paints a stroke as overlapping discs along its flattened centreline.</summary>
        static void DrawStroke(ImageBuffer img, List<PointD> pts, double radius, Rgba color)
        {
            int w = img.Width, h = img.Height;
            if (pts.Count == 0 || radius <= 0) return;
            double r2 = radius * radius;

            void Stamp(double px, double py)
            {
                int y0 = (int)Math.Floor(py - radius), y1 = (int)Math.Ceiling(py + radius);
                int x0 = (int)Math.Floor(px - radius), x1 = (int)Math.Ceiling(px + radius);
                for (int y = Math.Max(0, y0); y <= Math.Min(h - 1, y1); y++)
                    for (int x = Math.Max(0, x0); x <= Math.Min(w - 1, x1); x++)
                    {
                        double dx = x + 0.5 - px, dy = y + 0.5 - py;
                        if (dx * dx + dy * dy > r2) continue;
                        int i = (y * w + x) * 4;
                        img.Pixels[i] = color.R;
                        img.Pixels[i + 1] = color.G;
                        img.Pixels[i + 2] = color.B;
                        img.Pixels[i + 3] = color.A;
                    }
            }

            Stamp(pts[0].X, pts[0].Y);
            for (int i = 1; i < pts.Count; i++)
            {
                var a = pts[i - 1]; var b = pts[i];
                double len = Math.Sqrt(a.Dist2(b));
                int steps = Math.Max(1, (int)Math.Ceiling(len / 0.4));
                for (int s = 1; s <= steps; s++)
                {
                    double t = (double)s / steps;
                    Stamp(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);
                }
            }
        }

        internal static List<PointD> Flatten(FitPath p, double sx, double sy)
        {
            var pts = new List<PointD>();
            foreach (var seg in p.Segments)
            {
                pts.Add(new PointD(seg.P0.X * sx, seg.P0.Y * sy));
                if (seg.IsLine)
                {
                    pts.Add(new PointD(seg.P1.X * sx, seg.P1.Y * sy));
                    continue;
                }
                // Subdivide by the control-polygon length rather than a fixed 10 chords. A fixed count
                // gave ~5 px chords on long curves, so the "round-trip" score was partly measuring that
                // polygon: it disagreed with an independent rasteriser on ~6 500 edge pixels, and that
                // disagreement grew to ~1 pp once gradient fills made adjacent layers differ more.
                double approx = Math.Abs(seg.C0.X - seg.P0.X) + Math.Abs(seg.C0.Y - seg.P0.Y)
                              + Math.Abs(seg.C1.X - seg.C0.X) + Math.Abs(seg.C1.Y - seg.C0.Y)
                              + Math.Abs(seg.P1.X - seg.C1.X) + Math.Abs(seg.P1.Y - seg.C1.Y);
                int nseg = (int)Math.Max(8, Math.Min(96, Math.Round(approx / 1.5)));
                for (int k = 1; k <= nseg; k++)
                {
                    var q = CurveFitter.EvalCubic(seg, (double)k / nseg);
                    pts.Add(new PointD(q.X * sx, q.Y * sy));
                }
            }
            return pts;
        }

        /// <summary>Fraction of pixels whose colour matches the reference within tolerance.</summary>
        public static double Match(ImageBuffer a, ImageBuffer b, double tol = 40)
        {
            if (a.Width != b.Width || a.Height != b.Height) return 0;
            int ok = 0, n = a.Width * a.Height;
            for (int i = 0; i < n; i++)
            {
                double dr = a.Pixels[i * 4] - b.Pixels[i * 4];
                double dg = a.Pixels[i * 4 + 1] - b.Pixels[i * 4 + 1];
                double db = a.Pixels[i * 4 + 2] - b.Pixels[i * 4 + 2];
                if (Math.Sqrt(dr * dr + dg * dg + db * db) <= tol) ok++;
            }
            return (double)ok / n;
        }
    }
}