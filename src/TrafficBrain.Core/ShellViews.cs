using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Serilog;

namespace TrafficBrain.Core;

// The shell's views. They only display what they are given and raise
// events; none of them touches engine state.

// ---------------------------------------------------------------- traffic

internal sealed record ShellFlight(
    int Index, string Callsign, string Type, string State,
    string From, string To, string Stand, string SpeedKt,
    string AltitudeFt, bool Selected);

internal enum ShellPhaseGroup { Air, Runway, Taxi, Stand }

internal static class ShellPhase
{
    public static string Title(ShellPhaseGroup group) => group switch
    {
        ShellPhaseGroup.Air => "En el aire",
        ShellPhaseGroup.Runway => "En pista",
        ShellPhaseGroup.Taxi => "Rodando",
        _ => "En plataforma"
    };

    // By name, so new engine states still show up (as their own name).
    public static (ShellPhaseGroup Group, string Label) Describe(string state) =>
        state switch
        {
            "Airborne" or "Climb" => (ShellPhaseGroup.Air, "Ascendiendo"),
            "Downwind" => (ShellPhaseGroup.Air, "Viento en cola"),
            "Base" => (ShellPhaseGroup.Air, "En base"),
            "Final" or "FinalApproach" => (ShellPhaseGroup.Air, "En final"),
            "GoAround" => (ShellPhaseGroup.Air, "Motor y al aire"),
            "LineUp" => (ShellPhaseGroup.Runway, "Entrando en pista"),
            "Takeoff" or "TakingOff" => (ShellPhaseGroup.Runway, "Despegando"),
            "Landing" => (ShellPhaseGroup.Runway, "Aterrizando"),
            "Rollout" => (ShellPhaseGroup.Runway, "Frenando en pista"),
            "RunwayExit" => (ShellPhaseGroup.Taxi, "Abandonando pista"),
            "AwaitingStand" => (ShellPhaseGroup.Taxi, "Esperando stand"),
            "AwaitingFollowMe" => (ShellPhaseGroup.Taxi, "Esperando follow-me"),
            "TaxiIn" => (ShellPhaseGroup.Taxi, "Rodando al stand"),
            "Taxi" or "Taxiing" or "TaxiOut" => (ShellPhaseGroup.Taxi, "Rodando"),
            "HoldingShort" => (ShellPhaseGroup.Taxi, "En punto de espera"),
            "Parked" => (ShellPhaseGroup.Stand, "Aparcado"),
            "Complete" => (ShellPhaseGroup.Stand, "Completado"),
            _ => (ShellPhaseGroup.Taxi,
                Regex.Replace(state, "(?<=[a-z])(?=[A-Z])", " "))
        };
}

// Flight strips, like a tower strip bay, grouped by phase of flight.
internal sealed class ShellTrafficView
{
    private readonly StackPanel _list = new() { Margin = new Thickness(12, 2, 6, 12) };
    private readonly StackPanel _empty;
    private readonly Dictionary<int, Strip> _strips = new();
    private string _layout = "";

    public FrameworkElement Root { get; }
    public event Action<int>? Picked;
    public event Action? TestPanelRequested;

