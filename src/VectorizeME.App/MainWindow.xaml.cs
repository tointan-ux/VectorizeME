using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using VectorizeME.Core;

namespace VectorizeME.App;

public partial class MainWindow : Window
{
    enum ViewMode { Original, Palette, Regions, Vector }

    readonly ObservableCollection<PaletteRow> _rows = new();
    ImageBuffer? _source;
    VectorizationResult? _result;
    string? _path;
    ViewMode _mode = ViewMode.Original;
    bool _busy;
    bool _suspendEvents;

    /// <summary>True while a trace is running (used by the headless screenshot driver).</summary>
    public bool IsBusy => _busy;

    public MainWindow()
        {
            _suspendEvents = true;
            InitializeComponent();
            _suspendEvents = false;
            PaletteList.ItemsSource = _rows;
            Loaded += (_, __) => UpdateTabStyles();
        }

        // ---------------------------------------------------------------- options
    VectorizeOptions CurrentOptions()
    {
        var q = (QualityBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "Medium";
        return new VectorizeOptions
        {
            AutoColors = AutoColorsCheck.IsChecked == true,
            NumColors = (int)ColorsSlider.Value,
            Quality = Enum.Parse<QualityPreset>(q, true),
            Smoothness = SmoothSlider.Value,
            MinRegionPixels = (int)MinRegionSlider.Value,
            CornerThreshold = CornerSlider.Value,
            RemoveBackground = RemoveBgCheck.IsChecked == true,
            StrokePass = StrokeCheck.IsChecked == true,
            Gradients = GradientCheck.IsChecked == true,
                    };
    }

    void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_suspendEvents) return;
        ColorsSlider.IsEnabled = AutoColorsCheck.IsChecked != true;
        if (_source != null) StartTrace();
    }

    void Slider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suspendEvents || ColorsValue == null) return;
            ColorsValue.Text = ((int)ColorsSlider.Value).ToString();
            if (SmoothValue != null) SmoothValue.Text = SmoothSlider.Value.ToString("0.00");
            if (MinRegionValue != null) MinRegionValue.Text = ((int)MinRegionSlider.Value).ToString();
            if (CornerValue != null) CornerValue.Text = CornerSlider.Value.ToString("0.00");
        }

    void View_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suspendEvents) return;
        Redraw();
    }

    // ---------------------------------------------------------------- input
    void OpenButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Images (*.png;*.jpg;*.jpeg;*.bmp)|*.png;*.jpg;*.jpeg;*.bmp|" +
                     "PNG (*.png)|*.png|JPEG (*.jpg;*.jpeg)|*.jpg;*.jpeg|BMP (*.bmp)|*.bmp|All files (*.*)|*.*",
        };
        if (dlg.ShowDialog(this) == true) LoadImage(dlg.FileName);
    }

    void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0) LoadImage(files[0]);
    }

    public void LoadImage(string path)
    {
        try
        {
            _source = ImageCodec.Load(path);
            _path = path;
            FileNameText.Text = $"{Path.GetFileName(path)}  ·  {_source.Width}×{_source.Height}";
            HintText.Visibility = Visibility.Collapsed;
            TraceButton.IsEnabled = true;
            ExportSvgButton.IsEnabled = false;
            ExportEpsButton.IsEnabled = false;
            _result = null;
            _rows.Clear();
            StatusText.Text = $"Loaded {Path.GetFileName(path)} — {_source.Width}×{_source.Height} px"
                              + (_source.HasTransparency() ? ", has alpha" : "");
            StartTrace();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Cannot read image", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------------------------------------------------------------- tracing
    void TraceButton_Click(object sender, RoutedEventArgs e) => StartTrace();

    async void StartTrace()
    {
        if (_source == null || _busy) return;
        _busy = true;
        BusyPanel.Visibility = Visibility.Visible;
        TraceButton.IsEnabled = false;
        var opts = CurrentOptions();
        var src = _source;
        var sw = Stopwatch.StartNew();

        try
        {
            var result = await Task.Run(() => Vectorizer.Run(src, opts));
            _result = result;
            sw.Stop();
            PopulatePalette(result);
            ShowStats(result);
            ExportSvgButton.IsEnabled = true;
            ExportEpsButton.IsEnabled = true;
            StatusText.Text = $"Traced {Path.GetFileName(_path)} — {result.Palette.Count} colours, "
                              + $"{result.TotalPaths} paths, {result.TotalNodes} nodes, {sw.ElapsedMilliseconds} ms";
            Redraw();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Trace failed: " + ex.Message;
        }
        finally
        {
            _busy = false;
            BusyPanel.Visibility = Visibility.Collapsed;
            TraceButton.IsEnabled = _source != null;
        }
    }

    void PopulatePalette(VectorizationResult res)
    {
        _rows.Clear();
        int total = res.Width * res.Height;
        foreach (var p in res.Palette)
        {
            _rows.Add(new PaletteRow
            {
                Index = p.LabelIndex,
                Enabled = p.Enabled,
                Hex = p.Color.Hex(),
                Share = (p.Share(total) * 100).ToString("0.0") + "%",
                Brush = new SolidColorBrush(Color.FromRgb(p.Color.R, p.Color.G, p.Color.B)),
                Owner = this,
            });
        }
    }

    void ShowStats(VectorizationResult res)
    {
        StatColors.Text = res.Palette.Count.ToString();
        StatPaths.Text = res.TotalPaths.ToString();
        StatNodes.Text = res.TotalNodes.ToString();
        StatStrokes.Text = res.TotalStrokes.ToString();
        StatFit.Text = $"{res.MeanFitError:F2} / {res.MaxFitError:F2} px";
        StatTime.Text = res.ElapsedMs + " ms";
        StatCoverage.Text = ComputeCoverage(res).ToString("0.0") + "%";
    }

    /// <summary>Share of pixels whose traced colour matches the source within tolerance.</summary>
    double ComputeCoverage(VectorizationResult res)
    {
        if (_source == null) return 0;
        var flat = _source.DownscaleTo(res.Width);
        if (flat.Width != res.Width || flat.Height != res.Height) return 0;
        var render = Render.RenderVector(res, false);
        var srcBmp = Render.ToBitmap(flat.FlattenOn(255, 255, 255));

        var srcPix = new byte[srcBmp.PixelWidth * srcBmp.PixelHeight * 4];
        srcBmp.CopyPixels(srcPix, srcBmp.PixelWidth * 4, 0);
        var renPix = new byte[render.PixelWidth * render.PixelHeight * 4];
        render.CopyPixels(renPix, render.PixelWidth * 4, 0);

        long ok = 0; int n = res.Width * res.Height;
        for (int i = 0; i < n; i++)
        {
            int b = i * 4;
            // BGRA both sides
            double db = srcPix[b] - renPix[b], dg = srcPix[b + 1] - renPix[b + 1], dr = srcPix[b + 2] - renPix[b + 2];
            if (Math.Sqrt(dr * dr + dg * dg + db * db) <= 48) ok++;
        }
        return 100.0 * ok / n;
    }

    // ---------------------------------------------------------------- views
    void Tab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string tag)
            _mode = tag switch
            {
                "palette" => ViewMode.Palette,
                "regions" => ViewMode.Regions,
                "vector" => ViewMode.Vector,
                _ => ViewMode.Original,
            };
        UpdateTabStyles();
        Redraw();
    }

    void UpdateTabStyles()
    {
        foreach (var (btn, mode) in new[]
                 {
                     (TabOriginal, ViewMode.Original), (TabPalette, ViewMode.Palette),
                     (TabRegions, ViewMode.Regions), (TabVector, ViewMode.Vector)
                 })
        {
            bool on = mode == _mode;
            btn.Foreground = on ? (Brush)FindResource("Text") : (Brush)FindResource("Muted");
            btn.Background = on ? new SolidColorBrush(Color.FromRgb(0x1E, 0x22, 0x2C)) : Brushes.Transparent;
            btn.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    void Redraw()
    {
        if (_source == null) return;
        BitmapSource? bmp = _mode switch
        {
            ViewMode.Original => Render.FlattenForDisplay(_source.DownscaleTo(1600)),
            ViewMode.Palette => _result != null ? Render.ToBitmap(Render.QuantizedView(_result, _source)) : null,
            ViewMode.Regions => _result != null ? Render.ToBitmap(Render.RegionView(_result)) : null,
            ViewMode.Vector => _result != null
                ? Render.RenderVector(_result, ShowNodesCheck.IsChecked == true, false, LabelEnabled)
                : null,
            _ => null,
        };

        if (bmp == null) return;

        if (OverlayCheck.IsChecked == true && _mode == ViewMode.Vector && _source != null)
        {
            var group = new DrawingGroup();
            var srcFlat = _source.DownscaleTo(_result!.Width).FlattenOn(255, 255, 255);
            var srcBmp = Render.ToBitmap(srcFlat);
            group.Children.Add(new ImageDrawing(srcBmp, new Rect(0, 0, _result.Width, _result.Height)));
            group.Children.Add(new GeometryDrawing(null,
                new Pen(new SolidColorBrush(Color.FromArgb(140, 255, 60, 90)), 0.6),
                BuildOutlineGeometry(_result)));
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var rtb0 = new RenderTargetBitmap(_result.Width, _result.Height, 96, 96, PixelFormats.Pbgra32);
                dc.DrawDrawing(group);
                rtb0.Render(dv);
                bmp = rtb0;
            }
        }

        CanvasImage.Source = bmp;
    }

    bool LabelEnabled(int label)
    {
        var row = _rows.FirstOrDefault(r => r.Index == label);
        return row == null || row.Enabled;
    }

    static Geometry BuildOutlineGeometry(VectorizationResult res)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            foreach (var layer in res.Layers)
                foreach (var path in layer.Paths)
                {
                    if (path.Segments.Count == 0) continue;
                    ctx.BeginFigure(new Point(path.Segments[0].P0.X, path.Segments[0].P0.Y), false, true);
                    foreach (var seg in path.Segments)
                        ctx.LineTo(new Point(seg.P1.X, seg.P1.Y), true, false);
                }
        }
        g.Freeze();
        return g;
    }

    internal void Palette_Item_Clicked(object sender, RoutedEventArgs e)
    {
        if (_result == null) return;
        for (int i = 0; i < _rows.Count; i++)
            if (i < _result.Palette.Count) _result.Palette[i].Enabled = _rows[i].Enabled;
        Redraw();
    }

    // ---------------------------------------------------------------- export
    void ExportSvg_Click(object sender, RoutedEventArgs e) => Export("svg");
    void ExportEps_Click(object sender, RoutedEventArgs e) => Export("eps");

    void Export(string ext)
    {
        if (_result == null) return;
        var dlg = new SaveFileDialog
        {
            Filter = ext == "svg" ? "SVG image (*.svg)|*.svg" : "EPS image (*.eps)|*.eps",
            FileName = Path.GetFileNameWithoutExtension(_path ?? "trace") + "." + ext,
        };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            using var fs = File.Create(dlg.FileName);
            if (ext == "eps") Exporters.WriteEps(fs, _result);
            else Exporters.WriteSvg(fs, _result);
            StatusText.Text = $"Exported {Path.GetFileName(dlg.FileName)} ({new FileInfo(dlg.FileName).Length:N0} bytes)";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}

public sealed class PaletteRow : INotifyPropertyChanged
{
    bool _enabled = true;

    public int Index { get; set; }
    public string Hex { get; set; } = "";
    public string Share { get; set; } = "";
    public Brush Brush { get; set; } = Brushes.Gray;
    public MainWindow? Owner { get; set; }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}