# TrafficBrain Architecture

## Overview
TrafficBrain is a local AI traffic injector for MSFS 2024 with two-layer LOD system:
- **Virtual layer**: lightweight flight state, deterministic propagation
- **Materialized layer**: SimConnect AI objects with kinematic control

## Core Principles
1. **No AI flight plans** — kinematic control only (position/velocity per frame)
2. **Single SimConnect thread** — all SimConnect calls from dedicated thread
3. **Pure functions** — world state propagation testable without sim
4. **Local only** — no ADS-B, no network, no cloud services

---

## Project Structure

```
TrafficBrain/
├── src/
│   ├── TrafficBrain.Core/              # Main app, DI, config, UI
│   ├── TrafficBrain.SimInterface/      # SimConnect wrapper (single thread)
│   ├── TrafficBrain.WorldSimulator/    # Virtual layer (future H6)
│   ├── TrafficBrain.MaterializationManager/  # Spawn/despawn logic (future H7)
│   ├── TrafficBrain.AirportData/       # Little Navmap SQLite reader (future H3)
│   ├── TrafficBrain.Fleet/             # Aircraft registry, rotation (future H9)
│   ├── TrafficBrain.Agents/            # State machines per aircraft (future H4)
│   └── TrafficBrain.ModelCatalog/      # FSLTL/AIG model matching (future H2)
├── tests/
│   └── TrafficBrain.Tests/             # xUnit tests for pure logic
└── docs/
    ├── ARCHITECTURE.md                 # This file
    ├── DECISIONS.md                    # ADRs
    ├── RISKS.md                        # Known issues & mitigations
    └── REFERENCE_JOINFS.md             # JoinFS study findings
```

---

## Threading Model

### SimConnect Thread (Dedicated)
- **Responsibility**: All SimConnect API calls
- **Pattern**: Message pump with `ReceiveMessage()` blocking call
- **Rate**: ~60 Hz poll, 30 Hz update writes
- **Communication**: Events from thread to main app

### Simulation Thread (Future H6)
- **Responsibility**: Virtual world propagation
- **Pattern**: Fixed timestep loop (independent of SimConnect)
- **Rate**: 1-10 Hz (configurable)
- **Communication**: Shared state with materialization manager

### UI Thread (WPF)
- **Responsibility**: Map rendering, user input
- **Pattern**: WPF dispatcher
- **Communication**: Read-only snapshots from simulation state

**Rule**: No cross-thread SimConnect calls. Queue commands to SimConnect thread if needed.

---

## Data Flow (H0 State)

```
MSFS 2024
    ↓ SimConnect messages
SimConnectClient (dedicated thread)
    ↓ UserPositionReceived event
Program.cs (main/UI thread)
    ↓ Log output
Serilog → logs/trafficbrain-YYYY-MM-DD.log
```

---

## Configuration

### appsettings.json
- **SimConnect**: app name, update rate, reconnect delay
- **Logging**: file path, rolling interval, retention
- **Simulation**: LOD radii, max aircraft count

**Rule**: All thresholds and constants in config, never hardcoded.

---

## Dependency Injection

### H0 Services
- `IConfiguration` (appsettings.json)
- `ILogger<T>` (Serilog)
- `SimConnectClient` (singleton, manages own thread)

### Future Services (H1+)
- `IAircraftSpawner` → spawn/despawn AI objects
- `IKinematicController` → write position/velocity per frame
- `IModelCatalog` → resolve ICAO type + airline → SimConnect title
- `IWorldSimulator` → virtual layer propagation
- `IMaterializationManager` → spawn/despawn decisions

---

## Testing Strategy

### Unit Tests (xUnit)
- Pure functions: `estado(vuelo, t) -> posición`
- Pathfinding algorithms
- Fallback chains (model matching)
- Conflict resolution (runway/taxi)

### Integration Tests (Manual H1+)
- Spawn aircraft in sim
- Verify smooth movement (visual check)
- Confirm orphan cleanup on shutdown

### No Mocking SimConnect
- SimConnect calls stay in `SimInterface` project
- Logic projects have **zero SimConnect dependency**
- Tests run without sim installed

---

## Performance Targets

| Metric | Target | Measured |
|--------|--------|----------|
| Tick time (SimConnect thread) | < 33 ms | TBD H1 |
| Virtual propagation (1000 flights) | < 100 ms | TBD H6 |
| Materialized objects | 100 simultaneous | TBD H7 |
| Memory per virtual flight | < 1 KB | TBD H6 |
| Memory per materialized flight | < 10 KB | TBD H7 |

---

## External Dependencies

### Runtime
- **.NET 8** (not .NET 10 like JoinFS — stay stable)
- **MSFS 2024 SimConnect SDK**: `C:\MSFS 2024 SDK\SimConnect SDK\`
- **Little Navmap DB**: User must generate (future H3)

### NuGet Packages
- `Microsoft.Extensions.*` (DI, config, logging)
- `Serilog` + `Serilog.Sinks.File`
- `System.Data.SQLite` (future H3)
- `xUnit` + `FluentAssertions` (tests)

### Code References
- **JoinFS** (MIT): SimConnect patterns, ground placement algorithm
- See `THIRD_PARTY_NOTICES` for attribution

---

## Next Milestone: H1

**Goal**: Spawn one aircraft, move smoothly, verify cleanup.

**Additions**:
- `IAircraftSpawner` interface + implementation
- `AICreateNonATCAircraft` call with error handling
- Kinematic update loop (position + velocity per frame)
- Track object IDs for cleanup
- Test: spawn 1 NM from user, circle for 60s, despawn

**Success Criteria**:
- No visible jitter
- Wheels on ground (not floating/sinking)
- Object removed on app shutdown
- Tick time < 50 ms @ 30 Hz

---

**Updated**: 2024-12-13 (H0 completion)