    public ShellTrafficView()
    {
        var open = ShellTheme.NewButton("S.Button",
            "Abrir panel de pruebas", "traffic.testpanel");
        open.Click += (_, _) => TestPanelRequested?.Invoke();
        _empty = ShellTheme.EmptyState(ShellIcons.Plane, "Aún no hay tráfico",
            "Genera aviones desde el panel de pruebas y aparecerán aquí.", open);
        var root = new Grid();
        root.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _list
        });
        root.Children.Add(_empty);
        Root = ShellTheme.Isolate(root);
    }

    public void Update(IReadOnlyList<ShellFlight> flights)
    {
        _empty.Visibility = flights.Count == 0
            ? Visibility.Visible : Visibility.Collapsed;
        var ordered = flights
            .Select(f => (Flight: f, Phase: ShellPhase.Describe(f.State)))
            .OrderBy(x => x.Phase.Group).ThenBy(x => x.Flight.Index)
            .ToList();
        // Controls are rebuilt only when membership or grouping changes,
        // so hover, focus and scroll survive the periodic refresh.
        var layout = string.Join("|", ordered.Select(x =>
            $"{x.Flight.Index}.{x.Phase.Group}.{x.Flight.Callsign}"));
        if (layout != _layout)
        {
            _layout = layout;
            _list.Children.Clear();
            _strips.Clear();
            foreach (var group in ordered.GroupBy(x => x.Phase.Group))
            {
                var header = new DockPanel { Margin = new Thickness(2, 12, 4, 6) };
                var count = ShellTheme.Label($"{group.Count()}", 11.5, ShellTheme.Ink3);
                DockPanel.SetDock(count, Dock.Right);
                header.Children.Add(count);
                header.Children.Add(ShellTheme.Label(
                    ShellPhase.Title(group.Key), 11.5, ShellTheme.Ink2, bold: true));
                _list.Children.Add(header);
                foreach (var item in group)
                {
                    var index = item.Flight.Index;
                    var strip = new Strip(index);
                    strip.Root.Click += (_, _) => Picked?.Invoke(index);
                    _strips[index] = strip;
                    _list.Children.Add(strip.Root);
                }
            }
        }
        foreach (var (flight, phase) in ordered)
            _strips[flight.Index].Show(flight, phase.Label, phase.Group);
    }

    private sealed class Strip
    {
        private readonly Border _bar = new()
        {
            Width = 4, CornerRadius = new CornerRadius(3, 0, 0, 3)
        };
        private readonly TextBlock _callsign =
            ShellTheme.Label("", 16, bold: true, font: ShellTheme.Display);
        private readonly TextBlock _type =
            ShellTheme.Label("", 12, ShellTheme.Ink2, font: ShellTheme.Display);
        private readonly TextBlock _speed =
            ShellTheme.Label("", 14, font: ShellTheme.Display);
        private readonly TextBlock _state = ShellTheme.Label("", 12.5);
        private readonly TextBlock _detail =
            ShellTheme.Label("", 12, ShellTheme.Ink2, font: ShellTheme.Display);
        private readonly TextBlock _route =
            ShellTheme.Label("", 11.5, ShellTheme.Ink2, font: ShellTheme.Display);

        public Button Root { get; }

        public Strip(int index)
        {
            var identity = new StackPanel { Orientation = Orientation.Horizontal };
            identity.Children.Add(_callsign);
            _type.Margin = new Thickness(8, 2, 0, 0);
            identity.Children.Add(_type);
            var grid = new Grid { Margin = new Thickness(10, 8, 11, 9) };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (var r = 0; r < 3; r++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            void Place(FrameworkElement element, int row, int column)
            {
                Grid.SetRow(element, row);
                Grid.SetColumn(element, column);
                if (column == 1) element.HorizontalAlignment = HorizontalAlignment.Right;
                grid.Children.Add(element);
            }
            Place(identity, 0, 0);
            Place(_speed, 0, 1);
            Place(_state, 1, 0);
            Place(_detail, 1, 1);
            Place(_route, 2, 0);
            _state.Margin = _detail.Margin = new Thickness(0, 3, 0, 0);
            _route.Margin = new Thickness(0, 3, 0, 0);
            var body = new DockPanel();
            DockPanel.SetDock(_bar, Dock.Left);
            body.Children.Add(_bar);
            body.Children.Add(grid);
            Root = ShellTheme.NewButton("S.Strip", body, $"traffic.strip.{index}");
            Root.Margin = new Thickness(0, 0, 0, 6);
        }

        public void Show(ShellFlight flight, string phase, ShellPhaseGroup group)
        {
            // Same colours as the map markers: selected green, ours red.
            _bar.Background = flight.Selected ? Brushes.LimeGreen : Brushes.Red;
            Root.Tag = flight.Selected ? "on" : null;
            _callsign.Text = flight.Callsign;
            _type.Text = flight.Type;
            _speed.Text = $"{flight.SpeedKt} kt";
            _state.Text = phase;
            _detail.Text = group switch
            {
                ShellPhaseGroup.Air => $"{flight.AltitudeFt} ft",
                ShellPhaseGroup.Stand when flight.Stand.Length > 0 =>
                    $"Stand {flight.Stand}",
                _ => ""
            };
            var route = flight.From.Length > 0 && flight.To.Length > 0
                ? $"{flight.From} – {flight.To}" : "";
            _route.Text = route;
            _route.Visibility = route.Length > 0
                ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}

// ---------------------------------------------------------------- airport

// ICAO field + load + autodetect. Used by the panel and the welcome card.
internal sealed class ShellAirportForm
{
    private readonly TextBlock _status = ShellTheme.Label("", 12, ShellTheme.Ink2);

    public FrameworkElement Root { get; }
    public event Action<string>? LoadRequested;
    public event Action? DetectRequested;

    public string Status
    {
        set
        {
            _status.Text = value;
            _status.Visibility = value.Length > 0
                ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public ShellAirportForm(string idPrefix)
    {
        var box = new TextBox
        {
            Style = (Style)ShellTheme.Resources["S.TextBox"],
            CharacterCasing = CharacterCasing.Upper, MaxLength = 4,
            Height = 36, FontSize = 16, FontFamily = ShellTheme.Display,
            Padding = new Thickness(10, 0, 10, 0)
        };
        AutomationProperties.SetAutomationId(box, $"{idPrefix}.icao");
        AutomationProperties.SetName(box, "Código ICAO");
        var hint = ShellTheme.Label("ICAO, p. ej. EGLL", 13, ShellTheme.Ink3);
        hint.IsHitTestVisible = false;
        hint.Margin = new Thickness(15, 0, 0, 0);
        var field = new Grid();
        field.Children.Add(box);
        field.Children.Add(hint);

        var load = ShellTheme.NewButton("S.Button.Primary", "Cargar", $"{idPrefix}.load");
        load.Height = 36;
        load.MinWidth = 80;
        load.Margin = new Thickness(8, 0, 0, 0);
        load.IsEnabled = false;
        var row = new DockPanel();
        DockPanel.SetDock(load, Dock.Right);
        row.Children.Add(load);
        row.Children.Add(field);

        var detect = ShellTheme.NewButton("S.Button",
            ShellTheme.IconLabel(ShellIcons.Locate, "Detectar el más cercano"),
            $"{idPrefix}.detect");
        detect.Height = 36;
        detect.Margin = new Thickness(0, 8, 0, 0);

        _status.TextWrapping = TextWrapping.Wrap;
        _status.Margin = new Thickness(0, 10, 0, 0);
        _status.Visibility = Visibility.Collapsed;

        void Submit()
        {
            var ident = box.Text.Trim().ToUpperInvariant();
            if (ident.Length > 0) LoadRequested?.Invoke(ident);
        }
        box.TextChanged += (_, _) =>
        {
            hint.Visibility = box.Text.Length == 0
                ? Visibility.Visible : Visibility.Collapsed;
            load.IsEnabled = box.Text.Trim().Length > 0;
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Submit();
            e.Handled = true;
        };
        load.Click += (_, _) => Submit();
        detect.Click += (_, _) => DetectRequested?.Invoke();

        var stack = new StackPanel();
        stack.Children.Add(row);
        stack.Children.Add(detect);
        stack.Children.Add(_status);
        Root = stack;
    }
}

internal sealed class ShellAirportView
{
    private readonly StackPanel _summary = new();
    private readonly TextBlock _icao =
        ShellTheme.Label("", 34, bold: true, font: ShellTheme.Display);
    private readonly TextBlock _name = ShellTheme.Label("", 13, ShellTheme.Ink2);
    private readonly TextBlock _standCount =
        ShellTheme.Label("", 22, font: ShellTheme.Display);
    private readonly TextBlock _runwayCount =
        ShellTheme.Label("", 22, font: ShellTheme.Display);
    private readonly WrapPanel _chips = new() { Margin = new Thickness(0, 10, 0, 0) };
    private readonly StackPanel _layout = new();
    private readonly TextBlock _waiting =
        ShellTheme.Label("Esperando el trazado de MSFS…", 12.5, ShellTheme.Ink2);
    private readonly TextBlock _formTitle = ShellTheme.Label("", 13, bold: true);
    private string _chipKey = "";

    public ShellAirportForm Form { get; } = new("airport");
    public FrameworkElement Root { get; }
    public event Action? FrameRequested;

    public ShellAirportView()
    {
        _icao.HorizontalAlignment = HorizontalAlignment.Left;
        _name.TextWrapping = TextWrapping.Wrap;
        _waiting.Margin = new Thickness(0, 12, 0, 0);

        var figures = new Grid { Margin = new Thickness(0, 16, 0, 0) };
        figures.ColumnDefinitions.Add(new ColumnDefinition());
        figures.ColumnDefinitions.Add(new ColumnDefinition());
        void Figure(TextBlock value, string caption, int column)
        {
            var stack = new StackPanel();
            stack.Children.Add(value);
            stack.Children.Add(ShellTheme.Label(caption, 11.5, ShellTheme.Ink2));
            var tile = new Border
            {
                Background = ShellTheme.Raised, CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 8, 12, 9),
                Margin = new Thickness(column == 0 ? 0 : 4, 0, column == 0 ? 4 : 0, 0),
                Child = stack
            };
            Grid.SetColumn(tile, column);
            figures.Children.Add(tile);
        }
        Figure(_standCount, "stands", 0);
        Figure(_runwayCount, "pistas", 1);

        var frame = ShellTheme.NewButton("S.Button",
            ShellTheme.IconLabel(ShellIcons.Frame, "Ver todo el aeropuerto"),
            "airport.frame");
        frame.Height = 36;
        frame.Margin = new Thickness(0, 12, 0, 0);
        frame.Click += (_, _) => FrameRequested?.Invoke();

        _layout.Children.Add(figures);
        _layout.Children.Add(_chips);
        _layout.Children.Add(frame);

        _summary.Children.Add(_icao);
        _summary.Children.Add(_name);
        _summary.Children.Add(_waiting);
        _summary.Children.Add(_layout);
        _summary.Children.Add(new Border
        {
            Height = 1, Background = ShellTheme.Line,
            Margin = new Thickness(0, 20, 0, 0)
        });

        _formTitle.Margin = new Thickness(0, 16, 0, 10);
        var stack = new StackPanel { Margin = new Thickness(16, 12, 16, 16) };
        stack.Children.Add(_summary);
        stack.Children.Add(_formTitle);
        stack.Children.Add(Form.Root);
        Root = ShellTheme.Isolate(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = stack
        });
    }

    public void Update(string ident, string name, bool loaded, int stands,
        IReadOnlyList<string> runways)
    {
        _summary.Visibility = ident.Length > 0
            ? Visibility.Visible : Visibility.Collapsed;
        _formTitle.Text = ident.Length > 0
            ? "Cambiar de aeropuerto" : "Cargar un aeropuerto";
        _icao.Text = ident;
        _name.Text = loaded ? name : "";
        _name.Visibility = _layout.Visibility =
            loaded ? Visibility.Visible : Visibility.Collapsed;
        _waiting.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;
        _standCount.Text = $"{stands}";
        _runwayCount.Text = $"{runways.Count}";
        var key = string.Join(";", runways);
        if (key == _chipKey) return;
        _chipKey = key;
        _chips.Children.Clear();
        foreach (var runway in runways)
            _chips.Children.Add(new Border
            {
                BorderBrush = ShellTheme.Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 3, 8, 3),
                Margin = new Thickness(0, 0, 6, 6),
                Child = ShellTheme.Label(runway, 12.5, font: ShellTheme.Display)
            });
    }
}

// Shown over the empty map until a layout is loaded.
internal sealed class ShellWelcomeCard
{
    private readonly TextBlock _title = ShellTheme.Label("", 19, bold: true);
    private readonly TextBlock _body = ShellTheme.Label("", 13, ShellTheme.Ink2);
    private readonly Border _activity;

    public ShellAirportForm Form { get; } = new("welcome");
    public FrameworkElement Root { get; }

    public ShellWelcomeCard()
    {
        _title.Margin = new Thickness(0, 0, 0, 6);
        _body.TextWrapping = TextWrapping.Wrap;
        _body.LineHeight = 19;

        var runner = new Border
        {
            Width = 90, Height = 2, Background = ShellTheme.Active,
            HorizontalAlignment = HorizontalAlignment.Left,
            RenderTransform = new TranslateTransform()
        };
        runner.Loaded += (_, _) =>
        {
            if (!SystemParameters.ClientAreaAnimation) return;
            runner.RenderTransform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(-90, 352, TimeSpan.FromSeconds(1.6))
                { RepeatBehavior = RepeatBehavior.Forever });
        };
        _activity = new Border
        {
            Height = 2, Background = ShellTheme.Raised, ClipToBounds = true,
            Margin = new Thickness(0, 14, 0, 0), Child = runner
        };

        var stack = new StackPanel { Width = 352 };
        stack.Children.Add(_title);
        stack.Children.Add(_body);
        stack.Children.Add(_activity);
        Form.Root.Margin = new Thickness(0, 18, 0, 0);
        stack.Children.Add(Form.Root);
        var card = ShellTheme.Floating(stack, new Thickness(24, 22, 24, 24));
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        Root = ShellTheme.Isolate(card);
    }

    public void Update(string ident, bool connected)
    {
        var pending = ident.Length > 0;
        _title.Text = pending ? $"Cargando {ident}" : "Elige un aeropuerto";
        _body.Text = (pending, connected) switch
        {
            (false, true) => "Escribe el código ICAO o detecta el más cercano a tu avión. El trazado se lee de MSFS.",
            (false, false) => "Sin conexión con MSFS. Abre el simulador para leer el trazado.",
            (true, true) => "Esperando el trazado de MSFS. Si tarda, vuelve a cargarlo o elige otro.",
            (true, false) => "Sin conexión con MSFS. Abre el simulador y vuelve a cargar el aeropuerto."
        };
        _activity.Visibility = pending && connected
            ? Visibility.Visible : Visibility.Collapsed;
    }
}

