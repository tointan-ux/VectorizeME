using System;
using System.Collections.Generic;
using System.IO;
using VectorizeME.Core;

namespace VectorizeME.Cli
{
    /// <summary>
    /// Self-contained regression run: generates its own fixtures, traces them, rasterises the result and
    /// compares against the source. No external images, no third-party code — so CI can run it anywhere
    /// and it fails on a real fidelity regression rather than on a missing file.
    ///
    /// The floors below are calibrated: each one sits a little under the value measured on the commit
    /// that introduced this test, so ordinary noise passes and a genuine drop does not.
    /// </summary>
    static class SelfTest
    {
        sealed class Case
        {
            public string Name;
            public Func<ImageBuffer> Make;
            public double Floor;
            public bool Gradients;
        }

        static List<Case> Cases() => new List<Case>
        {
            new Case { Name = "flat-shapes",  Make = FlatShapes,   Floor = 0.995 },
            new Case { Name = "disc-and-ring", Make = DiscAndRing, Floor = 0.993 },
            new Case { Name = "line-art",     Make = LineArt,      Floor = 0.995 },
            new Case { Name = "transparent",  Make = Transparent,  Floor = 0.993 },
            new Case { Name = "gradient",     Make = GradientPanel, Floor = 0.995, Gradients = true },
        };

        public static int Run()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "vme-selftest");
            Directory.CreateDirectory(tmpDir);

            bool allOk = true;
            Console.WriteLine($"{"case",-15}{"palette",8}{"paths",7}{"match",9}{"floor",8}  exporters");
            foreach (var c in Cases())
            {
                var img = c.Make();
                var opts = new VectorizeOptions
                {
                    AutoColors = true,
                    Quality = QualityPreset.High,
                    Gradients = c.Gradients,
                };

                var res = Vectorizer.Run(img, opts);
                var render = PathRasterizer.Render(res, res.Width, res.Height);
                var src = img.DownscaleTo(opts.MaxDimension).FlattenOn(255, 255, 255);
                var ren = render.FlattenOn(255, 255, 255);
                double match = PathRasterizer.Match(src, ren, 48);
                bool pass = match >= c.Floor;
                allOk &= pass;

                // Exporters must produce a file that starts the way its format requires.
                string svg = Path.Combine(tmpDir, c.Name + ".svg");
                string eps = Path.Combine(tmpDir, c.Name + ".eps");
                using (var fs = File.Create(svg)) Exporters.WriteSvg(fs, res);
                using (var fs = File.Create(eps)) Exporters.WriteEps(fs, res);
                string svgHead = File.ReadAllText(svg).TrimStart().Substring(0, Math.Min(40, File.ReadAllText(svg).TrimStart().Length));
                string epsHead = File.ReadAllText(eps);
                epsHead = epsHead.Substring(0, Math.Min(20, epsHead.Length));
                bool svgOk = svgHead.StartsWith("<svg") || svgHead.StartsWith("<?xml");
                bool epsOk = epsHead.StartsWith("%!PS");

                // PNG encoder round-trip must be lossless, which the decoder comparison cannot see.
                string png = Path.Combine(tmpDir, c.Name + ".png");
                PngCodec.Save(png, img);
                var back = ImageCodec.Load(png);
                bool pngOk = back.Width == img.Width && back.Height == img.Height
                             && PngEqual(img, back);

                string exporters = $"svg={(svgOk ? "ok" : "BAD")} eps={(epsOk ? "ok" : "BAD")} png={(pngOk ? "exact" : "BAD")}";
                Console.WriteLine($"{c.Name,-15}{res.Palette.Count,8}{res.TotalPaths,7}{match * 100,8:F2}%{c.Floor * 100,7:F1}%  {exporters}"
                                  + (pass ? "" : "   <-- BELOW FLOOR"));
                allOk &= svgOk && epsOk && pngOk;
            }

