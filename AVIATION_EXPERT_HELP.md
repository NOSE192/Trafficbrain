# TrafficBrain H4 - Aviation Systems & SimConnect Expert Help Request

## Project Overview
**TrafficBrain** is an AI traffic system for MSFS 2024 that spawns, controls, and manages AI aircraft performing realistic ground and flight operations. Currently implementing **H4 Phase Testing** - three independent test phases (TAXI, TAKEOFF, LANDING) with real-time minimap visualization.

## Current Status
- ✅ SimConnect integration working (spawns aircraft, receives position updates)
- ✅ Airport data loaded from Little Navmap DB (3913 taxi nodes, 4339 edges, 227 parkings for LEBL)
- ✅ Basic state machine (13 states: NotSpawned→Parked→TaxiOut→Takeoff→Climb→etc)
- ✅ WPF minimap with zoom, real-time aircraft marker
- ✅ Three phase buttons (TAXI, TAKEOFF, LANDING) + Stop/Reset controls
- ⚠️ **ISSUES**: Vibration, taxiway following, spawn positions, map tracking

## Critical Problems (Need Expert Help)

### 1. TAXI Phase - Aircraft Goes Straight, Doesn't Follow Taxiways
**Current behavior:**
- Aircraft spawns at random taxiway node
- Creates fake path with 4 interpolated waypoints (spawn → 33% → 50% → 75% → runway)
- Aircraft moves in straight line toward each waypoint
- **Problem**: Ignores actual taxiway geometry, cuts across apron/grass

**What we need:**
- Aircraft should follow **actual taxiway edges** from taxi graph
- Smooth curve following (not jerky waypoint-to-waypoint)
- Working A* pathfinding between spawn node and runway node
- Handle disconnected graph sections (LEBL graph is fragmented)

**Current pathfinding attempt:**
```csharp
// In Program.cs TAXI handler - creates fake path
var fakePath = new List<TaxiNode>
{
    new TaxiNode { NodeId = "mid1", Latitude = ..., Longitude = ... },
    new TaxiNode { NodeId = "mid2", Latitude = ..., Longitude = ... },
    new TaxiNode { NodeId = "mid3", Latitude = ..., Longitude = ... },
    runwayNode
};
_aircraftManager.SetTaxiPath(fakePath);
```

**Real pathfinding code exists** but was disabled due to failures:
- `TaxiPathfinder.cs` has A* implementation with closedSet
- Finds path between two nodes using `_taxiNodes` dictionary and `_taxiEdges` list
- **Failed because**: LEBL graph has disconnected sections (parkings not connected to runways)

**Node types in LEBL:**
- `HSND` - Hold Short Node
- `IHSND` - ?
- `N` - Normal taxiway node
- `P` - Parking node
- **No "RUNWAY" type** - had to find runway by distance

### 2. Aircraft Vibration / Jittering
**Current behavior:**
- Aircraft shakes/vibrates significantly during taxi and flight
- Worse than previous versions
- Using model: `Asobo_Generic_Airliner_SmallEngine`

**Update rate:**
- SimConnect: 30 Hz (`UpdateRateHz: 30` in appsettings.json)
- Kinematic timer: 50ms (20 Hz)
- Position updates via `SimConnect.SetDataOnSimObject()` with `SIMCONNECT_DATA_SET_FLAG.DEFAULT`

**Likely causes:**
- No position smoothing/interpolation
- Direct SimConnect position updates without velocity consideration
- Aircraft physics fighting with our position commands

**Current position update code:**
```csharp
// In AircraftManager.cs - SendPositionToSim()
var data = new AircraftPositionData
{
    Latitude = _currentLat,
    Longitude = _currentLon,
    Altitude = _currentAlt,
    Pitch = _currentPitch,
    Bank = _currentBank,
    Heading = _currentHeading
};
sc.SetDataOnSimObject(PositionDataId, objectId, SIMCONNECT_DATA_SET_FLAG.DEFAULT, data);
```

### 3. TAKEOFF Phase - Spawns in Middle of Runway
**Current behavior:**
- Spawns at hardcoded positions (e.g., 41.2881, 2.0729 for LEBL 07L)
- These are **runway thresholds** but aircraft appears in middle/side of runway
- Should spawn **aligned at threshold start**, not center

**Current spawn code:**
```csharp
var runways = new[]
{
    new { Lat = 41.2881, Lon = 2.0729, Hdg = 70.0 },   // LEBL 07L
    new { Lat = 41.2971, Lon = 2.0784, Hdg = 70.0 },   // LEBL 07R
    new { Lat = 41.2914, Lon = 2.1086, Hdg = 250.0 }   // LEBL 25L
};
_aircraftManager.SpawnAtParking(rwy.Lat, rwy.Lon, rwy.Hdg);
```

**Problem**: Coordinates may be runway centerline or displaced from actual threshold start position.

