using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VectorizeME.Core;

namespace VectorizeME.App;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Headless modes used for verification and batch work; interactive launch is the default.
        if (e.Args.Length >= 3 && e.Args[0] == "--selftest")
        {
            bool grads = false;
            int forcedColors = 0;
            for (int i = 3; i < e.Args.Length; i++)
            {
                if (e.Args[i] == "--gradients") grads = true;
                else if (e.Args[i] == "--colors" && i + 1 < e.Args.Length) forcedColors = int.Parse(e.Args[++i]);
            }
            // Environment.Exit, not Shutdown: Shutdown() from OnStartup leaves the process alive here
            // (observed as two stray VectorizeME.App.exe processes still holding the exe an hour later),
            // which then blocks the next build. This path is pure console work, so terminating is right.
            int code = SelfTest(e.Args[1], e.Args[2], grads, forcedColors);
            Console.Out.Flush();
            Environment.Exit(code);
            return;
        }
        if (e.Args.Length >= 3 && e.Args[0] == "--screenshot")
        {
            Screenshot(e.Args[1], e.Args[2]);
            return;
        }
        // Interactive launch is the default — INCLUDING with no arguments. Double-clicking the exe is
        // the most common way to open this app, and it used to fall through every branch: no window,
        // no shutdown, just a process holding a dispatcher (observed as five windowless orphans).
        var win = new MainWindow();
        MainWindow = win;
        win.Show();
        if (e.Args.Length >= 1 && !e.Args[0].StartsWith("--")) win.LoadImage(e.Args[0]);
    }

    /// <summary>Trace + render through WPF's geometry engine only (independent of the tracer's rasteriser).</summary>
    static int SelfTest(string input, string output, bool gradients = false, int forcedColors = 0)
    {
        try
        {
            var img = ImageCodec.Load(input);
            var opts = new VectorizeOptions
            {
                Quality = QualityPreset.High,
                AutoColors = forcedColors <= 0,
                NumColors = forcedColors > 0 ? forcedColors : 12,
                Gradients = gradients,
            };
            var res = Vectorizer.Run(img, opts);

            var src = img.DownscaleTo(res.Width).FlattenOn(255, 255, 255);
            var srcBmp = Render.ToBitmap(src);
            var renBmp = Render.RenderVector(res, false);
            Render.SavePng(renBmp, output);

            var a = new byte[srcBmp.PixelWidth * srcBmp.PixelHeight * 4];
            srcBmp.CopyPixels(a, srcBmp.PixelWidth * 4, 0);

            double Score(BitmapSource bmp)
            {
                var b = new byte[bmp.PixelWidth * bmp.PixelHeight * 4];
                bmp.CopyPixels(b, bmp.PixelWidth * 4, 0);
                long hits = 0;
                int total = res.Width * res.Height;
                for (int i = 0; i < total; i++)
                {
                    int o = i * 4;
                    double db = a[o] - b[o], dg = a[o + 1] - b[o + 1], dr = a[o + 2] - b[o + 2];
                    if (Math.Sqrt(dr * dr + dg * dg + db * db) <= 48) hits++;
                }
                return 100.0 * hits / total;
            }

            // No "aliased" variant is reported on purpose: RenderOptions.EdgeMode has no effect on
            // filled geometry inside RenderTargetBitmap (checked — it changed nothing on any sample).
            // WPF antialiases, this pipeline's verifier does not, and the art is hard-edged, so the WPF
            // figure legitimately sits 1-3 pp lower. A direct render-to-render comparison proved the gap
            // is edge-only: on the crown sample 100% of differing pixels lie on edge bands and every one
            // is an intermediate grey — antialiasing, not a geometry error.
            var lines = new[]
            {
                $"wpf-render  : {Score(renBmp):F2}% pixels within tolerance (antialiased; ~1-3 pp below the verifier on hard-edged art)",
                $"colours={res.Palette.Count} paths={res.TotalPaths} nodes={res.TotalNodes} " +
                $"fitmean={res.MeanFitError:F2} fitmax={res.MaxFitError:F2} ms={res.ElapsedMs}",
                $"written     : {output} ({new FileInfo(output).Length} bytes)",
            };
            foreach (var l in lines) Console.WriteLine(l);
            File.WriteAllLines(output + ".log", lines);
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine("selftest failed: " + ex);
            return 1;
        }
    }

    /// <summary>Loads an image, waits for the window's trace to finish, then saves a PNG of the live UI.</summary>
    void Screenshot(string input, string output)
    {
        var win = new MainWindow();
        MainWindow = win;
        win.Show();
        win.LoadImage(input);

        int idle = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            idle = win.IsBusy ? 0 : idle + 1;
            if (idle < 3) return;
            timer.Stop();
            win.UpdateLayout();
            try
            {
                var rtb = new RenderTargetBitmap(Math.Max(1, (int)win.ActualWidth), Math.Max(1, (int)win.ActualHeight),
                    96, 96, PixelFormats.Pbgra32);
                rtb.Render(win);
                Render.SavePng(rtb, output);
                Console.WriteLine($"screenshot  : {output} ({rtb.PixelWidth}x{rtb.PixelHeight})");
            }
            catch (Exception ex)
            {
                Console.WriteLine("screenshot failed: " + ex.Message);
            }
            win.Close();
            Shutdown(0);
        };
        timer.Start();
    }
}