            Console.WriteLine(allOk ? "\nselftest: PASS" : "\nselftest: FAIL");
            return allOk ? 0 : 1;
        }

        static bool PngEqual(ImageBuffer a, ImageBuffer b)
        {
            if (a.Pixels.Length != b.Pixels.Length) return false;
            for (int i = 0; i < a.Pixels.Length; i++)
                if (a.Pixels[i] != b.Pixels[i]) return false;
            return true;
        }

        // ---- fixtures -------------------------------------------------------------------------

        const int N = 256;

        static ImageBuffer Canvas(byte r, byte g, byte b)
        {
            var img = new ImageBuffer(N, N);
            for (int i = 0; i < N * N; i++)
            {
                img.Pixels[i * 4] = r; img.Pixels[i * 4 + 1] = g; img.Pixels[i * 4 + 2] = b;
                img.Pixels[i * 4 + 3] = 255;
            }
            return img;
        }

        static void Rect(ImageBuffer img, int x0, int y0, int x1, int y1, byte r, byte g, byte b)
        {
            for (int y = Math.Max(0, y0); y < Math.Min(img.Height, y1); y++)
                for (int x = Math.Max(0, x0); x < Math.Min(img.Width, x1); x++)
                {
                    int i = (y * img.Width + x) * 4;
                    img.Pixels[i] = r; img.Pixels[i + 1] = g; img.Pixels[i + 2] = b; img.Pixels[i + 3] = 255;
                }
        }

        static ImageBuffer FlatShapes()
        {
            var img = Canvas(255, 255, 255);
            Rect(img, 20, 30, 110, 90, 30, 60, 180);
            Rect(img, 130, 30, 230, 90, 220, 40, 50);
            Rect(img, 20, 110, 110, 200, 40, 150, 70);
            Rect(img, 130, 110, 230, 200, 245, 180, 30);
            Rect(img, 60, 150, 190, 175, 20, 20, 20);
            return img;
        }

        static ImageBuffer DiscAndRing()
        {
            var img = Canvas(255, 255, 255);
            double cx = N / 2.0, cy = N / 2.0;
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    double d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    int i = (y * N + x) * 4;
                    if (d < 100 && d > 62) { img.Pixels[i] = 40; img.Pixels[i + 1] = 90; img.Pixels[i + 2] = 200; }
                    else if (d < 40) { img.Pixels[i] = 230; img.Pixels[i + 1] = 60; img.Pixels[i + 2] = 40; }
                }
            return img;                     // the disc is an island inside a hole: nesting matters
        }

        static ImageBuffer LineArt()
        {
            var img = Canvas(255, 255, 255);
            for (int x = 30; x < 226; x++)
            {
                Rect(img, x, 60, x + 1, 62, 10, 10, 10);        // 2 px horizontal stroke
                Rect(img, x, 190, x + 1, 192, 10, 10, 10);
            }
            for (int y = 60; y < 192; y++)
            {
                Rect(img, 30, y, 32, y + 1, 10, 10, 10);        // 2 px vertical stroke
                Rect(img, 224, y, 226, y + 1, 10, 10, 10);
            }
            for (int i = 0; i < 40; i++) Rect(img, 120 + i, 120 + i, 122 + i, 122 + i, 10, 10, 10);  // thin diagonal
            return img;
        }

        static ImageBuffer Transparent()
        {
            var img = Canvas(0, 0, 0);
            for (int i = 0; i < N * N; i++) img.Pixels[i * 4 + 3] = 0;      // fully transparent backdrop
            double cx = N / 2.0, cy = N / 2.0;
            for (int y = 0; y < N; y++)
                for (int x = 0; x < N; x++)
                {
                    double d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                    if (d > 105) continue;
                    int i = (y * N + x) * 4;
                    // soft edge over the outer few pixels: exercises alpha compositing, not just cutout
                    double a = d > 100 ? (105 - d) / 5.0 : 1.0;
                    img.Pixels[i] = 200; img.Pixels[i + 1] = 30; img.Pixels[i + 2] = 120;
                    img.Pixels[i + 3] = (byte)Math.Round(a * 255);
                }
            return img;
        }

        static ImageBuffer GradientPanel()
        {
            var img = Canvas(255, 255, 255);
            Rect(img, 24, 24, 232, 150, 0, 0, 0);
            for (int y = 24; y < 150; y++)
            {
                double t = (y - 24) / 126.0;
                for (int x = 24; x < 232; x++)
                {
                    int i = (y * N + x) * 4;
                    // Dark-to-orange vertical ramp: one ramp should explain it without a mesh.
                    img.Pixels[i] = (byte)Math.Round(30 + t * 225);
                    img.Pixels[i + 1] = (byte)Math.Round(10 + t * 130);
                    img.Pixels[i + 2] = (byte)Math.Round(60 + t * 0);
                }
            }
            Rect(img, 40, 170, 216, 220, 30, 30, 30);
            return img;
        }
    }
}
