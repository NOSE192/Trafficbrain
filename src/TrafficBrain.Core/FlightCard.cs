using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TrafficBrain.SimInterface;

namespace TrafficBrain.Core;

// Flight detail card (Test 149): FlightAware-style floating card
// shown when an aircraft is clicked on the map (or picked in the
// traffic list). Content follows the live flight: state, route,
// stand, progress along the plan and the turnaround checklist.
internal sealed record ShellFlightCard(
    string Callsign, string Model, string TypeCode,
    // Test 171: registration + squawk from the reserved
    // identity, visible next to the airline logo/callsign.
    string Registration, int Squawk,
    string Status, bool StatusOk,
    string From, string To, string Stand,
    string Departure, string Arrival,
    double Progress01, double FlownKm, double RemainingKm,
    string Elapsed, string Total, string Remaining,
    TurnaroundStatus? Turnaround);

internal sealed class ShellFlightCardView
{
    public Border Root { get; }
    private readonly StackPanel _body = new() { Width = 380 };
    public event Action? CloseRequested;

    public ShellFlightCardView()
    {
        var scroll = new ScrollViewer
        {
            Content = _body,
            VerticalScrollBarVisibility =
                ScrollBarVisibility.Auto,
            MaxHeight = 640
        };
        Root = new Border
        {
            Background = ShellTheme.Panel,
            BorderBrush = ShellTheme.Line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(16),
            Margin = new Thickness(12),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed,
            Child = scroll
        };
    }

    public void Hide() => Root.Visibility = Visibility.Collapsed;