// -------------------------------------------------------------------- log

internal sealed class ShellLogView
{
    private const int MaxRows = 600, TailBytes = 40000;
    private static readonly Regex Entry = new(
        @"^\d{4}-\d{2}-\d{2} (\d{2}:\d{2}:\d{2})\.\d+ \[(\w{3})\] (.*)$",
        RegexOptions.Compiled);

    // A class, not a record: identical lines must stay separate list items.
    private sealed class LogLine(string raw, string level, string time, string message)
    {
        public string Raw => raw;
        public string Time => time;
        public string Message => message;
        public bool IsProblem => level is "WRN" or "ERR" or "FTL";
        public Brush Colour => level switch
        {
            "WRN" => ShellTheme.Warn,
            "ERR" or "FTL" => ShellTheme.Danger,
            "DBG" or "VRB" => ShellTheme.Ink3,
            _ => ShellTheme.Ink
        };
    }

    private readonly ObservableCollection<LogLine> _rows = new();
    private readonly ListBox _list = new()
    {
        SelectionMode = SelectionMode.Extended,
        FontFamily = ShellTheme.Mono, FontSize = 11.5
    };
    private readonly ICollectionView _view;
    private readonly CheckBox _onlyProblems = new() { Content = "Solo avisos y errores" };
    private readonly TextBlock _empty = ShellTheme.Label("", 12.5, ShellTheme.Ink2);
    private string _path = "";
    private string _level = "";
    private long _position;
    private bool _stickToEnd = true;

    public FrameworkElement Root { get; }
    public event Action? FolderRequested;

    public ShellLogView()
    {
        _list.Style = (Style)ShellTheme.Resources["S.LogList"];
        _list.ItemTemplate = (DataTemplate)ShellTheme.Resources["S.LogRow"];
        _list.ItemsSource = _rows;
        VirtualizingPanel.SetScrollUnit(_list, ScrollUnit.Pixel);
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = row => _onlyProblems.IsChecked != true ||
                              ((LogLine)row).IsProblem;
        // Follow new lines only while the user is at the bottom.
        _list.AddHandler(ScrollViewer.ScrollChangedEvent,
            new ScrollChangedEventHandler((_, e) =>
            {
                if (e.OriginalSource is not ScrollViewer scroll) return;
                if (e.ExtentHeightChange == 0)
                    _stickToEnd = scroll.VerticalOffset >= scroll.ScrollableHeight - 2;
                else if (_stickToEnd) scroll.ScrollToEnd();
            }));
        _list.CommandBindings.Add(new CommandBinding(
            ApplicationCommands.Copy, (_, _) => Copy()));

        _onlyProblems.Style = (Style)ShellTheme.Resources["S.Switch"];
        AutomationProperties.SetAutomationId(_onlyProblems, "log.problems");
        _onlyProblems.FontSize = 12;
        _onlyProblems.VerticalAlignment = VerticalAlignment.Center;
        _onlyProblems.Click += (_, _) =>
        {
            _view.Refresh();
            _stickToEnd = true;
            ShowEmptyState();
        };

        var copy = ShellTheme.NewButton("S.Tool",
            ShellTheme.Icon(ShellIcons.Copy, 16), "log.copy",
            "Copiar (la selección, o todo)");
        copy.Click += (_, _) => Copy();
        var folder = ShellTheme.NewButton("S.Button",
            ShellTheme.IconLabel(ShellIcons.Folder, "Abrir carpeta"), "log.folder");
        folder.Margin = new Thickness(6, 0, 0, 0);
        folder.Click += (_, _) => FolderRequested?.Invoke();

        var toolbar = new DockPanel
        {
            Margin = new Thickness(16, 10, 12, 10), LastChildFill = false
        };
        DockPanel.SetDock(_onlyProblems, Dock.Left);
        toolbar.Children.Add(_onlyProblems);
        DockPanel.SetDock(folder, Dock.Right);
        toolbar.Children.Add(folder);
        DockPanel.SetDock(copy, Dock.Right);
        toolbar.Children.Add(copy);

        _empty.HorizontalAlignment = HorizontalAlignment.Center;
        _empty.VerticalAlignment = VerticalAlignment.Top;
        _empty.Margin = new Thickness(0, 32, 0, 0);
        var body = new Grid();
        body.Children.Add(_list);
        body.Children.Add(_empty);

        var root = new DockPanel();
        DockPanel.SetDock(toolbar, Dock.Top);
        root.Children.Add(toolbar);
        root.Children.Add(new Border
        {
            Background = ShellTheme.Chrome, CornerRadius = new CornerRadius(6),
            Margin = new Thickness(12, 0, 12, 12), Padding = new Thickness(0, 4, 0, 4),
            Child = body
        });
        Root = ShellTheme.Isolate(root);
        ShowEmptyState();
    }

