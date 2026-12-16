using Microsoft.Data.Sqlite;

var dbPath = @"C:\Users\User\AppData\Roaming\ABarthel\little_navmap_db\little_navmap_msfs24.sqlite";
using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
conn.Open();

// Check LEBL airport
var cmd = conn.CreateCommand();
cmd.CommandText = "SELECT ident, name, num_parking_gate, num_parking_ga_ramp, num_taxi_path, num_runways, longest_runway_length FROM airport WHERE ident = 'LEBL';";
using (var reader = cmd.ExecuteReader())
{
    if (reader.Read())
    {
        Console.WriteLine($"Airport: {reader.GetString(0)} - {reader.GetString(1)}");
        Console.WriteLine($"Gates: {reader.GetInt32(2)}, GA Ramps: {reader.GetInt32(3)}");
        Console.WriteLine($"Taxi paths: {reader.GetInt32(4)}, Runways: {reader.GetInt32(5)}");
        Console.WriteLine($"Longest runway: {reader.GetInt32(6)}m\n");
    }
    else
    {
        Console.WriteLine("LEBL not found\n");
    }
}

// Check taxi paths count
cmd.CommandText = "SELECT COUNT(*) FROM taxi_path WHERE airport_id = (SELECT airport_id FROM airport WHERE ident = 'LEBL');";
var taxiCount = (long)cmd.ExecuteScalar()!;
Console.WriteLine($"LEBL has {taxiCount} taxi path edges in database\n");

// Check parking count
cmd.CommandText = "SELECT COUNT(*), type FROM parking WHERE airport_id = (SELECT airport_id FROM airport WHERE ident = 'LEBL') GROUP BY type;";
using (var parkingReader = cmd.ExecuteReader())
{
    Console.WriteLine("Parking breakdown:");
    while (parkingReader.Read())
    {
        Console.WriteLine($"  {parkingReader.GetString(1)}: {parkingReader.GetInt64(0)}");
    }
}
