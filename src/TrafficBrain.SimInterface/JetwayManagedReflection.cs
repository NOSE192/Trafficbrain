using System.Collections;
using System.Reflection;

namespace TrafficBrain.SimInterface;

/// Reflection surface probe + defensive parser for a possible
/// managed-wrapper RequestJetwayData.
///
/// There is no public evidence that
/// Microsoft.FlightSimulator.SimConnect.dll exposes this API
/// (report 05: zero C# usages found), and inventing a direct
/// call is exactly how Test 196 broke (CS7036 from a guessed
/// signature the stub hid). So this code never names a
/// wrapper jetway type at compile time. It asks the loaded
/// assembly what exists, logs the answer verbatim, and only
/// auto-invokes shapes whose argument semantics are
/// unambiguous from the native signature:
///
///   RequestJetwayData(string icao)
///   RequestJetwayData(string icao, int[] indexes)
///   RequestJetwayData(string icao, uint count, int[] indexes)
///   RequestJetwayData(string icao, int count, int[] indexes)
///
/// A shape with a leading enum (a guessed requestId) is
/// logged but NOT invoked: its value space could collide
/// with TrafficBrain's DataRequest ranges, and the native
/// call has no requestId at all. That case falls back to
/// the native P/Invoke transport, and the logged signature
/// is the evidence for a direct call in a later test.
///
/// The response parser likewise reads members by name with
/// spelling variants, and refuses (degrading to native) if
/// a required field is absent, instead of fabricating
/// states. Member names follow the official struct:
/// AirportIcao, ParkingIndex, Lla, Status, Door,
/// JetwayObjectId, AttachedObjectId, rgData, dwArraySize,
/// dwEntryNumber, dwOutOf.
public enum JetwayManagedCallShape
{
    None = 0,
    IcaoOnly = 1,
    IcaoAndIndexes = 2,
    IcaoCountIndexesUInt = 3,
    IcaoCountIndexesInt = 4,
    /// Found a method, but its shape is not one we may guess.
    Unsupported = 5
}

public sealed record JetwayManagedSurface(
    string AssemblyName,
    string AssemblyVersion,
    IReadOnlyList<string> Methods,
    IReadOnlyList<string> Events,
    IReadOnlyList<string> Types,
    MethodInfo? InvocableMethod,
    JetwayManagedCallShape Shape,
    EventInfo? JetwayEvent)
{
    public bool CanInvoke =>
        InvocableMethod != null && JetwayEvent != null &&
        Shape is not (JetwayManagedCallShape.None or
                      JetwayManagedCallShape.Unsupported);

    public string Describe() =>
        $"assembly={AssemblyName} {AssemblyVersion} " +
        $"methods=[{string.Join("; ", Methods)}] " +
        $"events=[{string.Join("; ", Events)}] " +
        $"types=[{string.Join("; ", Types)}] " +
        $"shape={Shape} invocable={(CanInvoke ? "SI" : "NO")}";
}

