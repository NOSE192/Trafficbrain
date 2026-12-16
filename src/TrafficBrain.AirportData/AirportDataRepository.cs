using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace TrafficBrain.AirportData;

/// <summary>
/// Repository for reading airport data from Little Navmap SQLite database.
///
/// Changes versus the previous version: null-safe column readers (several
/// columns are nullable in the scenery DB and GetInt32/GetDouble on a NULL
/// throws), a proper connection-string builder so DB paths with spaces or
/// semicolons cannot break the connection string, and runway logging so the
/// values Program.cs derives spawn points from are visible in the log.
/// </summary>
public sealed class AirportDataRepository
{
    private readonly string _connectionString;
    private readonly ILogger<AirportDataRepository> _logger;

    public AirportDataRepository(string dbPath, ILogger<AirportDataRepository> logger)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        _logger = logger;
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    public Airport? GetAirport(string ident)
    {
        using var conn = OpenConnection();

        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT airport_id, ident, icao, name, num_parking_gate, num_parking_ga_ramp,
                   num_taxi_path, num_runways, longest_runway_length, lonx, laty, altitude
            FROM airport
            WHERE ident = @ident OR icao = @ident;";
        cmd.Parameters.AddWithValue("@ident", ident);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;

        return new Airport
        {
            AirportId = GetInt(reader, 0),
            Ident = GetString(reader, 1) ?? ident,
            Icao = GetString(reader, 2),
            Name = GetString(reader, 3),
            NumParkingGate = GetInt(reader, 4),
            NumParkingGaRamp = GetInt(reader, 5),
            NumTaxiPath = GetInt(reader, 6),
            NumRunways = GetInt(reader, 7),
            LongestRunwayLength = GetInt(reader, 8),
            Longitude = GetDouble(reader, 9),
            Latitude = GetDouble(reader, 10),
            Altitude = GetInt(reader, 11)
        };
    }

    public List<Runway> GetRunways(int airportId)
    {
        using var conn = OpenConnection();

        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT runway_id, airport_id, surface, length, width, heading,
                   primary_lonx, primary_laty, secondary_lonx, secondary_laty
            FROM runway
            WHERE airport_id = @airportId;";
        cmd.Parameters.AddWithValue("@airportId", airportId);

        var runways = new List<Runway>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            runways.Add(new Runway
            {
                RunwayId = GetInt(reader, 0),
                AirportId = GetInt(reader, 1),
                Surface = GetString(reader, 2) ?? "UNKNOWN",
                Length = GetDouble(reader, 3),
                Width = GetDouble(reader, 4),
                Heading = GetDouble(reader, 5),
                PrimaryLongitude = GetDouble(reader, 6),
                PrimaryLatitude = GetDouble(reader, 7),
                SecondaryLongitude = GetDouble(reader, 8),
                SecondaryLatitude = GetDouble(reader, 9)
            });
        }

        foreach (var runway in runways)
        {
            var endDistance = PreparedTaxiGraph.DistanceMeters(
                runway.PrimaryLatitude, runway.PrimaryLongitude,
                runway.SecondaryLatitude, runway.SecondaryLongitude);
            _logger.LogInformation(
                "Runway {RunwayId}: length {Length:F0} m, heading {Heading:F1}, " +
                "primary ({PrimaryLat:F6}, {PrimaryLon:F6}), " +
                "secondary ({SecondaryLat:F6}, {SecondaryLon:F6}), " +
                "end-to-end distance {EndDistance:F0} m",
                runway.RunwayId, runway.Length, runway.Heading,
                runway.PrimaryLatitude, runway.PrimaryLongitude,
                runway.SecondaryLatitude, runway.SecondaryLongitude,
                endDistance);
        }

        return runways;
    }

    public List<Parking> GetParkings(int airportId)
    {
        using var conn = OpenConnection();

        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT parking_id, airport_id, type, name, number, suffix, airline_codes,
                   radius, heading, has_jetway, lonx, laty
            FROM parking
            WHERE airport_id = @airportId;";
        cmd.Parameters.AddWithValue("@airportId", airportId);

        var parkings = new List<Parking>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            parkings.Add(new Parking
            {
                ParkingId = GetInt(reader, 0),
                AirportId = GetInt(reader, 1),
                Type = GetString(reader, 2) ?? string.Empty,
                Name = GetString(reader, 3),
                Number = GetInt(reader, 4),
                Suffix = GetString(reader, 5),
                AirlineCodes = GetString(reader, 6),
                Radius = reader.IsDBNull(7) ? null : reader.GetDouble(7),
                Heading = GetDouble(reader, 8),
                HasJetway = GetInt(reader, 9) == 1,
                Longitude = GetDouble(reader, 10),
                Latitude = GetDouble(reader, 11)
            });
        }

        return parkings;
    }

    public List<TaxiPathEdge> GetTaxiPaths(int airportId)
    {
        using var conn = OpenConnection();

        var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT taxi_path_id, airport_id, type, surface, width, name,
                   start_type, start_lonx, start_laty, end_type, end_lonx, end_laty
            FROM taxi_path
            WHERE airport_id = @airportId;";
        cmd.Parameters.AddWithValue("@airportId", airportId);

        var paths = new List<TaxiPathEdge>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            paths.Add(new TaxiPathEdge
            {
                TaxiPathId = GetInt(reader, 0),
                AirportId = GetInt(reader, 1),
                Type = GetString(reader, 2) ?? "TAXI",
                Surface = GetString(reader, 3),
                Width = GetDouble(reader, 4),
                Name = GetString(reader, 5),
                StartType = GetString(reader, 6),
                StartLongitude = GetDouble(reader, 7),
                StartLatitude = GetDouble(reader, 8),
                EndType = GetString(reader, 9),
                EndLongitude = GetDouble(reader, 10),
                EndLatitude = GetDouble(reader, 11)
            });
        }

        _logger.LogInformation("Loaded {Count} taxi path edges for airport ID {AirportId}",
                               paths.Count, airportId);
        return paths;
    }

    private static int GetInt(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetValue(ordinal));

    private static double GetDouble(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? 0 : Convert.ToDouble(reader.GetValue(ordinal));

    private static string? GetString(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
