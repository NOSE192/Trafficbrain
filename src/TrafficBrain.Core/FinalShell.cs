using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Serilog;

namespace TrafficBrain.Core;

// Final app, phase 1: full-screen map + bottom bar on top of the H4
// engines. It only drives existing controls and state; Ctrl+T (or
// --testpanel) shows the old test panel to spawn traffic.
// Test 128: aesthetics only (Jon: phase 1 looked too dry). Glass
// dark-blue shell, coloured icons, bright-yellow active state,
// gradient + subtle grid behind the map when there is no satellite.
// No engine or logic changes.
public partial class ProgramH4
{
    // Shell palette (route/marker colours stay Jon's, untouched).
    private static SolidColorBrush ShellBrush(byte a, byte r, byte g, byte b) =>
        new(Color.FromArgb(a, r, g, b));
    private static readonly SolidColorBrush ShellGlass =
        ShellBrush(225, 17, 23, 36);
    private static readonly SolidColorBrush ShellGlassEdge =
        ShellBrush(90, 120, 170, 230);
    private static readonly SolidColorBrush ShellYellow =
        ShellBrush(255, 255, 199, 44);
    private static readonly SolidColorBrush ShellInk =
        ShellBrush(255, 26, 22, 8);

    private static DropShadowEffect ShellShadow(double blur = 18,
        double opacity = 0.45) => new()
    {
        BlurRadius = blur, ShadowDepth = 4, Opacity = opacity,
        Color = Colors.Black
    };

    private static LinearGradientBrush ShellGradient(
        Color from, Color to, double angle = 90) =>
        new(from, to, angle);

    // Rounded button template with hover/press/disabled states.
    private static ControlTemplate ShellButtonTemplate()
    {
        var border = new FrameworkElementFactory(typeof(Border), "bd");
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
        border.SetBinding(Border.BackgroundProperty,
            new System.Windows.Data.Binding("Background")
            { RelativeSource = new System.Windows.Data.RelativeSource(
                System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetBinding(Border.BorderBrushProperty,
            new System.Windows.Data.Binding("BorderBrush")
            { RelativeSource = new System.Windows.Data.RelativeSource(
                System.Windows.Data.RelativeSourceMode.TemplatedParent) });
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty,
            HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty,
            VerticalAlignment.Center);
        border.AppendChild(presenter);
        var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
        var hover = new Trigger
        { Property = UIElement.IsMouseOverProperty, Value = true };
        // Border only on hover: a background setter here would
        // override the bright-yellow active state.
        hover.Setters.Add(new Setter(Border.BorderBrushProperty,
            ShellBrush(160, 140, 190, 255), "bd"));
        template.Triggers.Add(hover);
        var pressed = new Trigger
        { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.82));
        template.Triggers.Add(pressed);
        var disabled = new Trigger
        { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.38));
        template.Triggers.Add(disabled);
        return template;
    }

