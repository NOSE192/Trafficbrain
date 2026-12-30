using System.Buffers.Binary;
using System.Text;
using TrafficBrain.SimInterface;
using Xunit;

namespace TrafficBrain.Tests;

/// Fase 2 frente c: synthetic-wire tests for
/// RequestJetwayData. No simulator, no wrapper surface:
/// the parser must accept exactly the deduced layout
/// (28-byte list header + 160-byte entries, dwID 31) and
/// reject everything else, and the ParkingIndex mapping
/// must be validated from positions, never assumed.
public class JetwayDataTests
{
    private static byte[] Page(
        uint dwId = 31, uint entry = 0, uint outOf = 1,
        params (string Icao, int Parking, int Status,
            uint JetwayId, uint AttachedId,
            double Lat, double Lon)[] entries)
    {
        var bytes = new byte[28 + entries.Length * 160];
        void U32(int offset, uint value) =>
            BinaryPrimitives.WriteUInt32LittleEndian(
                bytes.AsSpan(offset), value);
        void I32(int offset, int value) =>
            BinaryPrimitives.WriteInt32LittleEndian(
                bytes.AsSpan(offset), value);
        void F64(int offset, double value) =>
            BinaryPrimitives.WriteInt64LittleEndian(
                bytes.AsSpan(offset),
                BitConverter.DoubleToInt64Bits(value));
        U32(0, (uint)bytes.Length);
        U32(4, 1);
        U32(8, dwId);
        U32(12, 0);
        U32(16, (uint)entries.Length);
        U32(20, entry);
        U32(24, outOf);
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var o = 28 + i * 160;
            Encoding.ASCII.GetBytes(e.Icao)
                .CopyTo(bytes.AsSpan(o));
            I32(o + 8, e.Parking);
            F64(o + 12, e.Lat);
            F64(o + 20, e.Lon);
            F64(o + 28, 15);
            I32(o + 48, e.Status);
            I32(o + 52, 0);
            U32(o + 152, e.JetwayId);
            U32(o + 156, e.AttachedId);
        }
        return bytes;
    }

    [Fact]
    public void Parser_AcceptsDeducedLayout_AndFullyAttached()
    {
        var bytes = Page(entries: new[]
        {
            ("LEBL", 164, 7, 9001u, 4242u, 41.297, 2.078),
            ("LEBL", 165, 0, 9002u, 0u, 41.298, 2.079)
        });
        Assert.True(JetwayDataWire.TryParsePage(
            bytes, DateTime.UtcNow, out var header,
            out var states, out var error), error);
        Assert.Equal(31u, header!.DwId);
        Assert.Equal(2, states.Count);
        Assert.Equal(JetwayPhysicalStatus.FullyAttached,
            states[0].Status);
        Assert.True(states[0].IsFullyAttachedTo(4242));
        Assert.False(states[0].IsFullyAttachedTo(9999));
        Assert.True(states[1].IsRest);
    }

    [Fact]
    public void Parser_RejectsControllersListId32()
    {
        // Debugger D-07: 32 is CONTROLLERS_LIST, not jetway.
        var bytes = Page(dwId: 32, entries: new[]
        {
            ("LEBL", 1, 0, 1u, 0u, 41.0, 2.0)
        });
        Assert.False(JetwayDataWire.TryParsePage(
            bytes, DateTime.UtcNow, out _, out _, out _));
    }

    [Fact]
    public void Parser_RejectsWrongStride_InsteadOfGuessing()
    {
        var bytes = Page(entries: new[]
        {
            ("LEBL", 1, 0, 1u, 0u, 41.0, 2.0)
        }).Concat(new byte[12]).ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes, (uint)bytes.Length);
        Assert.False(JetwayDataWire.TryParsePage(
            bytes, DateTime.UtcNow, out _, out _,
            out var error));
        Assert.Contains("stride", error);
    }

    [Fact]
    public void Parser_UnknownStatusStaysUnknown()
    {
        var bytes = Page(entries: new[]
        {
            ("LEBL", 1, 99, 1u, 0u, 41.0, 2.0)
        });
        Assert.True(JetwayDataWire.TryParsePage(
            bytes, DateTime.UtcNow, out _, out var states,
            out _));
        Assert.Equal(JetwayPhysicalStatus.Unknown,
            states[0].Status);
        Assert.False(states[0].IsFullyAttachedTo(1));
    }

    [Fact]
    public void ExceptionParser_ReadsJetwayData38()
    {
        var bytes = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(0), 24);
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(12), 38);
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(16), 777);
        BinaryPrimitives.WriteUInt32LittleEndian(
            bytes.AsSpan(20), 99);
        Assert.True(JetwayDataWire.TryParseException(
            bytes, out var exception, out var sendId,
            out var index, out _));
        Assert.Equal(38u, exception);
        Assert.Equal(777u, sendId);
        Assert.Equal(99u, index);
    }

    private static JetwayPhysicalState State(
        int parkingIndex, double lat, double lon) =>
        new("LEBL", parkingIndex, 0, 0, 1, 0,
            lat, lon, 0, 0, 0, 0, DateTime.UtcNow);

    [Fact]
    public void Mapping_OrdinalHypothesisValidated()
    {
        // Parkings 164/165 are gates 258/260, ~90 m apart;
        // jetways sit ~20 m from their stand centres.
        var parkings = new[]
        {
            new JetwayParkingCandidate(
                164, 10, 0, 258, 41.2970, 2.0780),
            new JetwayParkingCandidate(
                165, 10, 0, 260, 41.2978, 2.0780),
            new JetwayParkingCandidate(
                166, 10, 0, 262, 41.2986, 2.0780)
        };
        var states = new[]
        {
            State(164, 41.29718, 2.0780),
            State(165, 41.29798, 2.0780),
            State(166, 41.29878, 2.0780)
        };
        var report = JetwayParkingIndexValidator.Validate(
            "LEBL", states, parkings);
        Assert.Equal(
            JetwayParkingIndexHypothesis.OrdinalFacilityIndex,
            report.Hypothesis);
        Assert.True(report.OrdinalValidated);
        Assert.Equal(165,
            report.LearnedParkingIndexToFacilityIndex[165]);
    }

    [Fact]
    public void Mapping_GateNumberNotEnoughForIndividual()
    {
        var parkings = new[]
        {
            new JetwayParkingCandidate(
                164, 10, 0, 258, 41.2970, 2.0780),
            new JetwayParkingCandidate(
                165, 10, 0, 260, 41.2978, 2.0780)
        };
        var states = new[]
        {
            State(258, 41.29718, 2.0780),
            State(260, 41.29798, 2.0780)
        };
        var report = JetwayParkingIndexValidator.Validate(
            "LEBL", states, parkings);
        Assert.Equal(JetwayParkingIndexHypothesis.GateNumber,
            report.Hypothesis);
        Assert.False(report.OrdinalValidated);
    }

    [Fact]
    public void Mapping_AmbiguousSharedStandExcluded()
    {
        // Two stands 10 m apart, jetway between them: the
        // entry must not count for or against a hypothesis.
        var parkings = new[]
        {
            new JetwayParkingCandidate(
                10, 10, 0, 100, 41.29700, 2.0780),
            new JetwayParkingCandidate(
                11, 10, 0, 101, 41.29709, 2.0780)
        };
        var states = new[] { State(10, 41.297045, 2.0780) };
        var report = JetwayParkingIndexValidator.Validate(
            "LEBL", states, parkings);
        Assert.Equal(1, report.AmbiguousEntries);
        Assert.Equal(0, report.ClearEntries);
        Assert.False(report.LearnedMapComplete);
    }

    // Fake managed-wrapper shapes for the reflection probe.
    private sealed class FakeWrapperWithJetway
    {
        public event EventHandler<FakeRecv>? OnRecvJetwayData;
        public void RequestJetwayData(
            string icao, uint count, int[]? indexes) =>
            OnRecvJetwayData?.Invoke(this, new FakeRecv());
    }

    private sealed class FakeWrapperEnumShape
    {
        public event EventHandler<FakeRecv>? OnRecvJetwayData;
        public void RequestJetwayData(
            int requestId, string icao) =>
            OnRecvJetwayData?.Invoke(this, new FakeRecv());
    }

    private sealed class FakeRecv
    {
        public uint dwArraySize = 1;
        public uint dwEntryNumber;
        public uint dwOutOf = 1;
        public FakeEntry[] rgData = { new() };
    }

    private sealed class FakeEntry
    {
        public string AirportIcao = "LEBL";
        public int ParkingIndex = 165;
        public FakeLla Lla = new();
        public int Status = 7;
        public int Door;
        public uint JetwayObjectId = 9002;
        public uint AttachedObjectId = 4242;
    }

    private sealed class FakeLla
    {
        public double Latitude = 41.298;
        public double Longitude = 2.079;
        public double Altitude = 15;
    }

    [Fact]
    public void Probe_InvocableShapeAndParse()
    {
        var surface = JetwayManagedReflection.Probe(
            typeof(FakeWrapperWithJetway));
        Assert.True(surface.CanInvoke, surface.Describe());
        Assert.Equal(
            JetwayManagedCallShape.IcaoCountIndexesUInt,
            surface.Shape);
        Assert.True(JetwayManagedReflection.TryParseResponse(
            new FakeRecv(), DateTime.UtcNow, out var states,
            out _, out _, out var error), error);
        Assert.Single(states);
        Assert.True(states[0].IsFullyAttachedTo(4242));
    }

    [Fact]
    public void Probe_EnumShapeLoggedNotInvoked()
    {
        var surface = JetwayManagedReflection.Probe(
            typeof(FakeWrapperEnumShape));
        Assert.False(surface.CanInvoke);
        Assert.Equal(JetwayManagedCallShape.Unsupported,
            surface.Shape);
    }

    [Fact]
    public void Snapshot_StaleNeverVerdicts()
    {
        var old = new JetwayPhysicalState(
            "LEBL", 165, 7, 0, 9002, 4242,
            41.298, 2.079, 0, 0, 0, 0,
            DateTime.UtcNow.AddMinutes(-5));
        var snapshot = new JetwayDataSnapshot(
            "LEBL", new[] { old }, old.ReceivedUtc,
            JetwayDataTransport.NativePInvoke, "test");
        Assert.Null(snapshot.FullyAttachedTo(
            4242, TimeSpan.FromSeconds(3)));
    }
}