    // Appends what has been written since the last call.
    public void Update(string path)
    {
        if (path.Length == 0) return;
        try
        {
            using var file = new System.IO.FileStream(path,
                System.IO.FileMode.Open, System.IO.FileAccess.Read,
                System.IO.FileShare.ReadWrite);
            var restart = path != _path || file.Length < _position ||
                          file.Length - _position > TailBytes;
            if (restart)
            {
                _rows.Clear();
                _path = path;
                _level = "";
                _position = file.Length > TailBytes ? file.Length - TailBytes : 0;
            }
            if (file.Length == _position) return;
            var skipPartial = restart && _position > 0;
            file.Seek(_position, System.IO.SeekOrigin.Begin);
            var buffer = new byte[file.Length - _position];
            var read = 0;
            while (read < buffer.Length)
            {
                var count = file.Read(buffer, read, buffer.Length - read);
                if (count == 0) break;
                read += count;
            }
            // Whole lines only: the last one may still be being written.
            var end = read == 0 ? 0 : Array.LastIndexOf(buffer, (byte)'\n', read - 1) + 1;
            if (end == 0) return;
            _position += end;
            var lines = System.Text.Encoding.UTF8.GetString(buffer, 0, end)
                .Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);
            foreach (var line in skipPartial ? lines.Skip(1) : lines)
                _rows.Add(Row(line));
            while (_rows.Count > MaxRows) _rows.RemoveAt(0);
            ShowEmptyState();
        }
        catch (System.IO.IOException ex) { Log.Debug(ex, "Log panel read failed"); }
    }

    private LogLine Row(string raw)
    {
        var match = Entry.Match(raw);
        // Continuation lines (stack traces) keep their entry's level.
        if (!match.Success) return new LogLine(raw, _level, "", raw.Trim());
        _level = match.Groups[2].Value;
        return new LogLine(raw, _level, match.Groups[1].Value, match.Groups[3].Value);
    }

    private void ShowEmptyState()
    {
        _empty.Text = _onlyProblems.IsChecked == true
            ? "Sin avisos ni errores." : "El registro está vacío.";
        _empty.Visibility = _view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Copy()
    {
        var picked = _list.SelectedItems.Count > 0
            ? _rows.Where(r => _list.SelectedItems.Contains(r))
            : _view.Cast<LogLine>();
        var text = string.Join(Environment.NewLine, picked.Select(r => r.Raw));
        if (text.Length == 0) return;
        try { Clipboard.SetText(text); }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Log.Debug(ex, "Clipboard busy");
        }
    }
}

// --------------------------------------------------------------- settings

internal sealed class ShellSettingsView
{
    private readonly CheckBox _testPanel = new() { Content = "Panel de pruebas" };

    public FrameworkElement Root { get; }
    public event Action<bool>? TestPanelToggled;
    public bool TestPanelOn { set => _testPanel.IsChecked = value; }

    public ShellSettingsView()
    {
        _testPanel.Style = (Style)ShellTheme.Resources["S.Switch"];
        AutomationProperties.SetAutomationId(_testPanel, "settings.testpanel");
        _testPanel.FontSize = 13;
        _testPanel.Click += (_, _) =>
            TestPanelToggled?.Invoke(_testPanel.IsChecked == true);

        var stack = new StackPanel { Margin = new Thickness(16, 4, 16, 16) };
        void Heading(string text)
        {
            var heading = ShellTheme.Label(text, 11.5, ShellTheme.Ink2, bold: true);
            heading.Margin = new Thickness(0, 16, 0, 10);
            stack.Children.Add(heading);
        }
        void Row(string left, string right, Brush? color = null)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 9) };
            var value = ShellTheme.Label(right, 12, ShellTheme.Ink2);
            DockPanel.SetDock(value, Dock.Right);
            row.Children.Add(value);
            row.Children.Add(ShellTheme.Label(left, 12.5, color));
            stack.Children.Add(row);
        }

        Heading("Desarrollo");
        stack.Children.Add(_testPanel);
        var help = ShellTheme.Label(
            "Para generar y controlar aviones de prueba.", 12, ShellTheme.Ink2);
        help.TextWrapping = TextWrapping.Wrap;
        help.Margin = new Thickness(0, 4, 0, 0);
        stack.Children.Add(help);

        Heading("Atajos");
        Row("Panel de pruebas", "Ctrl + T");
        Row("Cerrar panel o diálogo", "Esc");
        Row("Zoom del mapa", "Rueda");
        Row("Mover el mapa", "Arrastrar");

        Heading("Próximamente");
        foreach (var feature in new[]
                 {
                     "Indicativos en el mapa", "Tráfico más cercano",
                     "Ir a mi stand", "Marcas en el mapa", "Ajustes de tráfico"
                 })
            Row(feature, "", ShellTheme.Ink2);

        Root = ShellTheme.Isolate(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = stack
        });
    }
}

// --------------------------------------------------------------- timetable

internal sealed record ShellBoardRow(
    string Time, string Status, string Type, string Callsign,
    string Place, string Stand, bool Predicted);

internal sealed record ShellStandRow(
    string Stand, IReadOnlyList<string> Chips);

// Airline tiles (Tests 144+170): real airline name logos bundled
// as base64 text in assets/airline-logos/logos.b64.txt, embedded
// as a resource and decoded to a local cache on first use
// (113 of the 114
// operators in airlinetypes.json; ACR has no verifiable logo and
// keeps the generated tile). Logos are trademarks of their
// owners, used only to identify the operator in the timetable;
// see assets/airline-logos/README.md. Unknown prefixes and any
// missing/corrupt file fall back to the Test 144 generated tile:
// brand colour + code/name, deterministic colour from letters.
internal static class ShellAirlineTiles
{
    private sealed record Brand(string Name, string Bg, string Fg,
        string Accent);