public static class JetwayManagedReflection
{
    public static JetwayManagedSurface Probe(Type simConnectType)
    {
        var assembly = simConnectType.Assembly;
        var methods = simConnectType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name.Contains(
                "Jetway", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var events = simConnectType
            .GetEvents(BindingFlags.Public | BindingFlags.Instance)
            .Where(e => e.Name.Contains(
                "Jetway", StringComparison.OrdinalIgnoreCase))
            .ToList();
        List<string> types;
        try
        {
            types = assembly.GetTypes()
                .Where(t => t.Name.Contains(
                    "JETWAY", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.FullName ?? t.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types
                .Where(t => t != null && t.Name.Contains(
                    "JETWAY", StringComparison.OrdinalIgnoreCase))
                .Select(t => t!.FullName ?? t.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
        }

        MethodInfo? invocable = null;
        var shape = JetwayManagedCallShape.None;
        foreach (var method in methods.Where(m =>
                     m.Name.Equals("RequestJetwayData",
                         StringComparison.OrdinalIgnoreCase)))
        {
            var candidate = Classify(method);
            if (candidate == JetwayManagedCallShape.Unsupported)
            {
                if (shape == JetwayManagedCallShape.None)
                    shape = JetwayManagedCallShape.Unsupported;
                continue;
            }
            invocable = method;
            shape = candidate;
            break;
        }

        var jetwayEvent =
            events.FirstOrDefault(e => e.Name.Equals(
                "OnRecvJetwayData",
                StringComparison.OrdinalIgnoreCase)) ??
            events.FirstOrDefault(e =>
                e.EventHandlerType != null &&
                e.EventHandlerType.GetMethod("Invoke") is
                    { } invoke &&
                invoke.GetParameters().Length == 2);

        return new JetwayManagedSurface(
            assembly.GetName().Name ?? "?",
            assembly.GetName().Version?.ToString() ?? "?",
            methods.Select(DescribeMethod).ToList(),
            events.Select(e =>
                $"{e.Name} : {e.EventHandlerType?.FullName}")
                .ToList(),
            types, invocable, shape, jetwayEvent);
    }

    private static string DescribeMethod(MethodInfo m) =>
        $"{m.ReturnType.Name} {m.Name}(" +
        string.Join(", ", m.GetParameters().Select(p =>
            $"{p.ParameterType.FullName} {p.Name}")) + ")";

    private static JetwayManagedCallShape Classify(MethodInfo m)
    {
        var p = m.GetParameters();
        bool IsString(int i) => p[i].ParameterType == typeof(string);
        bool IsIndexes(int i) => p[i].ParameterType == typeof(int[]);
        return p.Length switch
        {
            1 when IsString(0) =>
                JetwayManagedCallShape.IcaoOnly,
            2 when IsString(0) && IsIndexes(1) =>
                JetwayManagedCallShape.IcaoAndIndexes,
            3 when IsString(0) &&
                   p[1].ParameterType == typeof(uint) &&
                   IsIndexes(2) =>
                JetwayManagedCallShape.IcaoCountIndexesUInt,
            3 when IsString(0) &&
                   p[1].ParameterType == typeof(int) &&
                   IsIndexes(2) =>
                JetwayManagedCallShape.IcaoCountIndexesInt,
            _ => JetwayManagedCallShape.Unsupported
        };
    }

    /// Build arguments for an invocable shape. A null index
    /// list means "every jetway" (native 0/nullptr). For
    /// IcaoOnly an explicit index list cannot be honoured,
    /// so the caller must not route such a request here.
    public static object?[] BuildArguments(
        JetwayManagedCallShape shape, string icao,
        int[]? indexes)
    {
        return shape switch
        {
            JetwayManagedCallShape.IcaoOnly =>
                new object?[] { icao },
            JetwayManagedCallShape.IcaoAndIndexes =>
                new object?[] { icao, indexes },
            JetwayManagedCallShape.IcaoCountIndexesUInt =>
                new object?[]
                {
                    icao, (uint)(indexes?.Length ?? 0), indexes
                },
            JetwayManagedCallShape.IcaoCountIndexesInt =>
                new object?[]
                {
                    icao, indexes?.Length ?? 0, indexes
                },
            _ => throw new InvalidOperationException(
                $"shape {shape} is not invocable")
        };
    }

    /// Parse one managed response object (one page). Returns
    /// false with a member dump in <paramref name="error"/>
    /// when the shape is not recognisable; the caller then
    /// degrades to the native transport for the session.
    public static bool TryParseResponse(
        object data, DateTime receivedUtc,
        out List<JetwayPhysicalState> states,
        out uint entryNumber, out uint outOf,
        out string error)
    {
        states = new List<JetwayPhysicalState>();
        entryNumber = 0;
        outOf = 1;
        error = "";
        var type = data.GetType();
        entryNumber = ReadUInt(data, "dwEntryNumber",
            "EntryNumber") ?? 0;
        outOf = ReadUInt(data, "dwOutOf", "OutOf") ?? 1;
        if (outOf == 0) outOf = 1;

        var array = ReadMember(data,
            "rgData", "Data", "Jetways", "Entries", "rgJetwayData");
        if (array is not IEnumerable enumerable || array is string)
        {
            error = $"sin array de jetways en {type.FullName}; " +
                    $"miembros=[{MemberNames(type)}]";
            return false;
        }
        foreach (var item in enumerable)
        {
            if (item == null) continue;
            if (!TryParseEntry(item, receivedUtc,
                    out var state, out error))
            {
                states.Clear();
                return false;
            }
            states.Add(state!);
        }
        return true;
    }

    private static bool TryParseEntry(
        object item, DateTime receivedUtc,
        out JetwayPhysicalState? state, out string error)
    {
        state = null;
        error = "";
        var icao = ReadMember(item, "AirportIcao", "Icao",
            "AirportICAO") as string;
        var parkingIndex = ReadInt(item, "ParkingIndex");
        var status = ReadInt(item, "Status");
        var jetwayId = ReadUInt(item,
            "JetwayObjectId", "JetwayObjectID");
        var attachedId = ReadUInt(item,
            "AttachedObjectId", "AttachedObjectID");
        if (parkingIndex == null || status == null ||
            jetwayId == null || attachedId == null)
        {
            error = "entrada sin ParkingIndex/Status/" +
                    "JetwayObjectId/AttachedObjectId en " +
                    $"{item.GetType().FullName}; miembros=" +
                    $"[{MemberNames(item.GetType())}]";
            return false;
        }
        double lat = 0, lon = 0, alt = 0;
        var lla = ReadMember(item, "Lla", "LLA", "LatLonAlt");
        if (lla != null)
        {
            lat = ReadDouble(lla, "Latitude", "Lat") ?? 0;
            lon = ReadDouble(lla, "Longitude", "Lon") ?? 0;
            alt = ReadDouble(lla, "Altitude", "Alt") ?? 0;
        }
        else
        {
            lat = ReadDouble(item, "Latitude", "Lat") ?? 0;
            lon = ReadDouble(item, "Longitude", "Lon") ?? 0;
            alt = ReadDouble(item, "Altitude", "Alt") ?? 0;
        }
        float pitch = 0, bank = 0, heading = 0;
        var pbh = ReadMember(item, "Pbh", "PBH");
        if (pbh != null)
        {
            pitch = (float)(ReadDouble(pbh, "Pitch") ?? 0);
            bank = (float)(ReadDouble(pbh, "Bank") ?? 0);
            heading = (float)(ReadDouble(pbh, "Heading") ?? 0);
        }
        state = new JetwayPhysicalState(
            (icao ?? "").Trim(), parkingIndex.Value,
            status.Value,
            ReadInt(item, "Door") ?? -1,
            jetwayId.Value, attachedId.Value,
            lat, lon, alt, pitch, bank, heading, receivedUtc);
        return true;
    }

    private static string MemberNames(Type type) =>
        string.Join(", ",
            type.GetFields().Select(f => f.Name)
                .Concat(type.GetProperties()
                    .Select(p => p.Name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.Ordinal));

    private static object? ReadMember(
        object target, params string[] names)
    {
        var type = target.GetType();
        foreach (var name in names)
        {
            var field = type.GetField(name,
                BindingFlags.Public | BindingFlags.Instance |
                BindingFlags.IgnoreCase);
            if (field != null) return field.GetValue(target);
            var property = type.GetProperty(name,
                BindingFlags.Public | BindingFlags.Instance |
                BindingFlags.IgnoreCase);
            if (property is { CanRead: true } &&
                property.GetIndexParameters().Length == 0)
                return property.GetValue(target);
        }
        return null;
    }

    private static int? ReadInt(object target, params string[] names)
    {
        var value = ReadMember(target, names);
        return value == null ? null : Convert.ToInt32(value);
    }

    private static uint? ReadUInt(
        object target, params string[] names)
    {
        var value = ReadMember(target, names);
        return value == null ? null : Convert.ToUInt32(value);
    }

    private static double? ReadDouble(
        object target, params string[] names)
    {
        var value = ReadMember(target, names);
        return value == null ? null : Convert.ToDouble(value);
    }
}