    public void Update(ShellFlightCard c)
    {
        Root.Visibility = Visibility.Visible;
        _body.Children.Clear();

        // Header: airline tile + callsign/model + close
        var header = new DockPanel();
        var tile = ShellAirlineTiles.Tile(c.Callsign);
        tile.Width = 58; tile.Height = 58;
        tile.Margin = new Thickness(0, 0, 12, 0);
        DockPanel.SetDock(tile, Dock.Left);
        header.Children.Add(tile);
        var close = ShellTheme.NewButton("S.Tool",
            ShellTheme.Icon(ShellIcons.Close, 15, ShellTheme.Ink2),
            "flightcard.close", "Cerrar");
        close.Click += (_, _) => CloseRequested?.Invoke();
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var titles = new StackPanel();
        titles.Children.Add(ShellTheme.Label(
            $"{c.Callsign}", 21, bold: true,
            font: ShellTheme.Display));
        titles.Children.Add(ShellTheme.Label(
            $"{c.Model} · {c.TypeCode}", 12, ShellTheme.Ink2));
        if (c.Registration.Length > 0)
            titles.Children.Add(ShellTheme.Label(
                $"Matrícula {c.Registration} · " +
                $"squawk {c.Squawk:0000}", 12, ShellTheme.Ink2));
        header.Children.Add(titles);
        _body.Children.Add(header);

        var status = ShellTheme.Label(c.Status, 14,
            c.StatusOk ? ShellTheme.Ok : ShellTheme.Active,
            bold: true);
        status.Margin = new Thickness(0, 10, 0, 2);
        _body.Children.Add(status);

        // Origin -> destination
        var route = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        route.ColumnDefinitions.Add(new ColumnDefinition());
        route.ColumnDefinitions.Add(new ColumnDefinition());
        var from = new StackPanel();
        from.Children.Add(ShellTheme.Label(c.From, 24, bold: true,
            font: ShellTheme.Display));
        from.Children.Add(ShellTheme.Label(
            $"Salida {c.Departure} · Stand {c.Stand}", 11.5,
            ShellTheme.Ink2));
        route.Children.Add(from);
        var to = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var toCode = ShellTheme.Label(c.To, 24, bold: true,
            font: ShellTheme.Display);
        toCode.HorizontalAlignment = HorizontalAlignment.Right;
        to.Children.Add(toCode);
        var arr = ShellTheme.Label($"Llegada {c.Arrival}", 11.5,
            ShellTheme.Ink2);
        arr.HorizontalAlignment = HorizontalAlignment.Right;
        to.Children.Add(arr);
        Grid.SetColumn(to, 1);
        route.Children.Add(to);
        _body.Children.Add(route);

        // Progress bar with the aircraft at its fraction
        var bar = new Grid { Margin = new Thickness(0, 14, 0, 4),
            Height = 22 };
        var done = Math.Clamp(c.Progress01, 0.001, 0.999);
        bar.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(done, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition
            { Width = new GridLength(1 - done, GridUnitType.Star) });
        var track = new Border
        {
            Height = 3, Background = ShellTheme.Line,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumnSpan(track, 2);
        bar.Children.Add(track);
        var flown = new Border
        {
            Height = 3, Background = ShellTheme.Ok,
            VerticalAlignment = VerticalAlignment.Center
        };
        bar.Children.Add(flown);
        var plane = ShellTheme.Icon(ShellIcons.PlaneSolid, 20,
            ShellTheme.Ok, filled: true);
        plane.HorizontalAlignment = HorizontalAlignment.Right;
        plane.VerticalAlignment = VerticalAlignment.Center;
        plane.Margin = new Thickness(0, 0, -10, 0);
        bar.Children.Add(plane);
        _body.Children.Add(bar);

        var times = new Grid();
        times.ColumnDefinitions.Add(new ColumnDefinition());
        times.ColumnDefinitions.Add(new ColumnDefinition());
        times.ColumnDefinitions.Add(new ColumnDefinition());
        var left = ShellTheme.Label(
            $"{c.Elapsed} transcurrido\n{c.FlownKm:F0} km recorridos",
            11, ShellTheme.Ink2);
        times.Children.Add(left);
        var mid = ShellTheme.Label(
            $"{c.Total} tiempo total", 11, ShellTheme.Ink2);
        mid.HorizontalAlignment = HorizontalAlignment.Center;
        mid.TextAlignment = TextAlignment.Center;
        Grid.SetColumn(mid, 1);
        times.Children.Add(mid);
        var right = ShellTheme.Label(
            $"{c.Remaining} restante\n{c.RemainingKm:F0} km por recorrer",
            11, ShellTheme.Ink2);
        right.HorizontalAlignment = HorizontalAlignment.Right;
        right.TextAlignment = TextAlignment.Right;
        Grid.SetColumn(right, 2);
        times.Children.Add(right);
        _body.Children.Add(times);

        // Turnaround checklist
        var title = ShellTheme.Label("Servicios en tierra", 14,
            bold: true);
        title.Margin = new Thickness(0, 16, 0, 6);
        _body.Children.Add(title);
        if (c.Turnaround == null)
        {
            _body.Children.Add(ShellTheme.Label(
                "Sin escala activa (en vuelo o fuera de stand).",
                12, ShellTheme.Ink2));
            return;
        }
        // Test 158 (Jon): no percentages. A service takes as
        // long as it takes in the sim and is only marked done
        // when its vehicle/people have physically left.
        var note = ShellTheme.Label(
            "Cada servicio dura lo que dure en el sim; " +
            "hecho = vehículo fuera.", 11.5, ShellTheme.Ink2);
        note.Margin = new Thickness(0, 0, 0, 8);
        _body.Children.Add(note);
        foreach (var s in c.Turnaround.Services)
        {
            var mark = s.State switch
            {
                GroundServiceState.Done => "✓",
                GroundServiceState.InProgress => "⟳",
                _ => "○"
            };
            var row = new DockPanel
            {
                Margin = new Thickness(0, 3, 0, 3)
            };
            var icon = ShellTheme.Label(mark, 14,
                s.State == GroundServiceState.Done
                    ? ShellTheme.Ok
                    : s.State == GroundServiceState.InProgress
                        ? ShellTheme.Active : ShellTheme.Ink3,
                bold: true);
            icon.Width = 24;
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            var pctText = ShellTheme.Label(
                s.State == GroundServiceState.InProgress
                    ? "En curso"
                    : s.State == GroundServiceState.Done
                        ? "Completado" : "Pendiente",
                11.5, ShellTheme.Ink2);
            DockPanel.SetDock(pctText, Dock.Right);
            row.Children.Add(pctText);
            var texts = new StackPanel();
            texts.Children.Add(ShellTheme.Label(s.Name, 13,
                bold: true));
            texts.Children.Add(ShellTheme.Label(s.Detail, 11,
                ShellTheme.Ink2));
            row.Children.Add(texts);
            _body.Children.Add(row);
        }
    }
}