### 4. Map Marker Doesn't Update in TAKEOFF/LANDING
**Current behavior:**
- In TAXI phase: aircraft marker moves on map (slowly but visible)
- In TAKEOFF/LANDING: marker appears static, doesn't move
- Aircraft **is** moving in sim (can see it flying)
- Need to manually zoom out / search for aircraft

**Root cause**: 
- Either position updates not received from SimConnect
- Or map not centered on aircraft (stays at spawn position)
- Need **auto-follow mode** where map tracks aircraft automatically

**Current map update:**
```csharp
// In kinematic timer tick
var pos = _aircraftManager?.GetCurrentPosition();
if (pos.HasValue)
{
    coordText.Text = $"Pos: {pos.Value.Lat:F6}°, {pos.Value.Lon:F6}°";
    UpdateAircraftMarker(pos.Value.Lat, pos.Value.Lon);  // Updates marker position
    // ⚠️ Map center NOT updated - stays at spawn location
}
```

## Architecture Details

### Key Files
```
TrafficBrain.sln
├── src/
│   ├── TrafficBrain.Core/
│   │   ├── Program.cs                 # WPF UI + phase handlers (650 lines)
│   │   └── appsettings.json           # Configuration
│   ├── TrafficBrain.SimInterface/
│   │   ├── SimConnectClient.cs        # Dedicated thread, message pump
│   │   └── AircraftManager.cs         # State machine, kinematics (600+ lines)
│   └── TrafficBrain.AirportData/
│       ├── AirportDataRepository.cs   # Little Navmap DB queries
│       ├── TaxiGraphBuilder.cs        # Builds graph from edges
│       └── TaxiPathfinder.cs          # A* pathfinding
└── tests/
    └── TrafficBrain.AirportData.Tests/
        └── TaxiPathfinderTests.cs     # 9 passing A* tests
```

### State Machine Flow
```
NotSpawned → Parked (spawn) → TaxiOut (taxi path) → Takeoff (runway roll) → 
Climb → Cruise → Downwind → Base → Final → Landing → Rollout → TaxiIn → Complete
```

### Current Movement Implementation
**TaxiOut state** (`AircraftManager.cs:UpdateTaxiOut()`):
```csharp
private void UpdateTaxiOut(double dt)
{
    if (_taxiPath == null || _currentWaypointIndex >= _taxiPath.Count)
    {
        _state = AircraftState.Takeoff;  // End of path
        return;
    }
    
    var waypoint = _taxiPath[_currentWaypointIndex];
    var dist = Distance(_currentLat, _currentLon, waypoint.Latitude, waypoint.Longitude);
    
    if (dist < WAYPOINT_REACHED_METERS)  // 10 meters
    {
        _currentWaypointIndex++;
        // Move to next waypoint
    }
    
    var bearing = Bearing(_currentLat, _currentLon, waypoint.Latitude, waypoint.Longitude);
    MoveToward(waypoint.Latitude, waypoint.Longitude, bearing, TAXI_SPEED_KTS, dt, onGround: true);
}

private void MoveToward(double targetLat, double targetLon, double bearing, double speedKts, double dt, bool onGround)
{
    var distMeters = speedKts * 0.514444 * dt;  // knots to m/s
    
    var dLat = (distMeters / 111320.0) * Math.Cos(bearing * Math.PI / 180.0);
    var dLon = (distMeters / (111320.0 * Math.Cos(_currentLat * Math.PI / 180.0))) * Math.Sin(bearing * Math.PI / 180.0);
    
    _currentLat += dLat;
    _currentLon += dLon;
    
    // Smooth heading turn
    var headingDiff = (bearing - _currentHeading + 360) % 360;
    if (headingDiff > 180) headingDiff -= 360;
    _currentHeading += headingDiff * Math.Min(1.0, dt * 2.0);  // 2 deg/sec turn rate
}
```

### Taxi Graph Data Structure
**From Little Navmap SQLite DB:**
```csharp
public sealed class TaxiNode
{
    public required string NodeId { get; init; }     // "LEBL_2.0789_41.2913"
    public required double Latitude { get; init; }
    public required double Longitude { get; init; }
    public string? NodeType { get; init; }           // "N", "P", "HSND", etc.
}

public sealed class TaxiEdge
{
    public required string FromNodeId { get; init; }
    public required string ToNodeId { get; init; }
    public required string EdgeType { get; init; }   // "TAXI", "RUNWAY", etc.
    public bool IsBidirectional { get; init; }
}
```

**LEBL graph:**
- 3913 nodes
- 4339 edges
- 227 parkings
- **Problem**: Graph is fragmented (parking areas disconnected from runway areas)

