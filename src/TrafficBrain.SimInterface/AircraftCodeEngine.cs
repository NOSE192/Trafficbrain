namespace TrafficBrain.SimInterface;

/// One aircraft identity: every code a flight carries, generated
/// together so callsign, registration and squawk never disagree.
public sealed record AircraftIdentity(
    string IcaoType, string IataType,
    string AirlineIcao, string AirlineIata, string AirlineName,
    string RadioCallsign, string FlightNumber,
    string Callsign, string Registration, int Squawk)
{
    public string Summary =>
        $"{Callsign} ({AirlineName} {FlightNumber}) {IcaoType}/{IataType} " +
        $"reg {Registration} squawk {Squawk:0000}";
}

/// Engine that creates aircraft codes (Test 169): ICAO/IATA type,
/// airline ICAO/IATA + radio callsign, flight number, registration
/// by country prefix and a unique squawk. A registry guarantees no
/// two live aircraft share callsign, registration or squawk --
/// the old TBR{count+1} duplicated after delete-plus-spawn.
/// Release on delete/reset returns the codes to the pool.
public sealed class AircraftCodeEngine
{
    private readonly object _sync = new();
    private readonly HashSet<string> _callsigns = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _registrations = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<int> _squawks = new();
    private readonly Random _random;
    // Test 171: rotation cursor for generic profiles, so the
    // fleet flies under real airline prefixes (logo in the
    // timetable/flight card, matching GSX livery) instead of
    // every aircraft being TBR with the logo board vanishing
    // as soon as a real flight spawned.
    private int _rotation;

    public AircraftCodeEngine(int? seed = null) =>
        _random = seed.HasValue ? new Random(seed.Value) : new Random();

    public int LiveCount { get { lock (_sync) return _callsigns.Count; } }

    /// Reserve a full identity for a type profile. Airline comes
    /// from the profile when it names a real carrier. Generic
    /// profiles (the whole fleet today: A320Neo "Generic")
    /// rotate through real carriers from the table below
    /// (Test 171) so callsign prefix, timetable logo and GSX
    /// ground-service livery agree. The sim aircraft title is
    /// a fixed candidate list in AircraftManager and does not
    /// depend on this airline, so spawn/livery title cannot
    /// break; the model itself stays the generic A20N title
    /// until fleet wiring assigns real liveries.
    public AircraftIdentity Reserve(AircraftTypeProfile type)
    {
        lock (_sync)
        {
            var airline = AirlineFor(type, _rotation++);
            string callsign, flight;
            do
            {
                flight = FlightNumber();
                callsign = airline.Icao + flight;
            } while (!_callsigns.Add(callsign));

            string registration;
            do registration = RegistrationFor(airline.Country);
            while (!_registrations.Add(registration));

            int squawk;
            do squawk = Squawk();
            while (!_squawks.Add(squawk));

            return new AircraftIdentity(
                type.IcaoType, IataTypeFor(type.IcaoType),
                airline.Icao, airline.Iata, airline.Name,
                airline.Radio, flight, callsign, registration, squawk);
        }
    }

    public void Release(AircraftIdentity? identity)
    {
        if (identity == null) return;
        lock (_sync)
        {
            _callsigns.Remove(identity.Callsign);
            _registrations.Remove(identity.Registration);
            _squawks.Remove(identity.Squawk);
        }
    }

    public void ReleaseAll()
    {
        lock (_sync)
        {
            _callsigns.Clear(); _registrations.Clear(); _squawks.Clear();
        }
    }

    // Flight numbers: 1-4 digits, no leading zero, occasional
    // letter suffix like real alphanumeric callsigns (avoiding
    // similar-sounding duplicates is ATC's job later).
    private string FlightNumber()
    {
        var n = _random.Next(1, 10000);
        var suffix = _random.NextDouble() < 0.12
            ? ((char)('A' + _random.Next(26))).ToString() : "";
        return n + suffix;
    }

    // Squawk: 4 octal digits, never reserved codes
    // (7500 hijack, 7600 radio fail, 7700 emergency, 7000 VFR,
    // 2000 IFR entry, 1200 VFR US, 0000/7777 military
    // intercept, 7400 lost-link UAS).
    private int Squawk()
    {
        while (true)
        {
            var code = _random.Next(0, 8) * 1000 + _random.Next(0, 8) * 100
                     + _random.Next(0, 8) * 10 + _random.Next(0, 8);
            if (code is not (7500 or 7600 or 7700 or 7000 or 2000
                    or 1200 or 0000 or 7777 or 7400))
                return code;
        }
    }

