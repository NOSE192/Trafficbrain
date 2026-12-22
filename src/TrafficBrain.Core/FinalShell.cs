using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Serilog;

namespace TrafficBrain.Core;

// Final app, phase 1: full-screen map + bottom bar on top of the H4
// engines. It only drives existing controls and state; Ctrl+T (or
// --testpanel) shows the old test panel to spawn traffic.
public partial class ProgramH4
{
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

        var flyout = new Border
        {
            Background = UiPanel, BorderBrush = UiBorder,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12), Margin = new Thickness(12), Width = 420,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Visibility = Visibility.Collapsed
        };
        mapHost.Children.Add(flyout);

        // Airports
        var airports = new StackPanel();
        var box = new TextBox { Margin = new Thickness(0, 0, 0, 6) };
        var manual = new Button { Content = "Manual Airport", Height = 32 };
        var auto = new Button { Content = "Autodetect", Height = 32, Margin = new Thickness(0, 6, 0, 6) };
        var airportStatus = new TextBlock { Foreground = UiText, TextWrapping = TextWrapping.Wrap };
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
        var traffic = new ListBox { Height = 300 };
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
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };

        var bar = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center };
        Button Add(string icon, string label, Action? action, string? pending = null)
        {
            var b = new Button
            {
                Content = $"{icon}\n{label}", Width = 84, Height = 48,
                Margin = new Thickness(3), Focusable = false,
                IsEnabled = action != null, ToolTip = pending
            };
            ToolTipService.SetShowOnDisabled(b, true);
            if (action != null) b.Click += (_, _) => action();
            bar.Children.Add(b);
            return b;
        }
        void Mark(Button b, bool on) => b.Foreground = on ? Brushes.Gold : UiText;

        var panels = new Dictionary<Button, UIElement>();
        Button? open = null;
        void Toggle(Button b)
        {
            if (open != null) Mark(open, false);
            open = open == b ? null : b;
            flyout.Child = open == null ? null : panels[open];
            flyout.Visibility = open == null ? Visibility.Collapsed : Visibility.Visible;
            if (open != null) Mark(open, true);
        }
        Button PanelButton(string icon, string label, UIElement content)
        {
            Button? b = null;
            b = Add(icon, label, () => Toggle(b!));
            panels[b] = content;
            return b;
        }

        var dark = false;
        Button? darkButton = null;
        Add("⚙", "Settings", null, "Llega en la fase de ajustes");
        PanelButton("✈", "Traffic", traffic);
        var logButton = PanelButton("≡", "Log", logBox);
        darkButton = Add("◐", "Dark", () => { dark = !dark; Mark(darkButton!, dark); });
        var airportsButton = PanelButton("⌖", "Airports", airports);
        foreach (var name in new[] { "Callsigns", "Nearest", "My stand", "Mark" })
            Add("·", name, null, "Pendiente");
        var pauseButton = Add("‖", "Pause", () =>
        {
            if (_phaseRunning)
                pause.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        });
        Add("✕", "Remove all", () =>
        {
            if (_fleet.Count == 0) return;
            if (MessageBox.Show(window, "¿Retirar todo nuestro tráfico?", "TrafficBrain",
                    MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                reset.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        });
        Add("▤", "Logs", () => System.Diagnostics.Process.Start(
            new System.Diagnostics.ProcessStartInfo(
                System.IO.Path.GetDirectoryName(_sessionLogPath)!) { UseShellExecute = true }));

        var info = new TextBlock
        {
            Foreground = UiText, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 4, 0, 0)
        };
        var bottom = new StackPanel { Background = UiPanel };
        bottom.Children.Add(info);
        bottom.Children.Add(bar);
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
                (loaded ? $"{_parkings?.Count ?? 0} stands" : "esperando layout")) +
                $" · {Stage} Test {TestNumber}";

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
            if (_tileLayer != null) _tileLayer.Opacity = dark ? 0.3 : 0.92;

            if (open != null && panels[open] == traffic && traffic.Items.Count != _fleet.Count)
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