    private static void AttachFinalShell(Window window, Grid mainGrid,
        ScrollViewer testPanel, Border mapBorder, string[] args,
        Button reset, Button pause, TextBox icaoBox, Button icaoButton,
        ListBox fleetList)
    {
        if (mapBorder.Child is not Grid mapHost) return;
        window.WindowState = WindowState.Maximized;
        mapBorder.Margin = new Thickness(0);
        mapBorder.BorderThickness = new Thickness(0);
        mapBorder.CornerRadius = new CornerRadius(0);

        // --- Map backdrop: deep blue gradient + faint chart grid,
        // visible whenever satellite tiles have not loaded (or
        // there is no internet), so the map never reads as a void.
        var backdrop = new Border
        {
            Background = ShellGradient(
                Color.FromRgb(10, 18, 34), Color.FromRgb(5, 8, 16), 55),
            IsHitTestVisible = false
        };
        mapHost.Children.Insert(0, backdrop);
        if (mapHost.Children[1] is Canvas mapCanvas)
        {
            var gridDrawing = new DrawingGroup();
            var gridPen = new Pen(ShellBrush(26, 120, 170, 255), 1);
            gridDrawing.Children.Add(new GeometryDrawing(null, gridPen,
                new LineGeometry(new Point(0, 0), new Point(56, 0))));
            gridDrawing.Children.Add(new GeometryDrawing(null, gridPen,
                new LineGeometry(new Point(0, 0), new Point(0, 56))));
            mapCanvas.Background = new DrawingBrush(gridDrawing)
            {
                TileMode = TileMode.Tile,
                Viewport = new Rect(0, 0, 56, 56),
                ViewportUnits = BrushMappingMode.Absolute
            };
        }

        // --- Logo pill (top-left, discreet) + prettier legend.
        var logoText = new TextBlock
        {
            FontSize = 15, FontWeight = FontWeights.Bold, Foreground = UiText
        };
        logoText.Inlines.Add(new System.Windows.Documents.Run("✈ Traffic")
        { Foreground = UiAccent });
        logoText.Inlines.Add(new System.Windows.Documents.Run("Brain"));
        logoText.Inlines.Add(new System.Windows.Documents.Run(
            $"   {Stage} Test {TestNumber}")
        { FontSize = 10, FontWeight = FontWeights.Normal, Foreground = UiMuted });
        var logo = new Border
        {
            Background = ShellGlass, BorderBrush = ShellGlassEdge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(14),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false, Effect = ShellShadow(),
            Child = logoText
        };
        mapHost.Children.Add(logo);

        foreach (var child in mapHost.Children.OfType<Border>().ToList())
        {
            if (child == backdrop || child == logo) continue;
            // The legend from Program.cs: restyle in place.
            child.Background = ShellGlass;
            child.BorderBrush = ShellGlassEdge;
            child.CornerRadius = new CornerRadius(12);
            child.Padding = new Thickness(12, 9, 12, 9);
            child.Margin = new Thickness(14, 66, 14, 14);
            child.Effect = ShellShadow();
            var rows = new StackPanel();
            void LegendRow(Brush swatch, bool line, string label)
            {
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 1.5, 0, 1.5)
                };
                row.Children.Add(line
                    ? new Border
                    {
                        Width = 18, Height = 3, CornerRadius = new CornerRadius(2),
                        Background = swatch,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0)
                    }
                    : new Ellipse
                    {
                        Width = 9, Height = 9, Fill = swatch,
                        Stroke = Brushes.White, StrokeThickness = 1,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(4, 0, 12, 0)
                    });
                row.Children.Add(new TextBlock
                {
                    Text = label, FontSize = 11, Foreground = UiText,
                    VerticalAlignment = VerticalAlignment.Center
                });
                rows.Children.Add(row);
            }
            LegendRow(Brushes.Orange, true, "taxi");
            LegendRow(Brushes.Yellow, true, "line-up");
            LegendRow(Brushes.Gray, true, "llegada");
            LegendRow(Brushes.DodgerBlue, false, "tu avión");
            LegendRow(Brushes.LimeGreen, false, "seleccionado");
            LegendRow(Brushes.Red, false, "TrafficBrain");
            LegendRow(Brushes.Yellow, false, "otro tráfico");
            child.Child = rows;
        }
        foreach (var north in mapHost.Children.OfType<TextBlock>())
        {
            north.Background = ShellGlass;
            north.Padding = new Thickness(9, 4, 9, 4);
            north.Margin = new Thickness(14);
            north.Effect = ShellShadow(10, 0.35);
        }

        var showTest = args.Contains("--testpanel");
        void ApplyTestPanel()
        {
            testPanel.Visibility = showTest ? Visibility.Visible : Visibility.Collapsed;
            mainGrid.ColumnDefinitions[0].Width = new GridLength(showTest ? 400 : 0);
        }
        ApplyTestPanel();
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.T || Keyboard.Modifiers != ModifierKeys.Control) return;
            showTest = !showTest;
            ApplyTestPanel();
            e.Handled = true;
        };

        // --- Flyout: glass card with header + accent rule.
        var flyoutTitle = new TextBlock
        {
            FontSize = 15, FontWeight = FontWeights.Bold, Foreground = UiText
        };
        var flyoutHost = new ContentControl();
        var flyoutStack = new StackPanel();
        flyoutStack.Children.Add(flyoutTitle);
        flyoutStack.Children.Add(new Border
        {
            Height = 3, CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 7, 0, 12),
            Background = ShellGradient(
                Color.FromRgb(255, 199, 44), Color.FromRgb(64, 170, 255), 0)
        });
        flyoutStack.Children.Add(flyoutHost);
        var flyout = new Border
        {
            Background = ShellGlass, BorderBrush = ShellGlassEdge,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(16),
            Padding = new Thickness(16), Margin = new Thickness(14, 14, 14, 18),
            Width = 430,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed, Effect = ShellShadow(26, 0.55),
            Child = flyoutStack
        };
        mapHost.Children.Add(flyout);

        // Airports
        var airports = new StackPanel();
        var box = new TextBox
        {
            Margin = new Thickness(0, 0, 0, 8), Height = 36, FontSize = 15,
            Padding = new Thickness(10, 6, 10, 6),
            Background = ShellBrush(255, 22, 30, 46),
            BorderBrush = ShellGlassEdge, Foreground = UiText,
            ToolTip = "ICAO, p. ej. EGLL"
        };
        var manual = new Button
        {
            Content = "Manual Airport", Height = 38, FontWeight = FontWeights.Bold,
            Template = ShellButtonTemplate(),
            Background = ShellBrush(255, 34, 46, 68),
            BorderBrush = ShellGlassEdge, Foreground = UiText
        };
        var auto = new Button
        {
            Content = "⌖  Autodetect", Height = 38,
            Margin = new Thickness(0, 8, 0, 8),
            FontWeight = FontWeights.Bold,
            Template = ShellButtonTemplate(),
            Background = ShellGradient(
                Color.FromRgb(255, 214, 64), Color.FromRgb(245, 166, 35), 90),
            BorderBrush = ShellYellow, Foreground = ShellInk
        };
        var airportStatus = new TextBlock
        {
            Foreground = UiMuted, TextWrapping = TextWrapping.Wrap, FontSize = 12
        };
        foreach (var c in new UIElement[] { box, manual, auto, airportStatus })
            airports.Children.Add(c);
        DateTime? deadline = null;
        var previousIdent = "";
        manual.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(box.Text)) return;
            previousIdent = "";
            icaoBox.Text = box.Text;
            icaoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            deadline = DateTime.UtcNow.AddSeconds(10);
            airportStatus.Text = $"Pidiendo {_airportIdent} a MSFS…";
        };
        auto.Click += (_, _) =>
        {
            if (_userPosition == null || _simConnect == null)
            {
                airportStatus.Text = "Aún no hay posición del sim. Escribe el ICAO.";
                return;
            }
            previousIdent = _airportIdent;
            _airportIdent = "";
            _simConnect.RequestNearbyAirports();
            deadline = DateTime.UtcNow.AddSeconds(10);
            airportStatus.Text = "Detectando…";
        };

        // Traffic and live log
        var traffic = new ListBox
        {
            Height = 300, Background = ShellBrush(255, 22, 30, 46),
            BorderBrush = ShellGlassEdge, Foreground = UiText, FontSize = 13
        };
        traffic.SelectionChanged += (_, _) =>
        {
            var i = traffic.SelectedIndex;
            if (i < 0 || i >= _fleet.Count) return;
            if (i < fleetList.Items.Count) fleetList.SelectedIndex = i;
            var p = _fleet[i].GetPosition();
            if (p.Lat == 0 && p.Lon == 0) return;
            _followAircraft = false;
            CentreMapOn(p.Lat, p.Lon, _pixelsPerMeter);
        };
        var logBox = new TextBox
        {
            Height = 320, IsReadOnly = true, FontFamily = new FontFamily("Consolas"),
            FontSize = 11, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = ShellBrush(255, 14, 19, 30),
            BorderBrush = ShellGlassEdge, Foreground = UiText
        };

        // --- Bottom bar: floating glass dock, coloured icons,
        // bright-yellow active state (Jon's rule).
        var bar = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var buttonParts = new Dictionary<Button,
            (TextBlock Icon, TextBlock Label, Brush IconBrush)>();
        Button Add(string icon, string label, Color iconColor,
            Action? action, string? pending = null)
        {
            var iconBlock = new TextBlock
            {
                Text = icon, FontSize = 17, FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(iconColor),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var labelBlock = new TextBlock
            {
                Text = label, FontSize = 10.5, Foreground = UiText,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 0)
            };
            var content = new StackPanel();
            content.Children.Add(iconBlock);
            content.Children.Add(labelBlock);
            var b = new Button
            {
                Content = content, Width = 86, Height = 54,
                Margin = new Thickness(3), Focusable = false,
                IsEnabled = action != null, ToolTip = pending,
                Template = ShellButtonTemplate(),
                Background = ShellBrush(70, 70, 95, 140),
                BorderBrush = ShellBrush(45, 140, 180, 240),
                Foreground = UiText
            };
            ToolTipService.SetShowOnDisabled(b, true);
            if (action != null) b.Click += (_, _) => action();
            bar.Children.Add(b);
            buttonParts[b] = (iconBlock, labelBlock, iconBlock.Foreground);
            return b;
        }
        void Mark(Button b, bool on)
        {
            var (icon, label, iconBrush) = buttonParts[b];
            if (on)
            {
                b.Background = ShellGradient(
                    Color.FromRgb(255, 222, 89), Color.FromRgb(250, 183, 32), 90);
                b.BorderBrush = ShellYellow;
                b.Effect = new DropShadowEffect
                {
                    BlurRadius = 16, ShadowDepth = 0, Opacity = 0.75,
                    Color = Color.FromRgb(255, 199, 44)
                };
                icon.Foreground = ShellInk;
                label.Foreground = ShellInk;
                label.FontWeight = FontWeights.Bold;
            }
            else
            {
                b.Background = ShellBrush(70, 70, 95, 140);
                b.BorderBrush = ShellBrush(45, 140, 180, 240);
                b.Effect = null;
                icon.Foreground = iconBrush;
                label.Foreground = UiText;
                label.FontWeight = FontWeights.Normal;
            }
        }

        var panels = new Dictionary<Button, (string Title, UIElement Content)>();
        Button? open = null;
        void Toggle(Button b)
        {
            if (open != null) Mark(open, false);
            open = open == b ? null : b;
            if (open != null)
            {
                flyoutTitle.Text = panels[open].Title;
                flyoutHost.Content = panels[open].Content;
            }
            flyout.Visibility = open == null ? Visibility.Collapsed : Visibility.Visible;
            if (open != null) Mark(open, true);
        }
        Button PanelButton(string icon, string label, Color iconColor,
            string title, UIElement content)
        {
            Button? b = null;
            b = Add(icon, label, iconColor, () => Toggle(b!));
            panels[b] = (title, content);
            return b;
        }

        var dark = false;
        Button? darkButton = null;
        Add("⚙", "Settings", Color.FromRgb(170, 182, 205), null,
            "Llega en la fase de ajustes");
        PanelButton("✈", "Traffic", Color.FromRgb(96, 200, 255),
            "✈  Traffic", traffic);
        var logButton = PanelButton("≡", "Log", Color.FromRgb(150, 230, 170),
            "≡  Log en vivo", logBox);
        darkButton = Add("◐", "Dark", Color.FromRgb(190, 170, 255),
            () => { dark = !dark; Mark(darkButton!, dark); });
        Button? amdbButton = null;
        amdbButton = Add("▦", "AMDB", Color.FromRgb(234, 179, 8),
            () =>
            {
                SetAmdbMode(!_amdbMode);
                Mark(amdbButton!, _amdbMode);
            });
        var airportsButton = PanelButton("⌖", "Airports",
            Color.FromRgb(255, 199, 44), "⌖  Airports", airports);
        foreach (var name in new[] { "Callsigns", "Nearest", "My stand", "Mark" })
            Add("·", name, Color.FromRgb(150, 160, 180), null, "Pendiente");
        var pauseButton = Add("‖", "Pause", Color.FromRgb(255, 170, 90), () =>
        {
            if (_phaseRunning)
                pause.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        });
        Add("✕", "Remove all", Color.FromRgb(255, 110, 110), () =>
        {
            if (_fleet.Count == 0) return;
            if (MessageBox.Show(window, "¿Retirar todo nuestro tráfico?", "TrafficBrain",
                    MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                reset.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        });
        Add("▤", "Logs", Color.FromRgb(140, 220, 210), () =>
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(
                    System.IO.Path.GetDirectoryName(_sessionLogPath)!)
                { UseShellExecute = true }));

        // Airport status pill above the dock.
        var statusDot = new Ellipse
        {
            Width = 9, Height = 9, Fill = Brushes.Gray,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var info = new TextBlock
        {
            Foreground = UiText, FontSize = 12, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var pillContent = new StackPanel { Orientation = Orientation.Horizontal };
        pillContent.Children.Add(statusDot);
        pillContent.Children.Add(info);
        var pill = new Border
        {
            Background = ShellGlass, BorderBrush = ShellGlassEdge,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(14, 6, 14, 6),
            Margin = new Thickness(0, 0, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            Effect = ShellShadow(12, 0.4), Child = pillContent
        };

        var dockContent = new StackPanel();
        dockContent.Children.Add(bar);
        var dock = new Border
        {
            Background = ShellGradient(
                Color.FromArgb(232, 24, 33, 52), Color.FromArgb(232, 12, 17, 29), 90),
            BorderBrush = ShellGlassEdge, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(14, 0, 14, 12),
            HorizontalAlignment = HorizontalAlignment.Center,
            Effect = ShellShadow(28, 0.6), Child = dockContent
        };
        var bottom = new StackPanel
        {
            Background = ShellGradient(
                Color.FromRgb(13, 19, 33), Color.FromRgb(7, 10, 18), 90)
        };
        bottom.Children.Add(pill);
        bottom.Children.Add(dock);
        window.Content = null;
        var root = new DockPanel { Background = UiBg };
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);
        root.Children.Add(mainGrid);
        window.Content = root;

        var started = DateTime.UtcNow;
        var offeredManual = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            var loaded = _taxiGraph != null;
            info.Text = (_airportIdent.Length == 0 ? "Sin aeropuerto" :
                $"{_airportIdent} {_airportName} · " +
                (loaded ? $"{_parkings?.Count ?? 0} stands" : "esperando layout") + (_activeRunway.HasValue ? $" · RWY {RunwayDesignator(_activeRunway.Value)} en uso" : "")) +
                $" · {_userStandText}" + (_simEnvReceived ? $" · {SimEnvText()}" : "") +
                $" · {Stage} Test {TestNumber}";
            statusDot.Fill = loaded ? Brushes.LimeGreen
                : _airportIdent.Length > 0 ? ShellYellow : Brushes.Gray;

            // Never block: if nothing loaded, offer the manual box once.
            if (!offeredManual && !loaded && open == null &&
                DateTime.UtcNow - started > TimeSpan.FromSeconds(15))
            {
                offeredManual = true;
                Toggle(airportsButton);
            }
            if (deadline != null && loaded && _airportIdent.Length > 0)
            {
                airportStatus.Text = $"Cargado {_airportIdent}";
                deadline = null;
            }
            else if (deadline < DateTime.UtcNow)
            {
                if (_airportIdent.Length == 0) _airportIdent = previousIdent;
                airportStatus.Text = "Sin respuesta del sim. Revisa o escribe el ICAO.";
                deadline = null;
            }

            Mark(pauseButton, _paused);
            if (_tileLayer != null && !_amdbMode)
                _tileLayer.Opacity = dark ? 0.3 : 0.92;
            UpdateAmdbZones();

            if (open != null && panels[open].Content == traffic &&
                traffic.Items.Count != _fleet.Count)
                traffic.ItemsSource = _fleet.Select(m => m.Callsign).ToList();
            if (open == logButton && _sessionLogPath.Length > 0)
            {
                try
                {
                    using var file = new System.IO.FileStream(_sessionLogPath,
                        System.IO.FileMode.Open, System.IO.FileAccess.Read,
                        System.IO.FileShare.ReadWrite);
                    file.Seek(-Math.Min(file.Length, 20000), System.IO.SeekOrigin.End);
                    using var reader = new System.IO.StreamReader(file);
                    var text = reader.ReadToEnd();
                    if (text != logBox.Text) { logBox.Text = text; logBox.ScrollToEnd(); }
                }
                catch (System.IO.IOException ex) { Log.Debug(ex, "Log panel read failed"); }
            }

            // Jon's own aircraft: the blue marker from Test 123
            // (green is the selected TrafficBrain aircraft).
            DrawUserMarker();
        };
        traffic.ItemsSource = _fleet.Select(m => m.Callsign).ToList();
        timer.Start();
    }
}
