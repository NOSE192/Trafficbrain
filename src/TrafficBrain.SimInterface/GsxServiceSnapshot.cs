namespace TrafficBrain.SimInterface;

/// <summary>
/// Test 173 (from ChatGPT's real files on Jon's PC): read-only
/// snapshot of the public GSX Pro L: variables documented for
/// passenger, cargo and ground-service synchronisation. These
/// LVars belong to SIMCONNECT_OBJECT_ID_USER (Jon's aircraft);
/// TrafficBrain never writes them and never uses them as a proxy
/// for its own AI aircraft, whose turnaround stays visible with
/// its own people/vehicles (Jon's rules).
/// </summary>
public sealed record GsxServiceSnapshot(
    int PassengerTarget,
    int BoardingCurrent,
    int DeboardingCurrent,
    int BoardingTotal,
    int DeboardingTotal,
    int DeboardingState,
    int CateringState,
    int RefuelingState,
    int BoardingState,
    int DepartureState,
    int DeicingState,
    bool BoardingCargoActive,
    bool DeboardingCargoActive,
    double BoardingCargoPercent,
    double DeboardingCargoPercent,
    DateTime ReceivedUtc)
{
    public int StateFor(string key) => key.ToUpperInvariant() switch
    {
        "DEBOARDING" => DeboardingState,
        "CATERING" => CateringState,
        "REFUELING" => RefuelingState,
        "BOARDING" => BoardingState,
        "DEPARTURE" => DepartureState,
        "DEICING" => DeicingState,
        _ => 0
    };
}
