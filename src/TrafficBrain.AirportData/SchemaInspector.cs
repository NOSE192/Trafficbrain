using Microsoft.Data.Sqlite;

namespace TrafficBrain.AirportData;

public class SchemaInspector
{
    public static void PrintSchema(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();

        // Get all tables
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name;";
        using var reader = cmd.ExecuteReader();
        
        var tables = new List<string>();
        while (reader.Read())
        {
            tables.Add(reader.GetString(0));
        }
        reader.Close();

        Console.WriteLine($"Found {tables.Count} tables:\n");

        foreach (var table in tables)
        {
            Console.WriteLine($"TABLE: {table}");
            
            // Get columns
            cmd.CommandText = $"PRAGMA table_info({table});";
            using var colReader = cmd.ExecuteReader();
            while (colReader.Read())
            {
                var colName = colReader.GetString(1);
                var colType = colReader.GetString(2);
                var notNull = colReader.GetInt32(3) == 1;
                Console.WriteLine($"  - {colName} ({colType}){(notNull ? " NOT NULL" : "")}");
            }
            Console.WriteLine();
        }
    }
}
