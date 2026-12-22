using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VectorizeME.Core;

namespace VectorizeME.App;

/// <summary>
/// Adapters between the tracer's own raster/geometry types and WPF. The vector rendering here
/// goes through WPF's geometry engine (not the tracer's own scanline filler), so what the UI
/// shows is an independent check of the exported path data.
/// </summary>
public static class Render
{
    public static BitmapSource ToBitmap(ImageBuffer img)
    {
        var bmp = BitmapSource.Create(img.Width, img.Height, 96, 96,
            PixelFormats.Bgra32, null, ToBgra(img), img.Width * 4);
        bmp.Freeze();
        return bmp;
    }

    static byte[] ToBgra(ImageBuffer img)
    {
        var outBuf = new byte[img.Width * img.Height * 4];
        for (int i = 0; i < img.Width * img.Height; i++)
        {
            byte r = img.Pixels[i * 4], g = img.Pixels[i * 4 + 1], b = img.Pixels[i * 4 + 2], a = img.Pixels[i * 4 + 3];
            outBuf[i * 4] = b; outBuf[i * 4 + 1] = g; outBuf[i * 4 + 2] = r; outBuf[i * 4 + 3] = a;
        }
        return outBuf;
    }

    /// <summary>Palette swatch view: every pixel replaced by its assigned palette colour.</summary>
    public static ImageBuffer QuantizedView(VectorizationResult res, ImageBuffer src)
    {
        var o = new ImageBuffer(res.Width, res.Height);
        for (int i = 0; i < res.Width * res.Height; i++)
        {
            int lab = i < res.Labels.Length ? res.Labels[i] : -1;
            if (lab < 0 || lab >= res.Palette.Count)
            {
                o.Pixels[i * 4] = 255; o.Pixels[i * 4 + 1] = 255; o.Pixels[i * 4 + 2] = 255; o.Pixels[i * 4 + 3] = 0;
                continue;
            }
            var c = res.Palette[lab].Color;
            o.Pixels[i * 4] = c.R; o.Pixels[i * 4 + 1] = c.G; o.Pixels[i * 4 + 2] = c.B; o.Pixels[i * 4 + 3] = 255;
        }
        return o;
    }

    /// <summary>Region view: each region gets a distinct hue so segmentation can be judged directly.</summary>
    public static ImageBuffer RegionView(VectorizationResult res)
    {
        var o = new ImageBuffer(res.Width, res.Height);
        var rnd = new Random(7);
        var hue = new Color[res.Palette.Count];
        for (int i = 0; i < res.Palette.Count; i++)
            hue[i] = Hsv((i * 0.618034) % 1.0, 0.55, 0.95);
        for (int i = 0; i < res.Width * res.Height; i++)
        {
            int lab = i < res.Labels.Length ? res.Labels[i] : -1;
            if (lab < 0 || lab >= res.Palette.Count)
            {
                o.Pixels[i * 4 + 3] = 0;
                continue;
            }
            var c = hue[lab];
            o.Pixels[i * 4] = c.R; o.Pixels[i * 4 + 1] = c.G; o.Pixels[i * 4 + 2] = c.B; o.Pixels[i * 4 + 3] = 255;
        }
        return o;
    }

