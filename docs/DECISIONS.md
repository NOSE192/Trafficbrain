# Architectural Decision Records

## ADR-001: .NET 8 Instead of .NET 10
**Date**: 2024-12-13  
**Status**: Accepted

### Context
JoinFS uses .NET 10 (net10.0-windows) for FS2024 builds.

### Decision
TrafficBrain uses **.NET 8** (net8.0-windows).

### Rationale
- .NET 10 is preview/RC as of Dec 2024
- .NET 8 is LTS (Long Term Support) until Nov 2026
- MSFS 2024 SimConnect SDK is compatible with .NET 8
- Stability over bleeding edge for production use

### Consequences
- Must verify SimConnect DLL compatibility (tested in H0)
- May need to upgrade to .NET 10 later if SDK requires it

---

## ADR-002: Single SimConnect Thread
**Date**: 2024-12-13  
**Status**: Accepted

### Context
SimConnect API is not thread-safe. Calling from multiple threads causes crashes.

### Decision
All SimConnect calls happen on **single dedicated thread** with message pump.

### Rationale
- JoinFS pattern: proven stable in production
- Message pump (`ReceiveMessage()`) blocks until data arrives
- Avoids COM marshalling issues
- Simplifies debugging (all SimConnect logs on one thread)

### Consequences
- Commands from other threads must queue to SimConnect thread
- Async/await patterns need careful coordination
- Thread must stay alive for entire app lifetime

---

## ADR-003: No AI Flight Plans
**Date**: 2024-12-13  
**Status**: Accepted

### Context
SimConnect offers AI flight plan system (`AICreateSimulatedObject` with waypoints).

### Decision
**Never use AI flight plans**. Use kinematic control only.

### Rationale
- JoinFS explicitly avoids AI plans due to:
  - Aircraft disappear unexpectedly
  - Block/freeze at waypoints
  - Unpredictable despawns
- Kinematic control (write position/velocity per frame) is predictable

### Consequences
- Must write position/attitude/velocity every frame (~30 Hz)
- More CPU overhead per aircraft
- Full control over flight path

---

## ADR-004: Serilog File Logging
**Date**: 2024-12-13  
**Status**: Accepted

### Context
Need structured logging for debugging without console window.

### Decision
Use **Serilog** with file sink, rolling daily, 7-day retention.

### Rationale
- Structured logging (not string concatenation)
- Automatic file rotation
- Performance: async writes, buffered
- No dependency on external services

### Consequences
- Log files in `logs/` directory
- User must check logs for errors (no popups)
- May add UI log viewer in future (H11)

---

## ADR-005: Configuration via JSON
**Date**: 2024-12-13  
**Status**: Accepted

### Context
Need editable thresholds (radii, timeouts, rates) without recompile.

### Decision
All configuration in `appsettings.json` with strong typing via `IConfiguration`.

### Rationale
- Easy for users to edit without code
- Clear separation of code and data
- .NET built-in support

### Consequences
- Must validate config on startup
- Invalid config → fail fast with clear error
- Schema documentation needed (future H11)

---

## ADR-006: Pure Functions for State Propagation
**Date**: 2024-12-13  
**Status**: Accepted (future H6)

### Context
Virtual layer must propagate aircraft state without sim.

### Decision
World state is **pure function**: `estado(vuelo, tUTC) -> (posición, velocidad, fase)`.

### Rationale
- Testable without SimConnect
- Deterministic (same input = same output)
- Reproducible with seed
- Parallelizable

### Consequences
- No mutable global state in world simulator
- Side effects (spawn/despawn) handled by separate manager
- xUnit tests run offline

---

## ADR-007: MIT License with Attribution
**Date**: 2024-12-13  
**Status**: Accepted

### Context
Reusing patterns from JoinFS (MIT license).

### Decision
TrafficBrain is **MIT licensed**. JoinFS attribution in `THIRD_PARTY_NOTICES`.

### Rationale
- MIT allows commercial and private use
- Must preserve JoinFS copyright notice
- Transparent about code origins

### Consequences
- Cannot use GPL code (conflicts with MIT)
- Must document all third-party code sources
- Users can modify/redistribute freely

---

## ADR-008: Window Handle for SimConnect Messages
**Date**: 2024-12-13  
**Status**: Revised (2024-12-13)

### Context
SimConnect constructor requires window handle (HWND) for Windows messages.

### Original Decision
Use `IntPtr.Zero` (message-only mode) initially.

### Revision
Use **real HWND from WPF window** via `WindowInteropHelper`.

### Rationale
- Initial test showed connection retry loop with `IntPtr.Zero`
- SimConnect sends `WM_USER_SIMCONNECT` messages to HWND
- Zero handle means messages go nowhere → `OnRecvOpen` never fires
- WPF window provides valid HWND after `SourceInitialized` event

### Implementation
```csharp
window.SourceInitialized += (s, e) =>
{
    var hwnd = new WindowInteropHelper(window).EnsureHandle();
    simClient.SetWindowHandle(hwnd);
    simClient.Start();
};
```

### Consequences
- SimConnect must start AFTER window creation (SourceInitialized event)
- Requires Windows message pump (`PeekMessage`/`DispatchMessage`) on SimConnect thread
- Connection now establishes reliably

---

## ADR-009: 30 Hz Update Rate for Materialized Aircraft
**Date**: 2024-12-13  
**Status**: Accepted (future H1)

### Context
How often to write position/velocity to SimConnect?

### Decision
**30 Hz** (every ~33 ms) for materialized aircraft.

### Rationale
- JoinFS uses 20-30 Hz minimum for smooth movement
- Higher rate = smoother but more CPU
- 30 Hz matches typical flight sim physics tick
- 100 aircraft * 30 Hz = 3000 updates/sec (manageable)

### Consequences
- Tick budget: 33 ms per frame for all updates
- Must batch `SetDataOnSimObject` calls
- If frame time exceeds budget → reduce aircraft count

---

## ADR-010: SQLite for Airport Data (Little Navmap)
**Date**: 2024-12-13  
**Status**: Accepted (future H3)

### Context
Need runway, taxiway, parking data for airports.

### Decision
Read **Little Navmap** SQLite database (user must generate).

### Rationale
- Little Navmap already parses MSFS scenery
- Free tool, widely used in sim community
- SQLite = fast read-only queries
- No need to parse BGL files ourselves

### Consequences
- User must run Little Navmap and generate DB
- Must verify schema compatibility with MSFS 2024
- Document DB location in README

---

**Next Decision**: H1 aircraft spawning method (after SDK verification)