    private static readonly Dictionary<string, Brand> Known = new()
    {
        ["QTR"] = new("QATAR", "#5C0632", "#FFFFFF", "#C9A86A"),
        ["IBE"] = new("IBERIA", "#D71920", "#FFFFFF", "#FFC72C"),
        ["VLG"] = new("VUELING", "#FFCC00", "#333333", "#6E6E6E"),
        ["RYR"] = new("RYANAIR", "#073590", "#FFFFFF", "#F1C933"),
        ["EZY"] = new("EASYJET", "#FF6600", "#FFFFFF", "#FFFFFF"),
        ["EJU"] = new("EASYJET", "#FF6600", "#FFFFFF", "#FFFFFF"),
        ["WZZ"] = new("WIZZ AIR", "#C6007E", "#FFFFFF", "#06038D"),
        ["DLH"] = new("LUFTHANSA", "#05164D", "#FFFFFF", "#FFAD00"),
        ["AFR"] = new("AIR FRANCE", "#002157", "#FFFFFF", "#ED1C24"),
        ["KLM"] = new("KLM", "#00A1DE", "#FFFFFF", "#003A70"),
        ["BAW"] = new("BRITISH", "#075AAA", "#FFFFFF", "#EB2226"),
        ["UAE"] = new("EMIRATES", "#D71920", "#FFFFFF", "#C9A86A"),
        ["ETD"] = new("ETIHAD", "#BD8B13", "#FFFFFF", "#5C0632"),
        ["THY"] = new("TURKISH", "#E81932", "#FFFFFF", "#FFFFFF"),
        ["SWR"] = new("SWISS", "#DA291C", "#FFFFFF", "#FFFFFF"),
        ["AUA"] = new("AUSTRIAN", "#D81E05", "#FFFFFF", "#FFFFFF"),
        ["SAS"] = new("SAS", "#000099", "#FFFFFF", "#FFFFFF"),
        ["FIN"] = new("FINNAIR", "#0B1560", "#FFFFFF", "#FFFFFF"),
        ["TAP"] = new("TAP", "#008C4A", "#FFFFFF", "#E30613"),
        ["AEA"] = new("AIR EUROPA", "#005EB8", "#FFFFFF", "#E4002B"),
        ["ANE"] = new("AIR NOSTRUM", "#D71920", "#FFFFFF", "#FFC72C"),
        ["IBB"] = new("BINTER", "#009444", "#FFFFFF", "#FFC72C"),
        ["TRA"] = new("TRANSAVIA", "#00A651", "#FFFFFF", "#0B2C5F"),
        ["NAX"] = new("NORWEGIAN", "#D81939", "#FFFFFF", "#00205B"),
        ["LOT"] = new("LOT", "#11397E", "#FFFFFF", "#FFFFFF"),
        ["EIN"] = new("AER LINGUS", "#006272", "#FFFFFF", "#C4D600"),
        ["ICE"] = new("ICELANDAIR", "#001E46", "#FFFFFF", "#FFD200"),
        ["AAL"] = new("AMERICAN", "#0078D2", "#FFFFFF", "#C30019"),
        ["UAL"] = new("UNITED", "#002244", "#FFFFFF", "#00B2D6"),
        ["DAL"] = new("DELTA", "#003366", "#FFFFFF", "#E01933"),
        ["ACA"] = new("AIR CANADA", "#F01428", "#FFFFFF", "#FFFFFF"),
        ["AMX"] = new("AEROMEXICO", "#0B1F4A", "#FFFFFF", "#E4002B"),
        ["AVA"] = new("AVIANCA", "#E4002B", "#FFFFFF", "#FFFFFF"),
        ["LAN"] = new("LATAM", "#1B0088", "#FFFFFF", "#E4002B"),
        ["GLO"] = new("GOL", "#FF7A00", "#FFFFFF", "#FFFFFF"),
        ["AZU"] = new("AZUL", "#0033A0", "#FFFFFF", "#00A3E0"),
        ["CPA"] = new("CATHAY", "#005D63", "#FFFFFF", "#FFFFFF"),
        ["SIA"] = new("SINGAPORE", "#F99F1C", "#1B2A4A", "#00266B"),
        ["ANA"] = new("ANA", "#0A2A6B", "#FFFFFF", "#00A3E0"),
        ["JAL"] = new("JAPAN", "#C80000", "#FFFFFF", "#FFFFFF"),
        ["KAL"] = new("KOREAN", "#00256C", "#FFFFFF", "#E4002B"),
        ["CSN"] = new("CHINA SOUTH.", "#0033A0", "#FFFFFF", "#E4002B"),
        ["CCA"] = new("AIR CHINA", "#C80000", "#FFFFFF", "#FFFFFF"),
        ["CES"] = new("CHINA EAST.", "#0033A0", "#FFFFFF", "#E4002B"),
        ["QFA"] = new("QANTAS", "#E40000", "#FFFFFF", "#FFFFFF"),
        ["ANZ"] = new("AIR NZ", "#111111", "#FFFFFF", "#FFFFFF"),
        ["ETH"] = new("ETHIOPIAN", "#078930", "#FFFFFF", "#FCDD09"),
        ["MSR"] = new("EGYPTAIR", "#003366", "#FFFFFF", "#C9A86A"),
        ["RAM"] = new("ROYAL AIR MAROC", "#C1272D", "#FFFFFF", "#006233"),
        ["SVA"] = new("SAUDIA", "#006C35", "#FFFFFF", "#C9A86A"),
        ["FDX"] = new("FEDEX", "#4D148C", "#FFFFFF", "#FF6600"),
        ["UPS"] = new("UPS", "#351C15", "#FFB500", "#FFB500"),
        ["CLX"] = new("CARGOLUX", "#E4002B", "#FFFFFF", "#0033A0"),
        ["TBR"] = new("TRAFFICBRAIN", "#FFC72C", "#1C1704", "#1A1F28"),
    };