### A* Pathfinding Implementation
**TaxiPathfinder.cs:**
```csharp
public List<string>? FindPath(Dictionary<string, TaxiNode> nodes, List<TaxiEdge> edges, 
                               string startNodeId, string endNodeId)
{
    var openSet = new HashSet<string> { startNodeId };
    var closedSet = new HashSet<string>();
    var cameFrom = new Dictionary<string, string>();
    var gScore = new Dictionary<string, double> { [startNodeId] = 0 };
    var fScore = new Dictionary<string, double> { [startNodeId] = Heuristic(...) };
    
    while (openSet.Count > 0)
    {
        var current = openSet.OrderBy(n => fScore.GetValueOrDefault(n, double.MaxValue)).First();
        
        if (current == endNodeId)
        {
            return ReconstructPath(cameFrom, current);  // Success
        }
        
        openSet.Remove(current);
        closedSet.Add(current);
        
        foreach (var neighbor in GetNeighbors(current, edges))
        {
            if (closedSet.Contains(neighbor)) continue;
            
            var tentativeGScore = gScore[current] + Distance(current, neighbor);
            
            if (!gScore.ContainsKey(neighbor) || tentativeGScore < gScore[neighbor])
            {
                cameFrom[neighbor] = current;
                gScore[neighbor] = tentativeGScore;
                fScore[neighbor] = tentativeGScore + Heuristic(neighbor, endNodeId);
                
                if (!openSet.Contains(neighbor))
                    openSet.Add(neighbor);
            }
        }
    }
    
    return null;  // No path found
}
```

**Tests pass** for simple connected graphs, but fail on LEBL because spawn/runway nodes are in disconnected components.

## What We Need from Expert

### Primary Goals
1. **Make TAXI follow real taxiways**
   - Use actual A* path through taxi graph
   - Handle disconnected graphs (find nearest connected node or bridge gaps)
   - Smooth curve following (not jerky waypoint hopping)
   - Alternative: If pathfinding impossible, create better waypoint interpolation along visible taxiway lines

2. **Eliminate vibration**
   - Implement position smoothing/interpolation
   - Use SimConnect velocity/acceleration if needed
   - Reduce jitter to acceptable level for visual quality

3. **Fix spawn positions**
   - TAKEOFF: Spawn at exact runway threshold start, properly aligned
   - Verify coordinates are correct threshold positions (not centerline/displaced)

4. **Auto-follow on map**
   - Map should track aircraft automatically during all phases
   - Option: Keep map centered on aircraft OR move marker into view when it goes off-screen

### Secondary Improvements (if time permits)
- Better runway detection (find actual runway nodes/edges in graph instead of "furthest node")
- Bezier curves or splines for smooth taxi path
- Banking/pitch smoothing during turns
- Configurable taxi speed, turn rate

## Technical Constraints
- **Cannot modify SimConnect threading** - dedicated thread with message pump is required by MSFS SDK
- **Must use Little Navmap DB** - that's our source of airport data (don't hardcode)
- **C# / .NET 8 / WPF** - existing codebase architecture
- **Keep state machine pattern** - other phases (Climb, Downwind, etc.) will use same pattern
- **Performance**: Target 100+ AI aircraft eventually, so algorithms should scale

## Expected Deliverables
1. **Fixed Program.cs** with working TAXI/TAKEOFF/LANDING phases
2. **Updated AircraftManager.cs** with smooth movement and reduced vibration
3. **Enhanced TaxiPathfinder.cs** (if pathfinding approach) OR alternative waypoint generation
4. **Updated map tracking** in Program.cs
5. **Brief explanation** of changes made and why

## How to Test
1. Build: `dotnet build TrafficBrain.sln -c Debug`
2. Run: `C:\Users\User\Music\MAFA\src\TrafficBrain.Core\bin\Debug\net8.0-windows\TrafficBrain.Core.exe`
3. MSFS 2024 must be running with aircraft loaded at LEBL
4. Click TAXI/TAKEOFF/LANDING buttons
5. Observe:
   - TAXI: Does aircraft follow visible taxiway lines?
   - Vibration: Is aircraft smooth or shaking?
   - TAKEOFF: Does it spawn at runway start and takeoff cleanly?
   - Map: Does marker stay in view and track aircraft?

## Logs Location
`C:\Users\User\Music\MAFA\src\TrafficBrain.Core\bin\Debug\net8.0-windows\logs\trafficbrain-YYYYMMDD-HHMMSS.log`

## Additional Context
- User is frustrated with current quality ("vibra muchisimo", "no sigue taxiways")
- This is testing phase for future full-scale system (all MSFS 2024 airports + OSM integration + GSX-style UI)
- If pathfinding is too complex due to graph issues, acceptable to use simplified approach (better interpolation, visual taxiway snapping) as long as it **looks realistic**
- Key metric: **Visual quality** - should look like aircraft is actually taxiing on pavement, not cutting across grass

## Questions for Expert
1. Is A* on disconnected graph salvageable? (find nearest connected component, use Dijkstra to bridge?)
2. Should we use SimConnect's AI waypoint system instead of direct position updates?
3. Best practice for position smoothing - client-side interpolation or SimConnect flags?
4. Runway threshold coordinates - how to verify/correct them? (MSFS SDK has runway data?)

---

**Priority**: HIGH - this blocks further development. User wants either working solution or decision to pivot approach.

**Budget**: This is core functionality - quality over speed. Take time to do it right.

Thank you for your expertise! 🛩️