    private string RegistrationFor(string country)
    {
        string Letters(int n) => new(Enumerable.Range(0, n)
            .Select(_ => (char)('A' + _random.Next(26))).ToArray());
        string Digits(int n) => new(Enumerable.Range(0, n)
            .Select(_ => (char)('0' + _random.Next(10))).ToArray());
        return country switch
        {
            "ES" => "EC-" + Letters(3),
            "GB" => "G-" + Letters(4),
            "DE" => "D-A" + Letters(3),
            "FR" => "F-" + Letters(4),
            "NL" => "PH-" + Letters(3),
            "IE" => "EI-" + Letters(3),
            "IT" => "I-" + Letters(4),
            "PT" => "CS-T" + Letters(2),
            "CH" => "HB-" + Letters(3),
            "AT" => "OE-" + Letters(3),
            "BE" => "OO-" + Letters(3),
            "DK" => "OY-" + Letters(3),
            "NO" => "LN-" + Letters(3),
            "SE" => "SE-" + Letters(3),
            "LU" => "LX-" + Letters(3),
            "FI" => "OH-" + Letters(3),
            "PL" => "SP-" + Letters(3),
            "TR" => "TC-J" + Letters(2),
            "AE" => "A6-" + Letters(3),
            "QA" => "A7-" + Letters(3),
            "US" => "N" + Digits(3) + Letters(2),
            "CA" => "C-F" + Letters(3),
            "BR" => "PR-" + Letters(3),
            "JP" => "JA" + Digits(4),
            "CN" => "B-" + Digits(4),
            "AU" => "VH-" + Letters(3),
            "IN" => "VT-" + Letters(3),
            _ => "EC-" + Letters(3),
        };
    }

    /// ICAO type -> IATA type for the common fleet; unknown types
    /// keep their ICAO code (never invent a wrong IATA code).
    public static string IataTypeFor(string icao) => icao.ToUpperInvariant() switch
    {
        "A20N" => "32N", "A21N" => "32Q", "A319" => "319",
        "A320" => "320", "A321" => "321", "A318" => "318",
        "A332" => "332", "A333" => "333", "A339" => "339",
        "A343" => "343", "A346" => "346", "A359" => "359",
        "A35K" => "351", "A388" => "388", "BCS1" => "221",
        "BCS3" => "223", "B737" => "737", "B738" => "738",
        "B739" => "739", "B38M" => "7M8", "B39M" => "7M9",
        "B744" => "744", "B748" => "748", "B752" => "752",
        "B763" => "763", "B772" => "772", "B773" => "773",
        "B77W" => "77W", "B788" => "788", "B789" => "789",
        "B78X" => "781", "E170" => "E70", "E190" => "E90",
        "E195" => "E95", "E290" => "290", "E295" => "295",
        "CRJ7" => "CR7", "CRJ9" => "CR9", "CRJX" => "CRK",
        "AT45" => "AT5", "AT72" => "AT7", "AT76" => "AT7",
        "DH8D" => "DH4", "MD83" => "M83", "B748F" => "74Y",
        "B77L" => "77L", "A306F" => "ABY",
        var other => other,
    };

    private sealed record Airline(string Icao, string Iata,
        string Name, string Radio, string Country);