    // Display names for the 114 operators (tooltip).
    private static readonly Dictionary<string, string> Names = new()
    {
        ["AAL"] = "American Airlines",
        ["ACA"] = "Air Canada",
        ["ACR"] = "Aerocenter",
        ["AEA"] = "Air Europa",
        ["AEE"] = "Aegean Airlines",
        ["AFR"] = "Air France",
        ["AME"] = "Ejército del Aire y del Espacio",
        ["AMX"] = "Aeromexico",
        ["ANE"] = "Air Nostrum",
        ["AOM"] = "AOM",
        ["ARG"] = "Aerolineas Argentinas",
        ["AVA"] = "Avianca",
        ["AZG"] = "Silk Way West Airlines",
        ["AZU"] = "Azul Linhas Aereas",
        ["BAW"] = "British Airways",
        ["BCS"] = "DHL Air",
        ["BEL"] = "Brussels Airlines",
        ["BVR"] = "ACM Air Charter",
        ["CCA"] = "Air China",
        ["CFG"] = "Condor",
        ["CSN"] = "China Southern Airlines",
        ["CTN"] = "Croatia Airlines",
        ["CXI"] = "Corendon Airlines",
        ["DAH"] = "Air Algerie",
        ["DLH"] = "Lufthansa",
        ["EAX"] = "EAS Barcelona",
        ["EDW"] = "Edelweiss Air",
        ["EFW"] = "BA Euroflyer",
        ["EIN"] = "Aer Lingus",
        ["EJU"] = "easyJet Europe",
        ["ELI"] = "Elio Jet",
        ["ELY"] = "El Al",
        ["ENT"] = "Enter Air",
        ["ETR"] = "Aerolíneas Estelar",
        ["EVE"] = "Iberojet",
        ["EWG"] = "Eurowings",
        ["EXS"] = "Jet2",
        ["EZS"] = "easyJet Switzerland",
        ["EZY"] = "easyJet",
        ["FFN"] = "Fly & Fun",
        ["FIN"] = "Finnair",
        ["FJO"] = "Flexjet",
        ["FPO"] = "ASL Airlines France",
        ["FYS"] = "European Flyers",
        ["GTI"] = "Atlas Air",
        ["HOP"] = "Air France Hop",
        ["IBB"] = "Binter Canarias",
        ["IBE"] = "Iberia",
        ["IBS"] = "Iberia Express",
        ["INI"] = "Initium Aviation",
        ["ITY"] = "ITA Airways",
        ["JAF"] = "TUI Airlines Belgium",
        ["JDI"] = "Jet Story",
        ["KAC"] = "Kuwait Airways",
        ["KAL"] = "Korean Air",
        ["KLM"] = "KLM",
        ["LAN"] = "LATAM Airlines",
        ["LGL"] = "Luxair",
        ["LHX"] = "Lufthansa City Airlines",
        ["LOT"] = "LOT",
        ["LPE"] = "LATAM Perú",
        ["LUC"] = "Albinati Aeronautics",
        ["LVL"] = "LEVEL",
        ["MAC"] = "Air Arabia Maroc",
        ["MAF"] = "Mister Air",
        ["MBU"] = "Marabu",
        ["MSC"] = "Air Cairo",
        ["MSR"] = "EgyptAir",
        ["NIA"] = "Nile Air",
        ["NJE"] = "NetJets Europe",
        ["NMA"] = "Nesma Airlines",
        ["NOS"] = "Neos",
        ["NOZ"] = "Norwegian",
        ["NSZ"] = "Norwegian Air Sweden",
        ["OCN"] = "Discover Airlines",
        ["PAV"] = "Proair Aviation",
        ["PGT"] = "Pegasus Airlines",
        ["QFY"] = "Quality Fly",
        ["QTR"] = "Qatar Airways",
        ["RAM"] = "Royal Air Maroc",
        ["RIS"] = "Aeris",
        ["RJA"] = "Royal Jordanian",
        ["ROG"] = "CESDA",
        ["ROT"] = "Tarom",
        ["RYR"] = "Ryanair",
        ["SAS"] = "SAS",
        ["SAZ"] = "Rega",
        ["SIA"] = "Singapore Airlines",
        ["SVA"] = "Saudia",
        ["SVW"] = "Global Jet Luxembourg",
        ["SWR"] = "Swiss",
        ["SWT"] = "Swiftair",
        ["TAM"] = "LATAM Brasil",
        ["TAP"] = "TAP Air Portugal",
        ["TDR"] = "Trade Air",
        ["THY"] = "Turkish Airlines",
        ["TRA"] = "Transavia",
        ["TSC"] = "Air Transat",
        ["TUI"] = "TUI fly",
        ["TVF"] = "Transavia France",
        ["UAE"] = "Emirates",
        ["ULC"] = "Albinati Aviation",
        ["UNI"] = "Unicair",
        ["VIR"] = "Virgin Atlantic",
        ["VJH"] = "Air Hamburg",
        ["VJT"] = "VistaJet",
        ["VLG"] = "Vueling",
        ["VOE"] = "Volotea",
        ["VOR"] = "Flight Calibration Services",
        ["WFA"] = "World Aviation Flight Academy",
        ["WFL"] = "World2Fly",
        ["WMT"] = "Wizz Air Malta",
        ["WUK"] = "Wizz Air UK",
        ["WZZ"] = "Wizz Air",
    };

    // Sister/parent brands sharing one logo file.
    private static readonly Dictionary<string, string> LogoAlias = new()
    {
        ["EJU"] = "EZY", ["EZS"] = "EZY",
        ["WMT"] = "WZZ", ["WUK"] = "WZZ",
        ["TVF"] = "TRA", ["NSZ"] = "NOZ",
        ["LPE"] = "LAN", ["TAM"] = "LAN",
    };

    private static readonly Dictionary<string, BitmapImage?> LogoCache =
        new();

    private static Dictionary<string, string>? _logoData;

