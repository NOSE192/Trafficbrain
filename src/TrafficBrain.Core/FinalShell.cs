using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Serilog;

namespace TrafficBrain.Core;

// Final app shell on top of the H4 engines: top bar (airport + traffic
// actions), left rail with docked panels, map controls and status bar.
// It only reads engine state and drives the existing test-panel controls,
// so no engine logic lives here. Ctrl+T (or --testpanel) shows the old
// test panel to spawn traffic.
// Test 129: UI redesign. No engine or logic changes.
// Test 142: integrated over Test 141 unchanged; only wired to what
// came after its base: AMDB toggle (135), runway in use (131),
// own stand (129) and QNH/visibility (134) in the status bar.
public partial class ProgramH4
{
    private static void AttachFinalShell(Window window, Grid mainGrid,
        ScrollViewer testPanel, Border mapBorder, string[] args,
        Button reset, Button pause, TextBox icaoBox, Button icaoButton,
        ListBox fleetList, CheckBox follow)
    {
        if (mapBorder.Child is not Grid mapHost) return;
        mapBorder.Margin = new Thickness(0);
        mapBorder.BorderThickness = new Thickness(0);
        mapBorder.CornerRadius = new CornerRadius(0);
        window.WindowState = WindowState.Maximized;
        ShellTheme.ApplyWindowChrome(window);

        var engine = new EngineControls(
            reset, pause, icaoBox, icaoButton, fleetList, follow);
        new FinalShellController(window, mainGrid, testPanel, mapHost, engine)
            .Attach(args.Contains("--testpanel"));
    }

    // The test-panel controls the shell drives.
    private sealed record EngineControls(Button Reset, Button Pause,
        TextBox IcaoBox, Button IcaoButton, ListBox Fleet, CheckBox Follow);

    private enum ShellPanel { None, Traffic, Airport, FlightPlan, Timetable, Log, Settings }

