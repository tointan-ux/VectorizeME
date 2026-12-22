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
using System.Windows.Threading;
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
    string? _lastExport;
    ViewMode _mode = ViewMode.Original;
    bool _busy;
    bool _suspendEvents;

    // live preview: settings re-trace after a short pause instead of requiring the button
    readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(300) };

    // progress: the tracer cannot report partial work, so show honest elapsed time rather than a fake
    readonly DispatcherTimer _busyTick = new() { Interval = TimeSpan.FromMilliseconds(100) };
    readonly Stopwatch _busyWatch = new();

    // zoom / pan
    double _zoom = 1, _panX, _panY;
    bool _fitMode = true;
    bool _panning;
    Point _panStart;
    double _panFromX, _panFromY;

    /// <summary>True while a trace is running (used by the headless screenshot driver).</summary>
    public bool IsBusy => _busy;

    public MainWindow()
    {
        _suspendEvents = true;
        InitializeComponent();
        _suspendEvents = false;

        PaletteList.ItemsSource = _rows;

        _debounce.Tick += (_, _) => { _debounce.Stop(); if (_source != null) StartTrace(); };
        _busyTick.Tick += (_, _) => BusyText.Text = $"Tracing… {_busyWatch.Elapsed.TotalSeconds:0.0} s";

        Loaded += (_, _) =>
        {
            UpdateTabStyles();
            UpdateColorControls();
        };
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
            Simplify = SimplifySlider.Value,
            PreprocessDenoise = DenoiseCheck.IsChecked == true,
            PreprocessUpscale = UpscaleCheck.IsChecked == true,
            PreprocessContrast = ContrastSlider.Value,
        };
    }

    void Setting_Changed(object sender, RoutedEventArgs e)
    {
        if (_suspendEvents) return;
        UpdateColorControls();
        UpdatePresetDescription();
        ScheduleTrace();
    }

    void Slider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suspendEvents || ColorsValue == null) return;
        UpdateValueLabels();
        ScheduleTrace();
    }

    /// <summary>Coalesces bursts of slider movement into one trace.</summary>
    void ScheduleTrace()
    {
        if (_source == null) return;
        _debounce.Stop();
        _debounce.Start();
    }

    void UpdateColorControls()
    {
        bool auto = AutoColorsCheck.IsChecked == true;
        ColorsSlider.IsEnabled = !auto;
        // With auto on, the slider value is not what was used — say so instead of showing a stale 12.
        if (auto)
            ColorsValue.Text = _result != null ? $"Auto: {_result.Palette.Count}" : "Auto";
        else
            ColorsValue.Text = ((int)ColorsSlider.Value).ToString();
    }

    void UpdateValueLabels()
    {
        bool auto = AutoColorsCheck.IsChecked == true;
        ColorsValue.Text = auto
            ? (_result != null ? $"Auto: {_result.Palette.Count}" : "Auto")
            : ((int)ColorsSlider.Value).ToString();
        SmoothValue.Text = SmoothSlider.Value.ToString("0.00");
        MinRegionValue.Text = ((int)MinRegionSlider.Value).ToString();
        CornerValue.Text = CornerSlider.Value.ToString("0.00");
        SimplifyValue.Text = SimplifySlider.Value < 0.005 ? "off" : SimplifySlider.Value.ToString("0.00");
        ContrastValue.Text = ContrastSlider.Value.ToString("0.00");
    }

    void UpdatePresetDescription()
    {
        PresetDesc.Text = ((QualityBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "Low" => "Fewest nodes: crisp logos, slightly coarser curves.",
            "High" => "Faithful curves: more nodes, closer to the source.",
            "VeryHigh" => "Maximum fidelity: slowest, most nodes.",
            _ => "Balanced: good curves at a moderate node count.",
        };
    }

    void View_Toggled(object sender, RoutedEventArgs e)
    {
        if (_suspendEvents) return;
        Redraw();
    }

    // ---------------------------------------------------------------- input
    void OpenButton_Click(object sender, RoutedEventArgs e) => BrowseForImage();

    void BrowseForImage()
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

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // let text entry through untouched
        if (Keyboard.FocusedElement is TextBox) return;

        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        if (ctrl && e.Key == Key.O) { BrowseForImage(); e.Handled = true; return; }
        if (ctrl && e.Key == Key.V) { PasteImage(); e.Handled = true; return; }
        if (ctrl) return;

        switch (e.Key)
        {
            case Key.T: if (_source != null) { _debounce.Stop(); StartTrace(); } e.Handled = true; break;
            case Key.D1: SetMode(ViewMode.Original); e.Handled = true; break;
            case Key.D2: SetMode(ViewMode.Palette); e.Handled = true; break;
            case Key.D3: SetMode(ViewMode.Regions); e.Handled = true; break;
            case Key.D4: SetMode(ViewMode.Vector); e.Handled = true; break;
            case Key.D0: FitToHost(); e.Handled = true; break;
            case Key.OemPlus:
            case Key.Add:
                ZoomBy(1.25, CentreOfHost()); e.Handled = true; break;
            case Key.OemMinus:
            case Key.Subtract:
                ZoomBy(1 / 1.25, CentreOfHost()); e.Handled = true; break;
        }
    }

    void PasteImage()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                if (files.Count > 0 && files[0] != null) { LoadImage(files[0]!); return; }
            }
            if (Clipboard.ContainsImage() && Clipboard.GetImage() is BitmapSource bmp)
            {
                // Round-trip through our own PNG decoder so pasted pixels go through the same path.
                string tmp = Path.Combine(Path.GetTempPath(), "vme-paste.png");
                using (var fs = File.Create(tmp))
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    enc.Save(fs);
                }
                LoadImage(tmp);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "Paste failed: " + ex.Message;
        }
    }

    public void LoadImage(string path)
    {
        try
        {
            _source = ImageCodec.Load(path);
            _path = path;
            FileNameText.Text = $"{Path.GetFileName(path)}  ·  {_source.Width}×{_source.Height}";
            HintPanel.Visibility = Visibility.Collapsed;
            TraceButton.IsEnabled = true;
            ExportSvgButton.IsEnabled = false;
            ExportEpsButton.IsEnabled = false;
            _result = null;
            _rows.Clear();
            _fitMode = true;
            StatusText.Text = $"Loaded {Path.GetFileName(path)} — {_source.Width}×{_source.Height} px"
                              + (_source.HasTransparency() ? ", has alpha" : "");
            _debounce.Stop();
            StartTrace();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Cannot read image", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---------------------------------------------------------------- tracing
    void TraceButton_Click(object sender, RoutedEventArgs e)
    {
        _debounce.Stop();
        StartTrace();
    }

    async void StartTrace()
    {
        if (_source == null || _busy) return;
        _busy = true;
        _debounce.Stop();
        BusyPanel.Visibility = Visibility.Visible;
        TraceButton.IsEnabled = false;
        BusyText.Text = "Tracing… 0.0 s";
        _busyWatch.Restart();
        _busyTick.Start();
        var opts = CurrentOptions();
        var src = _source;

        try
        {
            var result = await Task.Run(() => Vectorizer.Run(src, opts));
            _result = result;
            PopulatePalette(result);
            ShowStats(result);
            ExportSvgButton.IsEnabled = true;
            ExportEpsButton.IsEnabled = true;
            UpdateColorControls();
            StatusText.Text = $"Traced {Path.GetFileName(_path)} — {result.Palette.Count} colours, "
                              + $"{result.TotalPaths} paths, {result.TotalNodes} nodes, {result.ElapsedMs} ms";
            Redraw();
        }
        catch (Exception ex)
        {
            StatusText.Text = "Trace failed: " + ex.Message;
        }
        finally
        {
            _busyWatch.Stop();
            _busyTick.Stop();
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
        int ramps = res.Layers.Count(l => l.Gradient != null);
        int meshes = res.Layers.Count(l => l.Mesh != null);
        int shading = ramps + meshes;

        StatColors.Text = res.Palette.Count.ToString();
        // "none" is the honest answer when the option is on but the gates refused every region.
        StatGradients.Text = shading == 0
            ? (GradientCheck.IsChecked == true ? "none found" : "off")
            : meshes > 0 ? $"{shading} ({meshes} mesh)" : shading.ToString();
        StatPaths.Text = res.TotalPaths.ToString("N0");
        StatNodes.Text = res.TotalNodes.ToString("N0");
        StatStrokes.Text = res.TotalStrokes.ToString();
        StatFit.Text = $"{res.MeanFitError:0.00} / {res.MaxFitError:0.00} px";
        StatTime.Text = res.ElapsedMs + " ms";

        double coverage = ComputeCoverage(res);
        StatCoverage.Text = coverage.ToString("0.0") + "%";
        StatSvgSize.Text = EstimateSvgSize(res);

        SetBadge(coverage);

        NodeWarning.Visibility = res.TotalNodes > 3000 ? Visibility.Visible : Visibility.Collapsed;
        NodeWarning.Text = $"{res.TotalNodes:N0} nodes is a heavy file. Raise Simplify or Min region, "
                           + "or use the Low preset, if your consumer struggles with it.";

        UpdateBackgroundHint(res);
    }

    void SetBadge(double coverage)
    {
        var (text, fg, bg) = coverage switch
        {
            >= 97.0 => ("Excellent", "#5FD08A", "#16311F"),
            >= 93.0 => ("Good", "#E8B33C", "#31280F"),
            _ => ("Rough", "#F1725C", "#331A16"),
        };
        QualityBadge.Visibility = Visibility.Visible;
        QualityBadge.Background = new SolidColorBrush(Color.FromRgb(
            Convert.ToByte(bg.Substring(1, 2), 16), Convert.ToByte(bg.Substring(3, 2), 16), Convert.ToByte(bg.Substring(5, 2), 16)));
        QualityBadgeText.Text = text;
        QualityBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(
            Convert.ToByte(fg.Substring(1, 2), 16), Convert.ToByte(fg.Substring(3, 2), 16), Convert.ToByte(fg.Substring(5, 2), 16)));
    }

    /// <summary>A near-white region covering most of the canvas is almost always paper, not artwork.</summary>
    void UpdateBackgroundHint(VectorizationResult res)
    {
        bool show = false;
        string text = "";
        if (RemoveBgCheck.IsChecked != true && res.Palette.Count > 1)
        {
            var dominant = res.Palette.OrderByDescending(p => p.PixelCount).First();
            double share = dominant.Share(res.Width * res.Height);
            int lum = (dominant.Color.R * 299 + dominant.Color.G * 587 + dominant.Color.B * 114) / 1000;
            if (share > 0.45 && lum > 225)
            {
                show = true;
                text = $"Background looks like paper: {dominant.Color.Hex()} covers {share * 100:0}%. "
                       + "Most logos want that transparent in the export.";
            }
        }
        BgHint.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        BgHintButton.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) BgHint.Text = text;
    }

    void BgHint_Click(object sender, RoutedEventArgs e)
    {
        RemoveBgCheck.IsChecked = true;      // fires Setting_Changed -> re-trace
    }

    string EstimateSvgSize(VectorizationResult res)
    {
        try
        {
            using var ms = new MemoryStream();
            Exporters.WriteSvg(ms, res);
            return ms.Length >= 1024 ? $"{ms.Length / 1024.0:0.0} KB" : $"{ms.Length} B";
        }
        catch { return "—"; }
    }

    /// <summary>Share of pixels whose traced colour matches the source within tolerance.</summary>
    double ComputeCoverage(VectorizationResult res)
    {
        if (_source == null) return 0;
        var flat = _source.DownscaleTo(res.Width);
        // pre-processing can change the working size, so align before comparing
        if (flat.Width != res.Width || flat.Height != res.Height) flat = flat.ResizeTo(res.Width, res.Height);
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

    void SetMode(ViewMode mode)
    {
        _mode = mode;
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
            ViewMode.Original => Render.DisplayBitmap(_source.DownscaleTo(1600)),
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
            var srcFlat = _source.DownscaleTo(_result!.Width);
            if (srcFlat.Width != _result.Width) srcFlat = srcFlat.ResizeTo(_result.Width, _result.Height);
            var srcBmp = Render.ToBitmap(srcFlat.FlattenOn(255, 255, 255));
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
        CanvasFrame.Width = bmp.PixelWidth;
        CanvasFrame.Height = bmp.PixelHeight;
        if (_fitMode) FitToHost(); else ApplyZoom();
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
        // the tick changes what the exporter writes, so the size estimate must follow it
        StatSvgSize.Text = EstimateSvgSize(_result);
    }

    // ---------------------------------------------------------------- zoom & pan
    void Fit_Click(object sender, RoutedEventArgs e) => FitToHost();
    void OneToOne_Click(object sender, RoutedEventArgs e)
    {
        // 1:1 should put the image where the viewer can see it, not leave it off-centre from the last pan
        ZoomTo(1.0, CentreOfHost());
        if (CanvasImage.Source is BitmapSource b)
        {
            _panX = (CanvasHost.ActualWidth - b.PixelWidth) / 2;
            _panY = (CanvasHost.ActualHeight - b.PixelHeight) / 2;
            ApplyZoom();
        }
    }

    Point CentreOfHost() => new(CanvasHost.ActualWidth / 2, CanvasHost.ActualHeight / 2);

    void FitToHost()
    {
        if (CanvasImage.Source is not BitmapSource b || CanvasHost.ActualWidth < 10) return;
        double availW = CanvasHost.ActualWidth - 32, availH = CanvasHost.ActualHeight - 32;
        _zoom = Math.Min(availW / b.PixelWidth, availH / b.PixelHeight);
        _zoom = Math.Clamp(_zoom, 0.02, 8);
        _panX = (CanvasHost.ActualWidth - b.PixelWidth * _zoom) / 2;
        _panY = (CanvasHost.ActualHeight - b.PixelHeight * _zoom) / 2;
        _fitMode = true;
        ApplyZoom();
    }

    void ZoomTo(double zoom, Point anchor)
    {
        _zoom = Math.Clamp(zoom, 0.02, 16);
        _fitMode = false;
        ApplyZoom();
    }

    void ZoomBy(double factor, Point anchor)
    {
        double target = Math.Clamp(_zoom * factor, 0.02, 16);
        // keep the point under the cursor (or the canvas centre) fixed while scaling
        _panX = anchor.X - (anchor.X - _panX) * (target / _zoom);
        _panY = anchor.Y - (anchor.Y - _panY) * (target / _zoom);
        _zoom = target;
        _fitMode = false;
        ApplyZoom();
    }

    void ApplyZoom()
    {
        ZoomScale.ScaleX = ZoomScale.ScaleY = _zoom;
        ZoomPan.X = _panX;
        ZoomPan.Y = _panY;
        ZoomLabel.Text = (_zoom * 100).ToString(_zoom < 0.1 ? "0.0" : "0") + "%";
    }

    void CanvasHost_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        ZoomBy(e.Delta > 0 ? 1.15 : 1 / 1.15, e.GetPosition(CanvasHost));
        e.Handled = true;
    }

    void CanvasHost_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (CanvasImage.Source == null) return;
        _panning = true;
        _panStart = e.GetPosition(CanvasHost);
        _panFromX = _panX;
        _panFromY = _panY;
        CanvasHost.CaptureMouse();
        CanvasHost.Cursor = Cursors.SizeAll;
    }

    void CanvasHost_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_panning) return;
        var p = e.GetPosition(CanvasHost);
        _panX = _panFromX + (p.X - _panStart.X);
        _panY = _panFromY + (p.Y - _panStart.Y);
        _fitMode = false;
        ApplyZoom();
    }

    void CanvasHost_MouseUp(object sender, MouseButtonEventArgs e) => EndPan();

    void CanvasHost_MouseLeave(object sender, MouseEventArgs e) => EndPan();

    void EndPan()
    {
        if (!_panning) return;
        _panning = false;
        CanvasHost.ReleaseMouseCapture();
        CanvasHost.Cursor = Cursors.Arrow;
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
            using (var fs = File.Create(dlg.FileName))
            {
                if (ext == "eps") Exporters.WriteEps(fs, _result);
                else Exporters.WriteSvg(fs, _result);
            }
            _lastExport = dlg.FileName;
            var info = new FileInfo(dlg.FileName);
            StatusText.Text = $"Exported {info.Name} ({info.Length:N0} bytes)";
            ShowToast($"Exported {info.Name} · {info.Length / 1024.0:0.0} KB");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Export failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    void ShowToast(string message)
    {
        ToastText.Text = message;
        ToastPanel.Visibility = Visibility.Visible;
        var hide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        hide.Tick += (_, _) => { hide.Stop(); ToastPanel.Visibility = Visibility.Collapsed; };
        hide.Start();
    }

    void ToastClose_Click(object sender, RoutedEventArgs e) => ToastPanel.Visibility = Visibility.Collapsed;

    void ToastFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_lastExport == null) return;
        try { Process.Start("explorer.exe", $"/select,\"{_lastExport}\""); }
        catch (Exception ex) { StatusText.Text = "Could not open folder: " + ex.Message; }
    }

    void Window_Closing(object sender, CancelEventArgs e)
    {
        _debounce.Stop();
        _busyTick.Stop();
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