    private static Dictionary<string, string> LogoData()
    {
        if (_logoData != null) return _logoData;
        var data = new Dictionary<string, string>();
        try
        {
            using var stream = typeof(ShellAirlineTiles).Assembly
                .GetManifestResourceStream("AirlineLogos.b64.txt");
            if (stream != null)
            {
                using var reader = new System.IO.StreamReader(stream);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    var split = line.IndexOf(' ');
                    if (split > 0)
                        data[line[..split]] = line[(split + 1)..];
                }
            }
        }
        catch { /* no embedded logos: generated tiles */ }
        _logoData = data;
        return data;
    }

    private static BitmapImage? LogoFor(string prefix)
    {
        if (LogoCache.TryGetValue(prefix, out var cached))
            return cached;
        BitmapImage? image = null;
        try
        {
            var data = LogoData();
            var key = data.ContainsKey(prefix) ? prefix
                : LogoAlias.TryGetValue(prefix, out var alias)
                    && data.ContainsKey(alias) ? alias : null;
            if (key != null)
            {
                var bytes = Convert.FromBase64String(data[key]);
                var dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(
                        Environment.SpecialFolder.LocalApplicationData),
                    "TrafficBrain", "airline-logos");
                System.IO.Directory.CreateDirectory(dir);
                var path = System.IO.Path.Combine(dir, key + ".png");
                if (!System.IO.File.Exists(path)
                    || new System.IO.FileInfo(path).Length != bytes.Length)
                    System.IO.File.WriteAllBytes(path, bytes);
                image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(path);
                image.EndInit();
                image.Freeze();
            }
        }
        catch
        {
            image = null; // corrupt data: generated tile instead
        }
        LogoCache[prefix] = image;
        return image;
    }

    private static readonly string[] FallbackBg =
        { "#33526B", "#5B3A6E", "#2E6E5E", "#7A4A21",
          "#6E2E3A", "#3A5E8C", "#546E2E", "#704214" };

    public static string PrefixOf(string callsign)
    {
        var letters = new string(callsign
            .TakeWhile(char.IsLetter).ToArray()).ToUpperInvariant();
        return letters.Length >= 3 ? letters[..3]
            : letters.Length > 0 ? letters : "—";
    }

    private static SolidColorBrush Brush(string hex)
    {
        var brush = new SolidColorBrush(
            (Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    /// Full display name for an operator code (Test 176 FSLTL
    /// airline buttons); the code itself when unknown.
    public static string AirlineName(string icao) =>
        Names.TryGetValue(icao.ToUpperInvariant(), out var name)
            ? name : icao.ToUpperInvariant();

    public static Border Tile(string callsign)
    {
        var prefix = PrefixOf(callsign);
        var logo = LogoFor(prefix);
        if (logo != null)
        {
            return new Border
            {
                Width = 58, Height = 58,
                Background = Brush("#FFFFFF"),
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                ToolTip = Names.TryGetValue(prefix, out var fullName)
                    ? fullName : prefix,
                Child = new Image
                {
                    Source = logo,
                    Stretch = Stretch.Uniform,
                    SnapsToDevicePixels = true
                }
            };
        }
        var brand = Known.TryGetValue(prefix, out var known)
            ? known
            : new Brand(prefix,
                FallbackBg[Math.Abs(prefix.GetHashCode())
                    % FallbackBg.Length],
                "#FFFFFF", "#FFFFFF");
        var stack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var code = ShellTheme.Label(prefix, 17, Brush(brand.Fg),
            bold: true, font: ShellTheme.Display);
        code.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(code);
        var name = ShellTheme.Label(brand.Name, 7.5,
            Brush(brand.Fg), bold: true);
        name.HorizontalAlignment = HorizontalAlignment.Center;
        name.TextAlignment = TextAlignment.Center;
        name.TextWrapping = TextWrapping.Wrap;
        stack.Children.Add(name);
        var grid = new Grid();
        grid.Children.Add(stack);
        var stripe = new Border
        {
            Height = 5, Background = Brush(brand.Accent),
            VerticalAlignment = VerticalAlignment.Bottom
        };
        grid.Children.Add(stripe);
        return new Border
        {
            Width = 58, Height = 58,
            Background = Brush(brand.Bg),
            CornerRadius = new CornerRadius(4),
            ClipToBounds = true,
            ToolTip = brand.Name,
            Child = grid
        };
    }
}

// Fixed timetable (Tests 143-144): Llegadas / Partidas side by
// side like an airport board, brand tile per flight, plus the
// stand cronograma. No ATC yet: rows come from the real fleet,
// or are marked PREVISTO from real stands.
internal sealed class ShellTimetableView
{
    private readonly StackPanel _list = new()
        { Margin = new Thickness(12, 4, 12, 12) };
    private readonly TextBlock _note = ShellTheme.Label("", 11.5,
        ShellTheme.Ink2);
    private readonly Dictionary<string, Button> _tabs = new();
    private string _tab = "board";
    private string _key = "";
    private (List<ShellBoardRow> Arrivals, List<ShellBoardRow> Departures,
        List<ShellStandRow> Stands, bool Predicted) _data =
        (new(), new(), new(), true);

    public FrameworkElement Root { get; }

    public ShellTimetableView()
    {
        var tabRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(12, 10, 12, 2)
        };
        foreach (var (id, label) in new[]
                 {
                     ("board", "LLEGADAS / PARTIDAS"),
                     ("stands", "CRONOGRAMA")
                 })
        {
            var button = ShellTheme.NewButton("S.Button", label,
                $"board.{id}");
            button.Margin = new Thickness(0, 0, 6, 0);
            button.Click += (_, _) => { _tab = id; _key = ""; Render(); };
            _tabs[id] = button;
            tabRow.Children.Add(button);
        }
        _note.Margin = new Thickness(14, 6, 14, 2);
        _note.TextWrapping = TextWrapping.Wrap;
        var dock = new DockPanel();
        DockPanel.SetDock(tabRow, Dock.Top);
        dock.Children.Add(tabRow);
        DockPanel.SetDock(_note, Dock.Top);
        dock.Children.Add(_note);
        dock.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _list
        });
        Root = ShellTheme.Isolate(dock);
    }

    public void Update(
        (List<ShellBoardRow> Arrivals, List<ShellBoardRow> Departures,
            List<ShellStandRow> Stands, bool Predicted) data)
    {
        _data = data;
        Render();
    }

    private void Render()
    {
        foreach (var (id, button) in _tabs)
            button.Tag = id == _tab ? "on" : null;
        _note.Text = _data.Predicted
            ? "Tablero previsto desde stands reales: aún no hay ATC ni planificador de vuelos."
            : "Vuelos reales de TrafficBrain. Con ATC, este tablero planificará la secuencia.";
        var key = _tab + "|" + string.Join(";",
            _data.Arrivals.Concat(_data.Departures)
                .Select(r => $"{r.Time}{r.Callsign}{r.Status}{r.Stand}")) +
            (_tab == "stands"
                ? string.Join(";", _data.Stands.Select(s =>
                    s.Stand + string.Join(",", s.Chips)))
                : "");
        if (key == _key) return;
        _key = key;
        _list.Children.Clear();
        if (_tab == "stands") RenderStands();
        else RenderBoard();
    }

    // Two columns at once, like Jon's capture: LLEGADAS left,
    // PARTIDAS right, brand tile at the right edge of each row.
    private void RenderBoard()
    {
        var grid = new Grid { MinWidth = 820 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(1) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.RowDefinitions.Add(new RowDefinition
            { Height = GridLength.Auto });
        void Header(string text, int col)
        {
            var label = ShellTheme.Label(text, 17, bold: true,
                font: ShellTheme.Display);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.Margin = new Thickness(0, 6, 0, 8);
            Grid.SetColumn(label, col);
            grid.Children.Add(label);
        }
        Header("LLEGADAS", 0);
        Header("PARTIDAS", 2);
        var divider = new Border { Background = ShellTheme.Line };
        Grid.SetColumn(divider, 1);
        Grid.SetRowSpan(divider, 1000);
        grid.Children.Add(divider);

        var rows = Math.Max(_data.Arrivals.Count,
            _data.Departures.Count);
        for (var i = 0; i < rows; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition
                { Height = GridLength.Auto });
            if (i < _data.Arrivals.Count)
                AddFlight(grid, _data.Arrivals[i], i + 1, 0, true);
            if (i < _data.Departures.Count)
                AddFlight(grid, _data.Departures[i], i + 1, 2, false);
        }
        if (rows == 0)
        {
            var empty = ShellTheme.Label(
                "Sin vuelos todavía.", 12.5, ShellTheme.Ink2);
            empty.Margin = new Thickness(12, 12, 0, 0);
            Grid.SetRow(empty, 1);
            grid.Children.Add(empty);
        }
        _list.Children.Add(grid);
    }

    private static void AddFlight(Grid board, ShellBoardRow r,
        int row, int col, bool arrival)
    {
        var grid = new Grid { Margin = new Thickness(10, 8, 10, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(62) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition
            { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition
            { Width = GridLength.Auto });
        for (var i = 0; i < 2; i++)
            grid.RowDefinitions.Add(new RowDefinition
                { Height = GridLength.Auto });
        void Place(FrameworkElement el, int gr, int gc,
            bool right = false, int span = 1)
        {
            Grid.SetRow(el, gr);
            Grid.SetColumn(el, gc);
            if (span > 1) Grid.SetRowSpan(el, span);
            if (right) el.HorizontalAlignment =
                HorizontalAlignment.Right;
            grid.Children.Add(el);
        }
        var amber = ShellTheme.Warn;
        Place(ShellTheme.Label(r.Time, 20, amber,
            font: ShellTheme.Display), 0, 0);
        var status = ShellTheme.Label(r.Status, 12.5, ShellTheme.Ok,
            bold: true);
        status.Margin = new Thickness(4, 4, 0, 0);
        status.TextWrapping = TextWrapping.Wrap;
        Place(status, 0, 1);
        Place(ShellTheme.Label(r.Type, 14, ShellTheme.Ok,
            font: ShellTheme.Display), 0, 2, right: true);
        var place = ShellTheme.Label(
            $"{(arrival ? "ORIGEN" : "DESTINO")}:\n{r.Place}",
            12.5, amber, bold: true);
        place.Margin = new Thickness(0, 2, 0, 0);
        Grid.SetColumnSpan(place, 2);
        Place(place, 1, 0);
        var callsign = ShellTheme.Label(r.Callsign, 19, bold: true,
            font: ShellTheme.Display);
        callsign.Margin = new Thickness(6, 2, 10, 0);
        Place(callsign, 1, 2, right: true);
        var tile = ShellAirlineTiles.Tile(r.Callsign);
        tile.Margin = new Thickness(2, 0, 0, 0);
        tile.VerticalAlignment = VerticalAlignment.Center;
        Place(tile, 0, 3, span: 2);

        var card = new Border
        {
            Background = ShellTheme.Raised,
            BorderBrush = ShellTheme.Line,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = grid
        };
        Grid.SetRow(card, row);
        Grid.SetColumn(card, col);
        board.Children.Add(card);
    }

    private void RenderStands()
    {
        if (_data.Stands.Count == 0)
        {
            _list.Children.Add(ShellTheme.Label(
                "Sin stands cargados todavía.", 12.5,
                ShellTheme.Ink2));
            return;
        }
        foreach (var s in _data.Stands)
        {
            var row = new DockPanel
                { Margin = new Thickness(0, 0, 0, 4) };
            var stand = new Border
            {
                Width = 92, Background = ShellTheme.Chrome,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 8, 0),
                Child = ShellTheme.Label($"Stand {s.Stand}", 12.5,
                    bold: true)
            };
            DockPanel.SetDock(stand, Dock.Left);
            row.Children.Add(stand);
            var chips = new WrapPanel();
            if (s.Chips.Count == 0)
                chips.Children.Add(ShellTheme.Label("Libre", 12,
                    ShellTheme.Ink3));
            foreach (var chip in s.Chips)
                chips.Children.Add(new Border
                {
                    Background = ShellTheme.Raised,
                    BorderBrush = ShellTheme.Line,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 6, 4),
                    Child = ShellTheme.Label(chip, 12,
                        font: ShellTheme.Display)
                });
            row.Children.Add(chips);
            _list.Children.Add(row);
        }
    }
}