    private sealed class FinalShellController(Window window, Grid mainGrid,
        ScrollViewer testPanel, Grid mapHost, EngineControls engine)
    {
        private readonly ShellTrafficView _traffic = new();
        private readonly ShellAirportView _airport = new();
        private readonly ShellLogView _logView = new();
        private readonly ShellSettingsView _settings = new();
        private readonly ShellTimetableView _timetable = new();
        private readonly ShellFlightPlanView _flightPlan = new();
        private readonly ShellWelcomeCard _welcome = new();
        private readonly ShellFlightCardView _flightCard = new();

        private ShellPanel _panel = ShellPanel.None;
        private bool _showTestPanel;
        private bool _dimmed;
        private bool _showingResume;
        private DateTime? _deadline;
        private string _previousIdent = "";
        private string _message = "";

        // Top bar
        private readonly TextBlock _chipIdent =
            ShellTheme.Label("", 17, bold: true, font: ShellTheme.Display);
        private readonly TextBlock _chipName =
            ShellTheme.Label("", 12.5, ShellTheme.Ink2);
        private readonly Button _pauseAction = ShellTheme.NewButton("S.Button",
            ShellTheme.IconLabel(ShellIcons.Pause, "Pausar"), "top.pause");
        private readonly Button _removeAction = ShellTheme.NewButton(
            "S.Button.Destructive",
            ShellTheme.IconLabel(ShellIcons.Trash, "Retirar tráfico"), "top.remove");

        // Rail and side panel
        private readonly Dictionary<ShellPanel, Button> _rail = new();
        private readonly TextBlock _badgeText =
            ShellTheme.Label("", 10, ShellTheme.Chrome, bold: true);
        private readonly Border _badge = new()
        {
            MinWidth = 16, Height = 16, CornerRadius = new CornerRadius(8),
            Background = ShellTheme.Ink, Padding = new Thickness(4, 0, 4, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 7, 0), Visibility = Visibility.Collapsed
        };
        private readonly Border _side = new()
        {
            Background = ShellTheme.Panel, BorderBrush = ShellTheme.Line,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Visibility = Visibility.Collapsed
        };
        private readonly TextBlock _sideTitle = ShellTheme.Label("", 15, bold: true);
        private readonly ContentControl _sideBody = new() { Focusable = false };

        // Map overlays
        private Border? _legend;
        private Button _followButton = null!;
        private Button _centreButton = null!;
        private Button _frameButton = null!;
        private Button _dimButton = null!;
        private Button _amdbButton = null!;
        private Button _radarButton = null!;
        private readonly Border _pausedBadge = new();
        private readonly Border _scale = new();
        private readonly Border _scaleLine = new();
        private readonly TextBlock _scaleText =
            ShellTheme.Label("", 11.5, font: ShellTheme.Display);

        // Status bar
        private readonly Ellipse _simDot = new()
        {
            Width = 8, Height = 8, Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        private readonly TextBlock _simText = ShellTheme.Label("", 11.5);
        private readonly TextBlock _airportText =
            ShellTheme.Label("", 11.5, ShellTheme.Ink2);
        private readonly TextBlock _trafficText =
            ShellTheme.Label("", 11.5, ShellTheme.Ink2);

        // Confirmation dialog
        private readonly Grid _confirm = new() { Visibility = Visibility.Collapsed };
        private readonly TextBlock _confirmBody =
            ShellTheme.Label("", 13, ShellTheme.Ink2);
        private readonly Button _confirmCancel =
            ShellTheme.NewButton("S.Button", "Cancelar", "confirm.cancel");

        // Open panels give up width before the map gets too narrow to use.
        private double _windowWidth, _preferredSideWidth = 340;

        private void FitSidePanel()
        {
            var spare = _windowWidth - 72 - (_showTestPanel ? 400 : 0) - 360;
            _side.Width = Math.Clamp(spare, 300, _preferredSideWidth);
        }

        public void Attach(bool showTestPanel)
        {
            _showTestPanel = showTestPanel;
            BuildMapOverlays();

            var layout = new DockPanel();
            AddDocked(layout, BuildTopBar(), Dock.Top);
            AddDocked(layout, BuildStatusBar(), Dock.Bottom);
            AddDocked(layout, BuildRail(), Dock.Left);
            AddDocked(layout, BuildSidePanel(), Dock.Left);
            window.Content = null;
            layout.Children.Add(mainGrid);

            var root = new Grid { Background = ShellTheme.Chrome };
            root.Resources.MergedDictionaries.Add(ShellTheme.Resources);
            root.Children.Add(layout);
            root.Children.Add(BuildConfirmDialog());
            window.Content = root;
            root.SizeChanged += (_, e) =>
            {
                _windowWidth = e.NewSize.Width;
                FitSidePanel();
            };

            WireEvents();
            ApplyTestPanel();
            window.Loaded += (_, _) => Refresh();
            var timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(500)
            };
            timer.Tick += (_, _) => Refresh();
            timer.Start();
        }

        private static void AddDocked(DockPanel panel, UIElement child, Dock side)
        {
            DockPanel.SetDock(child, side);
            panel.Children.Add(child);
        }

        private static Border Divider() => new()
        {
            Width = 1, Height = 14, Background = ShellTheme.Line,
            Margin = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center
        };

        // ------------------------------------------------------------ chrome

        private Border BuildTopBar()
        {
            var mark = new Border
            {
                Width = 28, Height = 28, CornerRadius = new CornerRadius(7),
                Background = ShellTheme.Active,
                Margin = new Thickness(22, 0, 38, 0),   // centred over the rail
                Child = ShellTheme.Icon(ShellIcons.PlaneSolid, 18,
                    ShellTheme.ActiveInk, filled: true)
            };
            var name = ShellTheme.Label("TrafficBrain", 15, bold: true);
            var divider = Divider();
            divider.Height = 22;
            divider.Margin = new Thickness(18, 0, 10, 0);

            var tower = ShellTheme.Icon(ShellIcons.Tower, 17, ShellTheme.Ink2);
            tower.Margin = new Thickness(0, 0, 9, 0);
            _chipIdent.Margin = new Thickness(0, 0, 9, 0);
            var chevron = ShellTheme.Icon(ShellIcons.ChevronDown, 14, ShellTheme.Ink2);
            chevron.Margin = new Thickness(9, 1, 0, 0);
            var chipContent = new StackPanel { Orientation = Orientation.Horizontal };
            chipContent.Children.Add(tower);
            chipContent.Children.Add(_chipIdent);
            chipContent.Children.Add(_chipName);
            chipContent.Children.Add(chevron);
            var chip = ShellTheme.NewButton("S.Button.Ghost", chipContent, "top.airport");
            chip.Height = 36;
            chip.Click += (_, _) => Toggle(ShellPanel.Airport);

            _pauseAction.MinWidth = 116;
            _removeAction.Margin = new Thickness(8, 0, 12, 0);

            var bar = new DockPanel { LastChildFill = false };
            foreach (var item in new FrameworkElement[] { mark, name, divider, chip })
                AddDocked(bar, item, Dock.Left);
            AddDocked(bar, _removeAction, Dock.Right);
            AddDocked(bar, _pauseAction, Dock.Right);
            return ShellTheme.Isolate(new Border
            {
                Height = 52, Background = ShellTheme.Chrome,
                BorderBrush = ShellTheme.Line,
                BorderThickness = new Thickness(0, 0, 0, 1), Child = bar
            });
        }

        private Button RailButton(ShellPanel panel, string icon, string label)
        {
            var glyph = ShellTheme.Icon(icon, 20);
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            var text = ShellTheme.Label(label, 10.5);
            text.HorizontalAlignment = HorizontalAlignment.Center;
            text.Margin = new Thickness(0, 5, 0, 0);
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(glyph);
            stack.Children.Add(text);
            var content = new Grid();
            content.Children.Add(stack);
            if (panel == ShellPanel.Traffic)
            {
                _badge.Child = _badgeText;
                _badgeText.HorizontalAlignment = HorizontalAlignment.Center;
                content.Children.Add(_badge);
            }
            var button = ShellTheme.NewButton("S.Rail", content,
                $"rail.{panel}".ToLowerInvariant());
            button.Click += (_, _) => Toggle(panel);
            _rail[panel] = button;
            return button;
        }

        private Border BuildRail()
        {
            var top = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
            top.Children.Add(RailButton(ShellPanel.Traffic, ShellIcons.Plane, "Tráfico"));
            top.Children.Add(RailButton(ShellPanel.Airport, ShellIcons.Tower, "Aeropuerto"));
            top.Children.Add(RailButton(ShellPanel.FlightPlan, ShellIcons.Route, "Plan vuelo"));
            top.Children.Add(RailButton(ShellPanel.Timetable, ShellIcons.Clock, "Horarios"));
            top.Children.Add(RailButton(ShellPanel.Log, ShellIcons.Log, "Registro"));
            var settings = RailButton(ShellPanel.Settings, ShellIcons.Sliders, "Ajustes");
            var dock = new DockPanel();
            AddDocked(dock, settings, Dock.Bottom);
            dock.Children.Add(top);
            return ShellTheme.Isolate(new Border
            {
                Width = 72, Background = ShellTheme.Chrome,
                BorderBrush = ShellTheme.Line,
                BorderThickness = new Thickness(0, 0, 1, 0), Child = dock
            });
        }

        private Border BuildSidePanel()
        {
            var close = ShellTheme.NewButton("S.Tool",
                ShellTheme.Icon(ShellIcons.Close, 16, ShellTheme.Ink2),
                "panel.close", "Cerrar (Esc)");
            close.Margin = new Thickness(0, 0, 8, 0);
            close.Click += (_, _) => Toggle(_panel);
            _sideTitle.Margin = new Thickness(16, 0, 0, 0);
            var header = new DockPanel { Height = 48 };
            AddDocked(header, close, Dock.Right);
            header.Children.Add(_sideTitle);
            var dock = new DockPanel();
            AddDocked(dock, header, Dock.Top);
            dock.Children.Add(_sideBody);
            _side.Child = dock;
            return ShellTheme.Isolate(_side);
        }

        private Border BuildStatusBar()
        {
            var left = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(12, 0, 0, 0)
            };
            foreach (var item in new UIElement[]
                     { _simDot, _simText, Divider(), _airportText, Divider(), _trafficText })
                left.Children.Add(item);
            var right = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 12, 0)
            };
            right.Children.Add(ShellTheme.Label(
                "Ctrl+T: panel de pruebas", 11.5, ShellTheme.Ink3));
            right.Children.Add(Divider());
            right.Children.Add(ShellTheme.Label(
                $"{Stage} Test {TestNumber}", 11.5, ShellTheme.Ink3));
            var bar = new DockPanel { LastChildFill = false };
            AddDocked(bar, left, Dock.Left);
            AddDocked(bar, right, Dock.Right);
            return ShellTheme.Isolate(new Border
            {
                Height = 28, Background = ShellTheme.Chrome,
                BorderBrush = ShellTheme.Line,
                BorderThickness = new Thickness(0, 1, 0, 0), Child = bar
            });
        }

        private Grid BuildConfirmDialog()
        {
            var title = ShellTheme.Label("¿Retirar todo el tráfico?", 16, bold: true);
            _confirmBody.TextWrapping = TextWrapping.Wrap;
            _confirmBody.Margin = new Thickness(0, 8, 0, 20);
            var remove = ShellTheme.NewButton("S.Button.Danger",
                "Retirar tráfico", "confirm.ok");
            remove.Margin = new Thickness(8, 0, 0, 0);
            remove.Click += (_, _) => RemoveAll();
            _confirmCancel.Click += (_, _) => _confirm.Visibility = Visibility.Collapsed;
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            buttons.Children.Add(_confirmCancel);
            buttons.Children.Add(remove);
            var stack = new StackPanel { Width = 340 };
            stack.Children.Add(title);
            stack.Children.Add(_confirmBody);
            stack.Children.Add(buttons);

            var scrim = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(178, 10, 13, 19))
            };
            scrim.MouseLeftButtonDown += (_, _) => _confirm.Visibility = Visibility.Collapsed;
            var card = ShellTheme.Floating(stack, new Thickness(22));
            card.HorizontalAlignment = HorizontalAlignment.Center;
            card.VerticalAlignment = VerticalAlignment.Center;
            KeyboardNavigation.SetTabNavigation(card, KeyboardNavigationMode.Cycle);
            _confirm.Children.Add(scrim);
            _confirm.Children.Add(card);
            return ShellTheme.Isolate(_confirm);
        }

        // --------------------------------------------------------------- map

        private void BuildMapOverlays()
        {
            if (_mapCanvas != null) _mapCanvas.Background = MapBackdrop();

            // Legend and "N ↑" come from Program.cs: the legend is restyled
            // in place, the north text is replaced by a compass.
            _legend = mapHost.Children.OfType<Border>().FirstOrDefault();
            if (_legend != null) StyleLegend(_legend);
            foreach (var north in mapHost.Children.OfType<TextBlock>())
                north.Visibility = Visibility.Collapsed;

            mapHost.Children.Add(BuildCompass());
            mapHost.Children.Add(BuildScale());
            mapHost.Children.Add(BuildMapControls());

            var pauseLabel = ShellTheme.IconLabel(ShellIcons.Pause, "Tráfico en pausa");
            _pausedBadge.Child = pauseLabel;
            _pausedBadge.Background = ShellTheme.Active;
            _pausedBadge.CornerRadius = new CornerRadius(6);
            _pausedBadge.Padding = new Thickness(12, 7, 14, 7);
            _pausedBadge.Margin = new Thickness(12);
            _pausedBadge.HorizontalAlignment = HorizontalAlignment.Center;
            _pausedBadge.VerticalAlignment = VerticalAlignment.Top;
            _pausedBadge.Visibility = Visibility.Collapsed;
            TextElement.SetForeground(_pausedBadge, ShellTheme.ActiveInk);
            mapHost.Children.Add(ShellTheme.Isolate(_pausedBadge));

            mapHost.Children.Add(_welcome.Root);
            _flightCard.CloseRequested += () =>
            {
                _flightCardVisible = false;
                _flightCard.Hide();
            };
            mapHost.Children.Add(_flightCard.Root);
        }

        // Faint chart grid, visible whenever there is no satellite imagery.
        private static DrawingBrush MapBackdrop()
        {
            var group = new DrawingGroup();
            group.Children.Add(new GeometryDrawing(
                new SolidColorBrush(Color.FromRgb(18, 23, 32)), null,
                new RectangleGeometry(new Rect(0, 0, 64, 64))));
            var pen = new Pen(
                new SolidColorBrush(Color.FromArgb(18, 150, 175, 220)), 1);
            group.Children.Add(new GeometryDrawing(null, pen,
                Geometry.Parse("M0,0.5 H64 M0.5,0 V64")));
            return new DrawingBrush(group)
            {
                TileMode = TileMode.Tile,
                Viewport = new Rect(0, 0, 64, 64),
                ViewportUnits = BrushMappingMode.Absolute
            };
        }

        private static void StyleLegend(Border legend)
        {
            static StackPanel Column(string title,
                params (Brush Colour, double Line, string Label)[] rows)
            {
                var column = new StackPanel();
                var heading = ShellTheme.Label(title, 11, ShellTheme.Ink2, bold: true);
                heading.Margin = new Thickness(0, 0, 0, 5);
                column.Children.Add(heading);
                foreach (var (colour, line, label) in rows)
                {
                    var row = new StackPanel
                    {
                        Orientation = Orientation.Horizontal, Height = 18
                    };
                    FrameworkElement swatch = line > 0
                        ? new Border { Width = 16, Height = line, Background = colour }
                        : new Ellipse
                        {
                            Width = 9, Height = 9, Fill = colour,
                            Stroke = Brushes.White, StrokeThickness = 1,
                            Margin = new Thickness(0, 0, 0, 0)
                        };
                    swatch.VerticalAlignment = VerticalAlignment.Center;
                    var slot = new Grid { Width = 18, Margin = new Thickness(0, 0, 8, 0) };
                    slot.Children.Add(swatch);
                    row.Children.Add(slot);
                    row.Children.Add(ShellTheme.Label(label, 11.5));
                    column.Children.Add(row);
                }
                return column;
            }

            var aircraft = Column("Aviones",
                (Brushes.DodgerBlue, 0, "Tu avión"),
                (Brushes.LimeGreen, 0, "Seleccionado"),
                (Brushes.Red, 0, "TrafficBrain"),
                (Brushes.Yellow, 0, "Otro tráfico"));
            var routes = Column("Rutas",
                (Brushes.Orange, 3, "Taxi"),
                (Brushes.Yellow, 2, "Line-up"),
                (Brushes.Gray, 2, "Llegada"));
            routes.Margin = new Thickness(22, 0, 0, 0);
            var columns = new StackPanel { Orientation = Orientation.Horizontal };
            columns.Children.Add(aircraft);
            columns.Children.Add(routes);

            legend.Child = columns;
            legend.Background = ShellTheme.Panel;
            legend.BorderBrush = ShellTheme.Line;
            legend.CornerRadius = new CornerRadius(8);
            legend.Padding = new Thickness(12, 9, 14, 10);
            legend.Margin = new Thickness(12);
            ShellTheme.Isolate(legend);
        }

        private FrameworkElement? _compassNeedle;
        private TextBlock? _compassLabel;
        private Border BuildCompass()
        {
            // Map is north-up, so N stays up; the needle is the
            // live sim wind (from, magnetic), not a fixed north
            // arrow. Jon's screenshot always pointed north.
            var needle = ShellTheme.Icon(ShellIcons.North, 16,
                ShellTheme.Active, filled: true);
            needle.HorizontalAlignment = HorizontalAlignment.Center;
            needle.RenderTransformOrigin = new Point(0.5, 0.5);
            _compassNeedle = needle;
            var letter = ShellTheme.Label("N", 11, font: ShellTheme.Display);
            letter.HorizontalAlignment = HorizontalAlignment.Center;
            _compassLabel = letter;
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(needle);
            stack.Children.Add(letter);
            return ShellTheme.Isolate(new Border
            {
                Width = 52, Height = 52, CornerRadius = new CornerRadius(8),
                Background = ShellTheme.Panel, BorderBrush = ShellTheme.Line,
                BorderThickness = new Thickness(1), Margin = new Thickness(12),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false, Child = stack
            });
        }

        private Border BuildScale()
        {
            _scaleLine.Height = 6;
            _scaleLine.BorderBrush = ShellTheme.Ink;
            _scaleLine.BorderThickness = new Thickness(1, 0, 1, 1);
            _scaleLine.HorizontalAlignment = HorizontalAlignment.Left;
            var stack = new StackPanel();
            stack.Children.Add(_scaleText);
            stack.Children.Add(_scaleLine);
            _scale.Child = stack;
            _scale.Background = ShellTheme.Panel;
            _scale.CornerRadius = new CornerRadius(6);
            _scale.Padding = new Thickness(8, 4, 8, 7);
            _scale.Margin = new Thickness(12);
            _scale.HorizontalAlignment = HorizontalAlignment.Left;
            _scale.VerticalAlignment = VerticalAlignment.Bottom;
            _scale.IsHitTestVisible = false;
            _scale.Visibility = Visibility.Collapsed;
            return ShellTheme.Isolate(_scale);
        }

        private Grid BuildMapControls()
        {
            var stack = new StackPanel();
            Button Tool(string icon, string id, string tip, Action action)
            {
                var button = ShellTheme.NewButton("S.Tool",
                    ShellTheme.Icon(icon, 18), id, tip);
                ToolTipService.SetPlacement(button, PlacementMode.Left);
                button.Click += (_, _) => { action(); Refresh(); };
                stack.Children.Add(button);
                return button;
            }
            void Rule() => stack.Children.Add(new Border
            {
                Height = 1, Background = ShellTheme.Line,
                Margin = new Thickness(4, 3, 4, 3)
            });

            Tool(ShellIcons.Plus, "map.zoomin", "Acercar", () => Zoom(1.3));
            Tool(ShellIcons.Minus, "map.zoomout", "Alejar", () => Zoom(1 / 1.3));
            Rule();
            _followButton = Tool(ShellIcons.Follow, "map.follow",
                "Seguir al avión seleccionado", () => SetFollow(!_followAircraft));
            _centreButton = Tool(ShellIcons.Locate, "map.centre",
                "Centrar en mi avión", CentreOnUser);
            _frameButton = Tool(ShellIcons.Frame, "map.frame",
                "Ver todo el aeropuerto", FrameAirport);
            Rule();
            _dimButton = Tool(ShellIcons.Moon, "map.dim",
                "Atenuar imagen satélite", () => _dimmed = !_dimmed);
            _amdbButton = Tool(ShellIcons.Grid, "map.amdb",
                "Carta AMDB del aeropuerto", () => SetAmdbMode(!_amdbMode));
            _radarButton = Tool(ShellIcons.Radar, "map.radar",
                "Modo radar: anillos, final y punto GA",
                () => SetRadarMode(!_radarMode));
            Tool(ShellIcons.Legend, "map.legend", "Mostrar u ocultar la leyenda", () =>
            {
                if (_legend != null)
                    _legend.Visibility = _legend.Visibility == Visibility.Visible
                        ? Visibility.Collapsed : Visibility.Visible;
            });

            var controls = ShellTheme.Floating(stack, new Thickness(3));
            controls.HorizontalAlignment = HorizontalAlignment.Right;
            controls.VerticalAlignment = VerticalAlignment.Bottom;
            controls.Margin = new Thickness(12);
            return ShellTheme.Isolate(controls);
        }

        // ----------------------------------------------------------- actions

        private void WireEvents()
        {
            _traffic.Picked += PickFlight;
            _traffic.TestPanelRequested += () =>
            {
                _showTestPanel = true;
                ApplyTestPanel();
            };
            _airport.Form.LoadRequested += LoadAirport;
            _airport.Form.DetectRequested += DetectAirport;
            _welcome.Form.LoadRequested += LoadAirport;
            _welcome.Form.DetectRequested += DetectAirport;
            _airport.FrameRequested += () => { FrameAirport(); Refresh(); };
            _logView.FolderRequested += OpenLogFolder;
            _flightPlan.GenerateRequested += GenerateFlightPlan;
            _settings.TestPanelToggled += on =>
            {
                _showTestPanel = on;
                ApplyTestPanel();
            };
            _pauseAction.Click += (_, _) => TogglePause();
            _removeAction.Click += (_, _) => AskRemove();
            window.PreviewKeyDown += OnKey;
            _mapCanvas?.AddHandler(UIElement.MouseWheelEvent,
                new MouseWheelEventHandler((_, _) => UpdateScale()), true);
        }

        private void OnKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.T && Keyboard.Modifiers == ModifierKeys.Control)
            {
                _showTestPanel = !_showTestPanel;
                ApplyTestPanel();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && _confirm.Visibility == Visibility.Visible)
            {
                _confirm.Visibility = Visibility.Collapsed;
                e.Handled = true;
            }
            else if (e.Key == Key.Escape && _panel != ShellPanel.None)
            {
                Toggle(_panel);
                e.Handled = true;
            }
        }

        private void ApplyTestPanel()
        {
            testPanel.Visibility = _showTestPanel
                ? Visibility.Visible : Visibility.Collapsed;
            mainGrid.ColumnDefinitions[0].Width =
                new GridLength(_showTestPanel ? 400 : 0);
            _settings.TestPanelOn = _showTestPanel;
            FitSidePanel();
        }

        private void Toggle(ShellPanel panel)
        {
            _panel = _panel == panel ? ShellPanel.None : panel;
            foreach (var (key, button) in _rail)
                button.Tag = key == _panel ? "on" : null;
            var (title, body, width) = _panel switch
            {
                ShellPanel.Traffic => ("Tráfico", _traffic.Root, 340d),
                ShellPanel.Airport => ("Aeropuerto", _airport.Root, 340d),
                ShellPanel.FlightPlan => ("Plan de vuelo", _flightPlan.Root, 640d),
                ShellPanel.Timetable => ("Horarios", _timetable.Root, 920d),
                ShellPanel.Log => ("Registro en vivo", _logView.Root, 540d),
                ShellPanel.Settings => ("Ajustes", _settings.Root, 340d),
                _ => ("", null!, 0d)
            };
            _sideTitle.Text = title;
            _sideBody.Content = body;
            if (width > 0) _preferredSideWidth = width;
            FitSidePanel();
            _side.Visibility = _panel == ShellPanel.None
                ? Visibility.Collapsed : Visibility.Visible;
            Refresh();
        }

        private void LoadAirport(string ident)
        {
            _previousIdent = "";
            engine.IcaoBox.Text = ident;
            engine.IcaoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            _deadline = DateTime.UtcNow.AddSeconds(10);
            _message = $"Pidiendo {_airportIdent} a MSFS…";
            Refresh();
        }

        private void DetectAirport()
        {
            if (_userPosition == null || _simConnect == null)
            {
                _message = "Aún no hay posición del sim. Escribe el ICAO.";
            }
            else
            {
                _previousIdent = _airportIdent;
                _airportIdent = "";
                _simConnect.RequestNearbyAirports();
                _deadline = DateTime.UtcNow.AddSeconds(10);
                _message = "Detectando…";
            }
            Refresh();
        }

        private void TrackAirportRequest(bool loaded)
        {
            if (_deadline != null && loaded && _airportIdent.Length > 0)
            {
                _message = $"Cargado {_airportIdent}";
                _deadline = null;
            }
            else if (_deadline < DateTime.UtcNow)
            {
                if (_airportIdent.Length == 0) _airportIdent = _previousIdent;
                _message = "Sin respuesta del sim. Revisa o escribe el ICAO.";
                _deadline = null;
            }
        }

        private void PickFlight(int index)
        {
            if (index < 0 || index >= _fleet.Count) return;
            if (index < engine.Fleet.Items.Count) engine.Fleet.SelectedIndex = index;
            _flightCardVisible = true;
            var position = _fleet[index].GetPosition();
            if (position.Lat != 0 || position.Lon != 0)
            {
                SetFollow(false);
                CentreMapOn(position.Lat, position.Lon, _pixelsPerMeter);
            }
            Refresh();
        }

        private void SetFollow(bool on)
        {
            engine.Follow.IsChecked = on;
            _followAircraft = on;
        }

        private void CentreOnUser()
        {
            if (_userPosition is not { } user) return;
            SetFollow(false);
            CentreMapOn(user.Lat, user.Lon, Math.Max(_pixelsPerMeter, 0.15));
        }

        // Fits all runway ends in view; the margin covers taxiways and aprons.
        private void FrameAirport()
        {
            SetFollow(false);
            if (_runwayEnds.Count == 0 || _mapCanvas is not { ActualWidth: > 10 })
            {
                CentreMapOn(_originLat, _originLon, pixelsPerMeter: 0.05);
                return;
            }
            var minLat = _runwayEnds.Min(r => r.Lat);
            var maxLat = _runwayEnds.Max(r => r.Lat);
            var minLon = _runwayEnds.Min(r => r.Lon);
            var maxLon = _runwayEnds.Max(r => r.Lon);
            var (x1, y1) = ToWorldMeters(maxLat, minLon);
            var (x2, y2) = ToWorldMeters(minLat, maxLon);
            var scale = Math.Min(
                _mapCanvas.ActualWidth / (Math.Max(Math.Abs(x2 - x1), 800) * 1.3),
                _mapCanvas.ActualHeight / (Math.Max(Math.Abs(y2 - y1), 800) * 1.3));
            CentreMapOn((minLat + maxLat) / 2, (minLon + maxLon) / 2,
                Math.Clamp(scale, 0.005, 2.0));
        }

        private void TogglePause()
        {
            if (!_phaseRunning) return;
            engine.Pause.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Refresh();
        }

        private void AskRemove()
        {
            var count = Snapshot().Count;
            if (count == 0) return;
            _confirmBody.Text =
                (count == 1 ? "Se eliminará 1 avión" : $"Se eliminarán {count} aviones") +
                " de TrafficBrain del simulador y se detendrá la prueba en curso.";
            _confirm.Visibility = Visibility.Visible;
            window.Dispatcher.BeginInvoke(DispatcherPriority.Input,
                () => { _confirmCancel.Focus(); });
        }

        private void RemoveAll()
        {
            _confirm.Visibility = Visibility.Collapsed;
            engine.Reset.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Refresh();
        }

        private static void OpenLogFolder()
        {
            if (_sessionLogPath.Length == 0) return;
            try
            {
                System.Diagnostics.Process.Start(
                    new System.Diagnostics.ProcessStartInfo(
                        System.IO.Path.GetDirectoryName(_sessionLogPath)!)
                    { UseShellExecute = true });
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Log.Warning(ex, "Could not open the log folder");
            }
        }

        // ----------------------------------------------------------- refresh

        private static List<ShellFlight> Snapshot()
        {
            var flights = new List<ShellFlight>();
            for (var i = 0; i < _fleet.Count; i++)
            {
                var m = _fleet[i];
                var state = m.GetState().ToString();
                if (state == "NotSpawned") continue;
                flights.Add(new ShellFlight(i, m.Callsign,
                    $"{m.Profile.Type.IcaoType}", state,
                    $"{m.RouteFrom}", $"{m.RouteTo}", $"{m.OriginStand}",
                    $"{m.GetSpeedKts():F0}", $"{m.GetAltitudeFt():F0}",
                    i == _selectedAircraft));
            }
            return flights;
        }

        private static List<string> Runways()
        {
            var runways = new List<string>();
            for (var i = 0; i + 1 < _runwayEnds.Count; i += 2)
                runways.Add($"{RunwayDesignator(_runwayEnds[i])} / " +
                            RunwayDesignator(_runwayEnds[i + 1]));
            return runways;
        }

        private void UpdateScale()
        {
            var visible = _taxiGraph != null && _pixelsPerMeter > 0;
            _scale.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            if (!visible) return;
            var metres = 110 / _pixelsPerMeter;              // ~110 px long
            var power = Math.Pow(10, Math.Floor(Math.Log10(metres)));
            var round = power * (metres / power >= 5 ? 5 : metres / power >= 2 ? 2 : 1);
            _scaleLine.Width = round * _pixelsPerMeter;
            _scaleText.Text = round >= 1000 ? $"{round / 1000:0.#} km" : $"{round:0} m";
        }


        private static ShellFlightCard FlightCardSnapshot(
            TrafficBrain.SimInterface.AircraftManager m)
        {
            var state = m.GetState().ToString();
            var (_, label) = ShellPhase.Describe(state);
            var status = state switch
            {
                "Parked" or "Complete" => "EN ESCALA · SERVICIOS",
                "Pushback" => "EN PUSHBACK",
                "TaxiOut" or "HoldingShort" or "LineUp" =>
                    "RODANDO A PISTA",
                "Final" or "FinalApproach" => "EN FINAL",
                "GoAround" => "MOTOR Y AL AIRE",
                "Climb" or "Cruise" or "Airborne" =>
                    "EN RUTA Y A TIEMPO",
                _ => label.ToUpperInvariant()
            };
            var plan = m.CurrentFlightPlan;
            var pos = m.GetPosition();
            double totalKm, remainingKm;
            if (plan != null)
            {
                totalKm = plan.TotalDistanceMeters / 1000;
                remainingKm = Math.Min(totalKm, DistKm(pos,
                    plan.Destination.Latitude,
                    plan.Destination.Longitude));
            }
            else
            {
                totalKm = Math.Max(1, DistKm(
                    (_originLat, _originLon), pos) * 2);
                remainingKm = totalKm / 2;
            }
            var flownKm = Math.Max(0, totalKm - remainingKm);
            var progress = totalKm <= 0 ? 0
                : Math.Clamp(flownKm / totalKm, 0, 1);
            var eet = plan?.EstimatedEnrouteTime ??
                TimeSpan.FromMinutes(totalKm / 12);
            var elapsed = m.DepartureTime is { } dep
                ? DateTime.Now - dep
                : TimeSpan.FromTicks(
                    (long)(eet.Ticks * progress));
            if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
            var remaining = eet - elapsed;
            if (remaining < TimeSpan.Zero)
                remaining = TimeSpan.Zero;
            static string Fmt(TimeSpan t) =>
                $"{(int)t.TotalHours} h {t.Minutes:00} min";
            return new ShellFlightCard(
                m.Callsign, m.Profile.Type.Model,
                m.Profile.Type.IcaoType,
                m.Identity?.Registration ?? "",
                m.Identity?.Squawk ?? 0, status,
                state != "GoAround",
                m.RouteFrom, m.RouteTo, m.OriginStand,
                m.DepartureTime?.ToString("HH:mm") ?? "--:--",
                m.ArrivalTime?.ToString("HH:mm") ?? "--:--",
                progress, flownKm, remainingKm,
                Fmt(elapsed), Fmt(eet), Fmt(remaining),
                _groundHandling?.StatusFor(m));
        }

        private static double DistKm(
            (double Lat, double Lon) a, double lat, double lon)
        {
            var n = (lat - a.Lat) * 111.32;
            var e = (lon - a.Lon) * 111.32 *
                Math.Cos(a.Lat * Math.PI / 180);
            return Math.Sqrt(n * n + e * e);
        }
        private static double DistKm(
            (double Lat, double Lon) a,
            (double Lat, double Lon) b) => DistKm(a, b.Lat, b.Lon);

        private void Refresh()
        {
            var connected = _simConnect is { IsConnected: true };
            var loaded = _taxiGraph != null;
            TrackAirportRequest(loaded);
            var ident = _airportIdent;
            var flights = Snapshot();
            var stands = _parkings?.Count ?? 0;
            var runways = Runways();
            var paused = _paused && _phaseRunning;

            _chipIdent.Text = ident;
            _chipIdent.Visibility = ident.Length > 0
                ? Visibility.Visible : Visibility.Collapsed;
            _chipName.Text = ident.Length == 0 ? "Elegir aeropuerto"
                : loaded ? _airportName : "Cargando trazado…";
            _pauseAction.IsEnabled = _phaseRunning;
            if (paused != _showingResume)
            {
                _showingResume = paused;
                _pauseAction.Content = paused
                    ? ShellTheme.IconLabel(ShellIcons.Play, "Reanudar")
                    : ShellTheme.IconLabel(ShellIcons.Pause, "Pausar");
                _pauseAction.Tag = paused ? "on" : null;
            }
            _removeAction.IsEnabled = flights.Count > 0;
            _badge.Visibility = flights.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;
            _badgeText.Text = $"{flights.Count}";

            if (_panel == ShellPanel.Traffic) _traffic.Update(flights);
            if (_panel == ShellPanel.Airport)
                _airport.Update(ident, _airportName, loaded, stands, runways);
            if (_panel == ShellPanel.Log) _logView.Update(_sessionLogPath);
            if (_panel == ShellPanel.Timetable) _timetable.Update(BoardSnapshot());
            PollGeneratedFlight();
            if (_panel == ShellPanel.FlightPlan)
                _flightPlan.Update(_fpStatus, _fpDetails);
            UpdateFpRouteLayer();
            _airport.Form.Status = _message;
            _welcome.Form.Status = _message;

            _welcome.Root.Visibility = !loaded && _panel != ShellPanel.Airport
                ? Visibility.Visible : Visibility.Collapsed;
            _welcome.Update(ident, connected);
            _pausedBadge.Visibility = paused
                ? Visibility.Visible : Visibility.Collapsed;
            _followButton.IsEnabled = _frameButton.IsEnabled = loaded;
            _centreButton.IsEnabled = loaded && _userPosition != null;
            _followButton.Tag = loaded && _followAircraft ? "on" : null;
            _dimButton.Tag = _dimmed ? "on" : null;
            _amdbButton.IsEnabled = loaded;
            _amdbButton.Tag = _amdbMode ? "on" : null;
            _radarButton.IsEnabled = loaded;
            _radarButton.Tag = _radarMode ? "on" : null;
            UpdateRadarLayer();
            if (_flightCardVisible &&
                _selectedAircraft >= 0 &&
                _selectedAircraft < _fleet.Count &&
                _fleet[_selectedAircraft].GetState().ToString()
                    != "NotSpawned")
                _flightCard.Update(FlightCardSnapshot(
                    _fleet[_selectedAircraft]));
            else if (_flightCardVisible)
                _flightCard.Hide();
            if (_tileLayer != null && !_amdbMode)
                _tileLayer.Opacity = _dimmed ? 0.3 : 0.92;
            UpdateAmdbZones();
            UpdateScale();
            if (_compassNeedle != null && SimEnvReceived)
            {
                _compassNeedle.RenderTransform =
                    new RotateTransform(SimWindFromMagneticDeg);
                if (_compassLabel != null)
                    _compassLabel.Text =
                        $"N {SimWindFromMagneticDeg:000}°/" +
                        $"{SimWindKt:F0}kt";
            }

            _simDot.Fill = connected ? ShellTheme.Ok : ShellTheme.Ink3;
            _simText.Text = connected ? "MSFS conectado" : "Sin conexión con MSFS";
            _airportText.Text = (ident.Length == 0 ? "Sin aeropuerto"
                : loaded ? $"{ident}: {stands} stands, {runways.Count} pistas" +
                    (_activeRunway.HasValue
                        ? $" · RWY {RunwayDesignator(_activeRunway.Value)} en uso"
                        : "")
                : $"{ident}: esperando trazado") +
                $" · {_userStandText}" +
                (_simEnvReceived ? $" · {SimEnvText()}" : "");
            _trafficText.Text = flights.Count == 1 ? "1 avión" : $"{flights.Count} aviones";

            // Jon's own aircraft: the blue marker from Test 123
            // (green is the selected TrafficBrain aircraft).
            DrawUserMarker();
        }
    }
}