    private static readonly Dictionary<string, Airline> Airlines =
        new(StringComparer.OrdinalIgnoreCase)
    {
        ["IBE"] = new("IBE", "IB", "Iberia", "IBERIA", "ES"),
        ["VLG"] = new("VLG", "VY", "Vueling", "VUELING", "ES"),
        ["AEA"] = new("AEA", "UX", "Air Europa", "EUROPA", "ES"),
        ["RYR"] = new("RYR", "FR", "Ryanair", "RYANAIR", "IE"),
        ["EZY"] = new("EZY", "U2", "easyJet", "EASY", "GB"),
        ["BAW"] = new("BAW", "BA", "British Airways", "SPEEDBIRD", "GB"),
        ["DLH"] = new("DLH", "LH", "Lufthansa", "LUFTHANSA", "DE"),
        ["AFR"] = new("AFR", "AF", "Air France", "AIRFRANS", "FR"),
        ["KLM"] = new("KLM", "KL", "KLM", "KLM", "NL"),
        ["SWR"] = new("SWR", "LX", "Swiss", "SWISS", "CH"),
        ["AUA"] = new("AUA", "OS", "Austrian", "AUSTRIAN", "AT"),
        ["BEL"] = new("BEL", "SN", "Brussels Airlines", "BEE-LINE", "BE"),
        ["TAP"] = new("TAP", "TP", "TAP Air Portugal", "AIR PORTUGAL", "PT"),
        ["ITY"] = new("ITY", "AZ", "ITA Airways", "ITARROW", "IT"),
        ["SAS"] = new("SAS", "SK", "SAS", "SCANDINAVIAN", "SE"),
        ["FIN"] = new("FIN", "AY", "Finnair", "FINNAIR", "FI"),
        ["LOT"] = new("LOT", "LO", "LOT Polish", "POLLOT", "PL"),
        ["THY"] = new("THY", "TK", "Turkish Airlines", "TURKISH", "TR"),
        ["UAE"] = new("UAE", "EK", "Emirates", "EMIRATES", "AE"),
        ["QTR"] = new("QTR", "QR", "Qatar Airways", "QATARI", "QA"),
        ["AAL"] = new("AAL", "AA", "American", "AMERICAN", "US"),
        ["DAL"] = new("DAL", "DL", "Delta", "DELTA", "US"),
        ["UAL"] = new("UAL", "UA", "United", "UNITED", "US"),
        ["ACA"] = new("ACA", "AC", "Air Canada", "AIR CANADA", "CA"),
        ["UPS"] = new("UPS", "5X", "UPS", "UPS", "US"),
        ["FDX"] = new("FDX", "FX", "FedEx", "FEDEX", "US"),
        ["GTI"] = new("GTI", "5Y", "Atlas Air", "GIANT", "US"),
        ["CLX"] = new("CLX", "CV", "Cargolux", "CARGOLUX", "LU"),
    };

    // Rotation pools for generic profiles (Test 171). Airbus
    // narrowbody types rotate through A320-family operators in
    // the table; other passenger types through every passenger
    // carrier; freighters through the cargo carriers. TBR is
    // gone from live identities: it hid every real logo.
    private static readonly string[] AirbusNarrowRotation =
    {
        "IBE", "VLG", "AEA", "EZY", "BAW", "DLH", "AFR", "SWR",
        "AUA", "BEL", "TAP", "ITY", "SAS", "FIN", "LOT", "THY",
        "ACA"
    };
    private static readonly string[] PassengerRotation =
    {
        "IBE", "VLG", "AEA", "RYR", "EZY", "BAW", "DLH", "AFR",
        "KLM", "SWR", "AUA", "BEL", "TAP", "ITY", "SAS", "FIN",
        "LOT", "THY", "UAE", "QTR", "AAL", "DAL", "UAL", "ACA"
    };
    private static readonly string[] CargoRotation =
    {
        "UPS", "FDX", "GTI", "CLX"
    };

    private static Airline AirlineFor(AircraftTypeProfile type,
        int rotation)
    {
        var requested = type.Airline?.Trim().ToUpperInvariant() ?? "";
        if (Airlines.TryGetValue(requested, out var named))
            return named;
        // Test 176: an explicitly chosen FSLTL airline outside
        // the 28-carrier table keeps its own ICAO prefix (logo,
        // callsign and livery agree) instead of rotating into a
        // different carrier. Name/radio fall back to the code
        // until the full 114-airline table is wired here.
        if (requested.Length == 3 && requested != "ZZZ")
            return new Airline(requested, "--", requested,
                requested, "");
        var narrowAirbus = type.IcaoType.ToUpperInvariant() is
            "A318" or "A319" or "A320" or "A321" or "A20N" or
            "A21N";
        var pool = type.Role == AircraftRole.CargoAirliner
            ? CargoRotation
            : narrowAirbus
                ? AirbusNarrowRotation
                : PassengerRotation;
        return Airlines[pool[Math.Abs(rotation) % pool.Length]];
    }
}