// ---------------------------------------------------------- flight plan

// Test 145: XXXX -> XXXX with an arrow between the fields, every
// OFP detail below for testing. The view only raises the request
// and displays status/details it is given.
internal sealed class ShellFlightPlanView
{
    private readonly TextBlock _status = ShellTheme.Label("", 12.5,
        ShellTheme.Ink2);
    private readonly TextBlock _details = new()
    {
        FontFamily = ShellTheme.Mono, FontSize = 11.5,
        Foreground = ShellTheme.Ink, TextWrapping = TextWrapping.NoWrap
    };
    private string _shown = "";

    public FrameworkElement Root { get; }
    public event Action<string, string>? GenerateRequested;

    public ShellFlightPlanView()
    {
        TextBox IcaoBox(string id, string name)
        {
            var box = new TextBox
            {
                Style = (Style)ShellTheme.Resources["S.TextBox"],
                CharacterCasing = CharacterCasing.Upper, MaxLength = 4,
                Height = 44, FontSize = 20,
                FontFamily = ShellTheme.Display,
                TextAlignment = TextAlignment.Center,
                Padding = new Thickness(6, 8, 6, 0)
            };
            AutomationProperties.SetAutomationId(box, id);
            AutomationProperties.SetName(box, name);
            return box;
        }
        var from = IcaoBox("fp.from", "ICAO de origen");
        var to = IcaoBox("fp.to", "ICAO de destino");
        var arrow = ShellTheme.Label("→", 26, ShellTheme.Active,
            bold: true, font: ShellTheme.Display);
        arrow.Margin = new Thickness(10, 0, 10, 0);
        arrow.VerticalAlignment = VerticalAlignment.Center;

        var fields = new Grid { Margin = new Thickness(12, 12, 12, 0) };
        fields.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fields.ColumnDefinitions.Add(
            new ColumnDefinition { Width = GridLength.Auto });
        fields.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(from, 0);
        Grid.SetColumn(arrow, 1);
        Grid.SetColumn(to, 2);
        fields.Children.Add(from);
        fields.Children.Add(arrow);
        fields.Children.Add(to);

        var labels = new Grid { Margin = new Thickness(12, 4, 12, 0) };
        labels.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        labels.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(46) });
        labels.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var fromLabel = ShellTheme.Label("ORIGEN", 10.5,
            ShellTheme.Ink3, bold: true);
        fromLabel.HorizontalAlignment = HorizontalAlignment.Center;
        var toLabel = ShellTheme.Label("DESTINO", 10.5,
            ShellTheme.Ink3, bold: true);
        toLabel.HorizontalAlignment = HorizontalAlignment.Center;
        Grid.SetColumn(fromLabel, 0);
        Grid.SetColumn(toLabel, 2);
        labels.Children.Add(fromLabel);
        labels.Children.Add(toLabel);

        var swap = ShellTheme.NewButton("S.Button",
            "⇄ Invertir", "fp.swap");
        swap.Height = 34;
        swap.Margin = new Thickness(12, 10, 6, 0);
        swap.Click += (_, _) => (from.Text, to.Text) = (to.Text, from.Text);
        var generate = ShellTheme.NewButton("S.Button.Primary",
            ShellTheme.IconLabel(ShellIcons.Route, "Generar flight plan"),
            "fp.generate");
        generate.Height = 34;
        generate.Margin = new Thickness(6, 10, 12, 0);
        generate.IsEnabled = false;
        void Submit()
        {
            if (from.Text.Trim().Length > 0 && to.Text.Trim().Length > 0)
                GenerateRequested?.Invoke(from.Text, to.Text);
        }
        generate.Click += (_, _) => Submit();
        foreach (var box in new[] { from, to })
        {
            box.TextChanged += (_, _) => generate.IsEnabled =
                from.Text.Trim().Length >= 3 &&
                to.Text.Trim().Length >= 3;
            box.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                Submit();
                e.Handled = true;
            };
        }
        var actions = new Grid();
        actions.ColumnDefinitions.Add(
            new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(
            new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(swap, 0);
        Grid.SetColumn(generate, 1);
        actions.Children.Add(swap);
        actions.Children.Add(generate);

        _status.TextWrapping = TextWrapping.Wrap;
        _status.Margin = new Thickness(12, 12, 12, 8);
        var scroll = new ScrollViewer
        {
            Content = _details,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(12, 0, 12, 12),
            Padding = new Thickness(10, 8, 10, 8),
            Background = ShellTheme.Chrome
        };

        var dock = new DockPanel();
        var top = new StackPanel();
        top.Children.Add(fields);
        top.Children.Add(labels);
        top.Children.Add(actions);
        top.Children.Add(_status);
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);
        dock.Children.Add(scroll);
        Root = dock;
    }

    public void Update(string status, string details)
    {
        var key = status + "\n" + details;
        if (key == _shown) return;
        _shown = key;
        _status.Text = status;
        _details.Text = details;
    }
}
