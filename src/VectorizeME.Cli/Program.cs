using System;
using System.IO;
using System.Linq;
using VectorizeME.Core;

namespace VectorizeME.Cli
{
    internal static class Program
    {
        static int Probe(string path)
        {
            var img = ImageCodec.Load(path);
            Console.WriteLine($"size {img.Width}x{img.Height}  transparent={img.HasTransparency()}");
            for (int i = 0; i < 6; i++)
            {
                int x = (img.Width - 1) * i / 5, y = img.Height / 2;
                var (r, g, b, a) = img.Get(x, y);
                Console.WriteLine($"  mid({x},{y}) = {r},{g},{b},{a}");
            }
            var hist = new System.Collections.Generic.Dictionary<int, int>();
            for (int i = 0; i < img.Width * img.Height; i++)
            {
                int key = (img.Pixels[i * 4] << 16) | (img.Pixels[i * 4 + 1] << 8) | img.Pixels[i * 4 + 2];
                hist.TryGetValue(key, out int c); hist[key] = c + 1;
            }
            Console.WriteLine($"distinct colours: {hist.Count}");
            foreach (var kv in hist.OrderByDescending(kv => kv.Value).Take(10))
                Console.WriteLine($"   #{kv.Key:x6}  {kv.Value} px");
            foreach (int k in new[] { 2, 4, 6, 8, 12, 16 })
            {
                var q = new Quantizer { AutoColors = false, MaxColors = k };
                var pal = q.Build(img, img.Width * img.Height, out var asg);
                double err = 0;
                for (int i = 0; i < asg.Length; i++)
                {
                    var c = pal[asg[i]].Color;
                    double dr = img.Pixels[i * 4] - c.R, dg = img.Pixels[i * 4 + 1] - c.G, db = img.Pixels[i * 4 + 2] - c.B;
                    err += Math.Sqrt(dr * dr + dg * dg + db * db);
                }
                err /= asg.Length;
                Console.WriteLine($"k={k,2}: produced {pal.Count} colours, mean err {err:F1}");
            }
            return 0;
        }

        static int DebugLabels(string path)
        {
            var img = ImageCodec.Load(path);
            var opts = new VectorizeOptions { Quality = QualityPreset.High, AutoColors = true };
            var res = Vectorizer.Run(img, opts);

            Console.WriteLine($"Image: {img.Width}x{img.Height}");
            Console.WriteLine($"Result: {res.Width}x{res.Height}");
            Console.WriteLine($"Palette: {res.Palette.Count} colors");
            for (int i = 0; i < res.Palette.Count; i++)
                Console.WriteLine($"  {i}: {res.Palette[i].Color.Hex()} count={res.Palette[i].PixelCount}");

            int w = res.Width, h = res.Height;
            Console.WriteLine($"\nBorder labels (top row):");
            for (int x = 0; x < Math.Min(w, 20); x++)
                Console.Write($"{res.Labels[x]} ");
            Console.WriteLine();

            Console.WriteLine($"Border labels (bottom row):");
            for (int x = 0; x < Math.Min(w, 20); x++)
                Console.Write($"{res.Labels[(h-1)*w + x]} ");
            Console.WriteLine();

            Console.WriteLine($"Border labels (left col):");
            for (int y = 0; y < Math.Min(h, 20); y++)
                Console.Write($"{res.Labels[y*w]} ");
            Console.WriteLine();

            Console.WriteLine($"Border labels (right col):");
            for (int y = 0; y < Math.Min(h, 20); y++)
                Console.Write($"{res.Labels[y*w + w-1]} ");
            Console.WriteLine();

            // Check for label 0 at borders
            int label0AtBorder = 0;
            for (int x = 0; x < w; x++) if (res.Labels[x] == 0 || res.Labels[(h-1)*w + x] == 0) label0AtBorder++;
            for (int y = 0; y < h; y++) if (res.Labels[y*w] == 0 || res.Labels[y*w + w-1] == 0) label0AtBorder++;
            Console.WriteLine($"\nLabel 0 pixels at border: {label0AtBorder}");

            // Check label 6 (transparent) at border
            int label6AtBorder = 0;
            for (int x = 0; x < w; x++) if (res.Labels[x] == 6 || res.Labels[(h-1)*w + x] == 6) label6AtBorder++;
            for (int y = 0; y < h; y++) if (res.Labels[y*w] == 6 || res.Labels[y*w + w-1] == 6) label6AtBorder++;
            Console.WriteLine($"Label 6 (transparent) pixels at border: {label6AtBorder}");

            // Render label map
            var labelImg = new ImageBuffer(w, h);
            var colors = new Rgba[res.Palette.Count + 1];
            for (int i = 0; i < res.Palette.Count; i++) colors[i] = res.Palette[i].Color;
            colors[res.Palette.Count] = new Rgba(255, 0, 255); // magenta for transparent

            for (int i = 0; i < w * h; i++) {
                int lab = res.Labels[i];
                var c = lab >= 0 && lab < colors.Length ? colors[lab] : new Rgba(255, 255, 255);
                labelImg.Pixels[i*4] = c.R; labelImg.Pixels[i*4+1] = c.G; labelImg.Pixels[i*4+2] = c.B; labelImg.Pixels[i*4+3] = 255;
            }
            PngCodec.Save(@"C:\Users\CPU\VectorizeME\testout\labelmap.png", labelImg);
            Console.WriteLine("Saved labelmap.png");
            return 0;
        }