    static Color Hsv(double h, double s, double v)
    {
        double r = 0, g = 0, b = 0;
        double i = Math.Floor(h * 6);
        double f = h * 6 - i, p = v * (1 - s), q = v * (1 - f * s), t = v * (1 - (1 - f) * s);
        switch ((int)i % 6)
        {
            case 0: r = v; g = t; b = p; break;
            case 1: r = q; g = v; b = p; break;
            case 2: r = p; g = v; b = t; break;
            case 3: r = p; g = q; b = v; break;
            case 4: r = t; g = p; b = v; break;
            default: r = v; g = p; b = q; break;
        }
        return Color.FromRgb((byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }

    /// <summary>Builds one geometry per enabled layer, using nonzero winding like the exporter.</summary>
    public static DrawingGroup BuildDrawing(VectorizationResult res, bool showNodes, Func<int, bool>? enabled = null)
    {
        var group = new DrawingGroup();
        foreach (var layer in res.Layers)
        {
            if (enabled != null && !enabled(layer.Label)) continue;
            var geo = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var ctx = geo.Open())
            {
                foreach (var path in layer.Paths)
                {
                    if (path.Segments.Count == 0) continue;
                    ctx.BeginFigure(new Point(path.Segments[0].P0.X, path.Segments[0].P0.Y), true, true);
                    foreach (var seg in path.Segments)
                    {
                        if (seg.IsLine)
                            ctx.LineTo(new Point(seg.P1.X, seg.P1.Y), true, false);
                        else
                        {
                            var c0 = new Point(seg.C0.X, seg.C0.Y);
                            var c1 = new Point(seg.C1.X, seg.C1.Y);
                            var p1 = new Point(seg.P1.X, seg.P1.Y);
                            if (IsFlat(seg)) ctx.LineTo(p1, true, false);
                            else ctx.BezierTo(c0, c1, p1, true, false);
                        }
                    }
                }
            }
            geo.Freeze();

            // Mesh: clip the region once, then paint one gradient per patch inside the clip. Mirrors the
            // SVG export exactly (clipPath + rects), so both renderers show the same thing.
            if (layer.Mesh != null)
            {
                var meshGroup = new DrawingGroup { ClipGeometry = geo };
                foreach (var patch in layer.Mesh.Patches)
                {
                    var stopsM = new GradientStopCollection();
                    foreach (var st in patch.Grad.Stops)
                        stopsM.Add(new GradientStop(Color.FromRgb(st.C.R, st.C.G, st.C.B), st.T));
                    var bg = new LinearGradientBrush(stopsM,
                        new Point(patch.Grad.X1, patch.Grad.Y1),
                        new Point(patch.Grad.X2, patch.Grad.Y2))
                    { MappingMode = BrushMappingMode.Absolute };
                    bg.Freeze();
                    var rect = new RectangleGeometry(new Rect(
                        patch.X0, patch.Y0, Math.Max(0.1, patch.X1 - patch.X0), Math.Max(0.1, patch.Y1 - patch.Y0)));
                    rect.Freeze();
                    meshGroup.Children.Add(new GeometryDrawing(bg, null, rect));
                }
                meshGroup.Freeze();
                group.Children.Add(meshGroup);
                continue;
            }

            Brush brush;
            if (layer.Gradient is GradientSpec g && g.Stops.Count > 0)
            {
                var stops = new GradientStopCollection();
                foreach (var stop in g.Stops)
                    stops.Add(new GradientStop(Color.FromRgb(stop.C.R, stop.C.G, stop.C.B), stop.T));
                if (g.Kind == GradientKind.Linear)
                {
                    var lg = new LinearGradientBrush(stops, new Point(g.X1, g.Y1), new Point(g.X2, g.Y2))
                    {
                        MappingMode = BrushMappingMode.Absolute,
                    };
                    brush = lg;
                }
                else
                {
                    double r = Math.Max(0.01, g.Radius);
                    var rg = new RadialGradientBrush(stops)
                    {
                        MappingMode = BrushMappingMode.Absolute,
                        Center = new Point(g.X1, g.Y1),
                        GradientOrigin = new Point(g.X1, g.Y1),
                        RadiusX = r,
                        RadiusY = r,
                    };
                    brush = rg;
                }
                brush.Freeze();
            }
            else
            {
                var sb = new SolidColorBrush(Color.FromRgb(layer.Color.R, layer.Color.G, layer.Color.B));
                sb.Freeze();
                brush = sb;
            }
            group.Children.Add(new GeometryDrawing(brush, null, geo));

            if (showNodes)
            {
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(220, 255, 90, 120)), 0.7);
                foreach (var path in layer.Paths)
                {
                    foreach (var seg in path.Segments)
                    {
                        group.Children.Add(Handle(new Point(seg.C0.X, seg.C0.Y), new Point(seg.P0.X, seg.P0.Y), pen));
                        group.Children.Add(Handle(new Point(seg.C1.X, seg.C1.Y), new Point(seg.P1.X, seg.P1.Y), pen));
                    }
                }
            }
        }
        group.Freeze();
        return group;
    }

    static bool IsFlat(CubicSegment s)
    {
        double d1 = (s.C0 - s.P0).Length, d2 = (s.C1 - s.P1).Length;
        return d1 < 1e-6 && d2 < 1e-6;
    }

    /// <summary>Stroked centrelines: round caps and joins, width taken from the source ink.</summary>
    public static DrawingGroup BuildStrokeDrawing(VectorizationResult res, Func<int, bool>? enabled = null)
    {
        var group = new DrawingGroup();
        foreach (var st in res.Strokes)
        {
            if (enabled != null && !enabled(st.Label)) continue;
            if (st.Path.Segments.Count == 0) continue;

            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                var first = st.Path.Segments[0].P0;
                ctx.BeginFigure(new Point(first.X, first.Y), false, false);
                foreach (var seg in st.Path.Segments)
                {
                    var p1 = new Point(seg.P1.X, seg.P1.Y);
                    if (seg.IsLine || IsFlat(seg)) ctx.LineTo(p1, true, false);
                    else ctx.BezierTo(new Point(seg.C0.X, seg.C0.Y), new Point(seg.C1.X, seg.C1.Y), p1, true, false);
                }
            }
            geo.Freeze();

            var brush = new SolidColorBrush(Color.FromRgb(st.Color.R, st.Color.G, st.Color.B));
            brush.Freeze();
            var pen = new Pen(brush, Math.Max(0.4, st.Width))
            {
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round,
            };
            pen.Freeze();
            group.Children.Add(new GeometryDrawing(null, pen, geo));
        }
        group.Freeze();
        return group;
    }

    static GeometryDrawing Handle(Point ctrl, Point anchor, Pen pen)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(anchor, false, false);
            ctx.LineTo(ctrl, true, false);
            ctx.BeginFigure(new Point(ctrl.X - 1.2, ctrl.Y), true, true);
            ctx.LineTo(new Point(ctrl.X + 1.2, ctrl.Y), true, false);
            ctx.LineTo(new Point(ctrl.X, ctrl.Y - 1.2), true, false);
            ctx.LineTo(new Point(ctrl.X, ctrl.Y + 1.2), true, false);
        }
        g.Freeze();
        return new GeometryDrawing(null, pen, g);
    }

    public static BitmapSource RenderVector(VectorizationResult res, bool showNodes, bool transparentBg = false, Func<int, bool>? enabled = null, bool antialias = true)
    {
        int w = res.Width, h = res.Height;
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            if (!transparentBg)
                dc.DrawRectangle(new SolidColorBrush(Colors.White), null, new Rect(0, 0, w, h));
            dc.DrawDrawing(BuildDrawing(res, showNodes, enabled));
            dc.DrawDrawing(BuildStrokeDrawing(res, enabled));
        }
        // The verifier's own rasteriser is hard-edged, so an antialiased WPF render legitimately
        // scores lower on a flat logo: every boundary pixel becomes an intermediate colour that the
        // source (also hard-edged there) does not contain. Expose the switch so the self-test can
        // report both numbers and the gap is explained rather than mistaken for a geometry bug.
        if (!antialias) RenderOptions.SetEdgeMode(dv, EdgeMode.Aliased);
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public static void SavePng(BitmapSource bmp, string path)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    /// <summary>Composites a transparent image over white for display.</summary>
    public static BitmapSource FlattenForDisplay(ImageBuffer img) => ToBitmap(img.FlattenOn(255, 255, 255));

    /// <summary>
    /// Display path that keeps the alpha channel, so the transparency checkerboard behind the canvas
    /// shows through. FlattenForDisplay is for comparisons (where a common backdrop is required), not
    /// for looking at an image whose transparency is the point.
    /// </summary>
    public static BitmapSource DisplayBitmap(ImageBuffer img) => ToBitmap(img);
}