        static int Main(string[] rawArgs)
        {
            if (rawArgs.Length == 0 || rawArgs[0] is "-h" or "--help")
            {
                Console.WriteLine(@"VectorizeME CLI - bitmap to vector tracer

  vme trace <input.png> <output.svg|.eps> [options]
  vme verify <input.png> [--render out.png] [options]
  vme probe <input.png>
  vme debug <input.png>
  vme selftest                 generate fixtures, trace, re-render, check fidelity + exporters

Options
  --colors N        palette size (default 12)      --auto / --fixed
  --quality q       low | medium | high | veryhigh
  --smooth v        0..1 contour smoothness        (default 0.5)
  --minregion N     drop regions smaller than N px (default 4)
  --corner v        corner sensitivity 0..1        (default 0.62)
  --maxdim N        working resolution cap         (default 1600)
  --removebg        drop background-coloured pixels
  --no-strokes      disable the centreline/stroke pass (fill everything)
  --simplify v      0..0.8 simplification bias (fewer nodes, higher fit error)
  --denoise         3x3 median before tracing (JPEG speckle)
  --upscale         bilinear 2x upscale before tracing
  --contrast g      contrast gain about mid-grey (1.0 = off)
");
                return 0;
            }

            string cmd = rawArgs[0];
            var args = rawArgs.Skip(1).ToArray();

            // no input file: generates its own fixtures, so CI needs nothing but a built binary
            if (cmd == "selftest") return SelfTest.Run();

            if (args.Length < 1) { Console.Error.WriteLine("missing input"); return 2; }

            if (cmd == "probe") return Probe(args[0]);
            if (cmd == "debug") return DebugLabels(args[0]);
            if (cmd == "convert")
            {
                if (args.Length < 2) { Console.Error.WriteLine("usage: vme convert <in> <out.png>"); return 2; }
                try
                {
                    var src = ImageCodec.Load(args[0]);
                    PngCodec.Save(args[1], src);
                    Console.WriteLine($"{args[0]} ({ImageCodec.DescribeFormat(File.ReadAllBytes(args[0]))}) -> " +
                                      $"{args[1]}  {src.Width}x{src.Height}");
                    return 0;
                }
                catch (Exception ex) when (ex is InvalidDataException || ex is NotSupportedException)
                {
                    Console.Error.WriteLine($"{args[0]}: {ex.Message}");
                    return 3;
                }
            }

            var input = args[0];
            string output = null;
            var opts = new VectorizeOptions();
            bool verify = cmd == "verify";
            string renderPath = null;
            int onlyLabel = -1;

            for (int i = 1; i < args.Length; i++)
            {
                string a = args[i];
                switch (a)
                {
                    case "--colors": opts.NumColors = int.Parse(args[++i]); opts.AutoColors = false; break;
                    case "--auto": opts.AutoColors = true; break;
                    case "--fixed": opts.AutoColors = false; break;
                    case "--quality": opts.Quality = Enum.Parse<QualityPreset>(args[++i], true); break;
                    case "--smooth": opts.Smoothness = double.Parse(args[++i]); break;
                    case "--minregion": opts.MinRegionPixels = int.Parse(args[++i]); break;
                    case "--corner": opts.CornerThreshold = double.Parse(args[++i]); break;
                    case "--maxdim": opts.MaxDimension = int.Parse(args[++i]); break;
                    case "--removebg": opts.RemoveBackground = true; break;
                    case "--no-strokes": opts.StrokePass = false; break;
                    case "--strokes": opts.StrokePass = true; break;
                    case "--gradients": opts.Gradients = true; break;
                    case "--no-gradients": opts.Gradients = false; break;
                    case "--only": onlyLabel = int.Parse(args[++i]); break;
                    case "--render": renderPath = args[++i]; break;
                    case "--simplify": opts.Simplify = double.Parse(args[++i]); break;
                    case "--denoise": opts.PreprocessDenoise = true; break;
                    case "--upscale": opts.PreprocessUpscale = true; break;
                    case "--contrast": opts.PreprocessContrast = double.Parse(args[++i]); break;
                    default:
                        if (!a.StartsWith("--")) output = a;
                        break;
                }
            }

            ImageBuffer img;
            try { img = ImageCodec.Load(input); }
            catch (Exception ex) { Console.Error.WriteLine($"cannot read {input}: {ex.Message}"); return 3; }

            var res = Vectorizer.Run(img, opts);
            if (onlyLabel >= 0)
            {
                res.Layers = res.Layers.Where(l => l.Label == onlyLabel).ToList();
                res.Strokes = res.Strokes.Where(s => s.Label == onlyLabel).ToList();
            }
            Console.WriteLine($"source      : {img.Width}x{img.Height}  transparent={img.HasTransparency()}");
            Console.WriteLine($"working     : {res.Width}x{res.Height}");
            Console.WriteLine($"colors      : {res.Palette.Count} ({(opts.AutoColors ? "auto" : "fixed")})");
            foreach (var p in res.Palette.Take(20))
                Console.WriteLine($"    {p.Color.Hex()}  {p.PixelCount,8} px  {p.Share(res.Width * res.Height) * 100,5:F1}%");
            Console.WriteLine($"rings       : {res.Rings.Count}");
            Console.WriteLine($"paths       : {res.TotalPaths}  nodes={res.TotalNodes}  strokes={res.TotalStrokes}");
            var sw = res.Strokes.Select(x => x.Width).ToList();
            if (sw.Count > 0)
                Console.WriteLine($"stroke width: {sw.Average():F2}px avg (min {sw.Min():F2}, max {sw.Max():F2})");
            Console.WriteLine($"fit error   : mean={res.MeanFitError:F3}px max={res.MaxFitError:F3}px");
            Console.WriteLine($"colour err  : mean={res.MeanColorError:F2}/255");
            Console.WriteLine($"time        : {res.ElapsedMs} ms");

            if (!verify && output != null)
            {
                using var fs = File.Create(output);
                if (output.EndsWith(".eps", StringComparison.OrdinalIgnoreCase)) Exporters.WriteEps(fs, res);
                else Exporters.WriteSvg(fs, res);
                Console.WriteLine($"written     : {output} ({new FileInfo(output).Length} bytes)");
            }

            if (verify)
            {
                var render = PathRasterizer.Render(res, res.Width, res.Height);
                var src = img.DownscaleTo(opts.MaxDimension);
                // Pre-processing can change the working size (a 2x upscale), so align the source with
                // the result before comparing -- otherwise every pixel "differs" and coverage reads 0%.
                if (src.Width != res.Width || src.Height != res.Height) src = src.ResizeTo(res.Width, res.Height);
                // compare on a common opaque backdrop so transparent source pixels are not counted as errors
                var srcFlat = src.FlattenOn(255, 255, 255);
                var renFlat = render.FlattenOn(255, 255, 255);
                double match = PathRasterizer.Match(srcFlat, renFlat, 48);

                // segmentation-only comparison: how good is the region map before any curves
                var segImg = new ImageBuffer(res.Width, res.Height);
                for (int i = 0; i < res.Width * res.Height; i++)
                {
                    int lab = res.Labels[i];
                    if (lab < 0 || lab >= res.Palette.Count) { segImg.Pixels[i * 4 + 3] = 0; continue; }
                    var c = res.Palette[lab].Color;
                    segImg.Pixels[i * 4] = c.R; segImg.Pixels[i * 4 + 1] = c.G; segImg.Pixels[i * 4 + 2] = c.B;
                    segImg.Pixels[i * 4 + 3] = 255;
                }
                double segMatch = PathRasterizer.Match(srcFlat, segImg.FlattenOn(255, 255, 255), 48);
                Console.WriteLine($"segmentation: {segMatch * 100:F2}% pixels within tolerance");
                Console.WriteLine($"round-trip  : {match * 100:F2}% pixels within tolerance");
                if (renderPath != null)
                {
                    PngCodec.Save(renderPath, render);
                    PngCodec.Save(renderPath.Replace(".png", "_seg.png"), segImg);
                    Console.WriteLine($"rendered    : {renderPath}");
                }
            }
            return 0;
        }
    }
}