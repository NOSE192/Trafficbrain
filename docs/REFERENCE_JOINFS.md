# JoinFS Reference Study — Key Findings for TrafficBrain

**Source**: [github.com/tuduce/JoinFS](https://github.com/tuduce/JoinFS) (MIT License)  
**Version studied**: Main branch (December 2024)  
**Relevant files**: `Sim.AircraftUpdate.cs`, `GroundPlacement.cs`, `Matching/CfgSpecExtractor.cs`, `HeightAdjustmentStore.cs`

---

## 1. Object Creation & Injection

### Method
```csharp
simConnect.AICreateNonATCAircraft(
    containerTitle,  // model title from aircraft.cfg
    tailNumber,      // callsign/registration
    initPos,         // SIMCONNECT_DATA_INITPOSITION struct
    requestID
);
```

- **Object IDs** returned via `OnRecvAssignedObjectId` event
- **All SimConnect calls** must happen on **single dedicated thread** (not UI, not thread pool)
- Thread uses message pump: `simConnect.ReceiveMessage()` in loop

### FS2024 Specifics
- Uses **.NET 10** (`net10.0-windows` target framework)
- SimConnect DLL from: `libs\FS2024\Microsoft.FlightSimulator.SimConnect.dll`
- Native `SimConnect.dll` copied to output directory

### Orphan Cleanup
- Track all created object IDs in list
- On shutdown: call `AIRemoveObject(objectId)` for each
- JoinFS pattern: register IDs immediately after `OnRecvAssignedObjectId`

---

## 2. Per-Frame Movement (Kinematic Control)

### Critical: Don't Use AI Flight Plans
**JoinFS explicitly avoids AI flight plans** — they cause aircraft to disappear/block/teleport.  
Instead: **write position/attitude/velocity every frame** via `SetDataOnSimObject`.

### Three Data Structures Per Frame
```csharp
// 1. OBJECT_POSITION
struct ObjectPositionUpdate {
    double latitude;
    double longitude;
    double altitude;
    float pitch;
    float bank;
    float heading;
    int ground;  // 0=airborne, 1=on ground
}

// 2. OBJECT_VELOCITY
struct ObjectVelocity {
    float velocityX, velocityY, velocityZ;      // m/s, body frame
    float angularVelocityX, Y, Z;               // rad/s
    float accelerationX, Y, Z;                  // m/s²
}

// 3. OBJECT_EULER (redundant but smooths interpolation)
struct ObjectEuler {
    float pitch;
    float heading;
    float bank;
}
```

### Frame Rate
- JoinFS updates at **~20-30 Hz** minimum for smooth movement
- Uses `SetDataOnSimObject` with all three definitions each frame
- **Ground flag (`ground=1`)** lets sim's own physics handle gear compression

---

## 3. Height Above Ground (Critical for Ground Ops)

### The Problem
Aircraft models have different wheel-to-CG distances. Setting altitude naively causes:
- Wheels sink into ground
- Aircraft float above ground
- Jitter on slopes

### JoinFS Solution: `GroundPlacement.cs`
```csharp
public static Result Place(
    double airborneAltitude,    // sender's altitude (corrected for mesh difference)
    double weight,              // 0.0=airborne, 1.0=on ground (ramped over time)
    double localGround,         // terrain elevation under model (from GROUND ALTITUDE simvar)
    double cgHeight,            // STATIC_CG_TO_GROUND of shown model
    CgSource cgSource,          // Sim-read or guessed from ICAO class code
    double adjustment,          // manual per-model adjustment (Adjust Height card)
    bool platform               // elevated platform (helipad/carrier deck)
)
```

#### Key Pattern: Ramp Weight
- **Landing**: weight ramps from 0 → 1 over **2 seconds**
- **Takeoff**: weight ramps from 1 → 0 over **10 seconds**
- Blends between:
  - **Airborne altitude** = sender's raw altitude
  - **Ground altitude** = `localGround + cgHeight + adjustment`

#### CG Height Sources
1. **Read from sim**: `STATIC CG TO GROUND` simvar (feet) for spawned object
2. **Guess from ICAO**: if not available, estimate by aircraft class:
   - Single-engine: 1.5m
   - Twin/turboprop: 2.0m
   - Twin jet: 2.5m
   - 3+ engines: 4.0m (props) / 6.0m (jets)

#### Elevated Platforms
- **Trust sender's altitude** when mismatch > threshold (default 50cm with hysteresis)
- Prevents "sinking through carrier deck" issue
- Applies to helicopters on rooftops, helipads, moving ships

---

## 4. Gear, Flaps, Lights, Engines

### Control Surface Events
```csharp
// Gear
DoSimEvent(objectId, Event.GEAR_DOWN, 0);
DoSimEvent(objectId, Event.GEAR_UP, 0);

// Flaps (0-16384 range)
DoSimEvent(objectId, Event.FLAPS_SET, (uint)ConvertToAxis(flapPosition));

// Lights
DoSimEvent(objectId, Event.STROBES_ON, 0);
DoSimEvent(objectId, Event.LANDING_LIGHTS_ON, 0);

// Engines
DoSimEvent(objectId, Event.ENGINE_AUTO_START, 0);
DoSimEvent(objectId, Event.THROTTLE_SET, (uint)ConvertToAxis(throttle));

// Reversers
DoSimEvent(objectId, Event.THROTTLE_REVERSE_THRUST_TOGGLE, 0);
```

#### Control Surface Axes
```csharp
// -1.0 to +1.0 -> -16384 to +16384
static short ConvertToAxis(float input) => (short)(input * 16384.0);
```

#### **Important: Don't Send Control Surfaces to User Aircraft**
JoinFS pattern: **only send rudder/elevator/aileron events to AI objects**, never to `userAircraft`.  
Reason: causes ground jitter when kinematic override fights flight dynamics.

---

## 5. Model Matching (FSLTL & AIG)

### FS2024 Changed This
**Old (FS2020)**: Scan folders for `aircraft.cfg` files  
**New (FS2024)**: **Ask the sim** for installed models via SimConnect

JoinFS README quote:
> "MSFS 2024 - fetches its community model set by asking the running sim directly"

**INCÓGNITA**: Which SimConnect call queries model list in FS2024?  
**TODO for H2**: Research SimConnect API or fall back to folder scan.

### aircraft.cfg Fields (from `CfgSpecExtractor.cs`)
```ini
[GENERAL]
title = "FSLTL A320 Neo United"              ; model's SimConnect title
icao_manufacturer = "AIRBUS"
icao_model = "A320"
icao_engine_type = "Jet"
icao_engine_count = 2
atc_airline = "UAL"                          ; FS2024 field for airline ICAO

[AIRPLANE_GEOMETRY]
wing_span = 117.5                            ; feet

[WEIGHT_AND_BALANCE]
max_gross_weight = 170000                    ; pounds

[REFERENCE SPEEDS]
cruise_speed = 450                           ; knots
```

### Fallback Chain
1. **Exact match**: ICAO type + airline
2. **Same airline**: ICAO type, different livery
3. **Same type**: different airline
4. **Similar type**: type family (e.g., A319/A320/A321)
5. **Generic**: by category (narrow-body jet, widebody, regional turboprop)

### Model Catalog Structure
```csharp
Dictionary<(string icaoType, string? airline), List<string>> modelIndex;
// Example: ("A320", "UAL") -> ["FSLTL A320 Neo United", "AIG A320 United"]
```

---

## 6. SimConnect Threading Pattern

```csharp
Thread simThread = new Thread(() => {
    // Create SimConnect on this thread
    simConnect = new SimConnect("AppName", windowHandle, WM_USER_SIMCONNECT, null, 0);
    
    // Register data definitions & event handlers
    RegisterDataDefinitions();
    
    // Message pump
    while (running) {
        simConnect.ReceiveMessage();  // blocks until message or timeout
        Thread.Sleep(16);             // ~60 Hz poll rate
    }
});

simThread.IsBackground = false;  // prevent premature shutdown
simThread.Start();
```

### Window Handle
- JoinFS uses `IntPtr.Zero` for message-only mode
- **SUPUESTO**: works for most cases; if messages don't arrive, need real HWND with `CreateWindowEx`

---

## 7. Data Definition Registration

```csharp
// Define structure fields
simConnect.AddToDataDefinition(
    definitionId,
    "PLANE LATITUDE",
    "degrees",
    SIMCONNECT_DATATYPE.FLOAT64,
    0.0f,
    SimConnect.SIMCONNECT_UNUSED
);

// ... add more fields ...

// Register struct layout
simConnect.RegisterDataDefineStruct<MyStruct>(definitionId);

// Request periodic updates
simConnect.RequestDataOnSimObject(
    requestId,
    definitionId,
    SimConnect.SIMCONNECT_OBJECT_ID_USER,  // or specific object ID
    SIMCONNECT_PERIOD.SECOND,              // or VISUAL_FRAME for high-freq
    SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT,
    0, 0, 0
);
```

---

## 8. Known Limitations & Risks

### From JoinFS Experience
1. **Object culling**: Sim may despawn objects at unknown distance/count threshold
2. **Frame jitter**: Insufficient update rate (< 20 Hz) causes visible stuttering
3. **Ground penetration**: Without proper `STATIC_CG_TO_GROUND`, wheels sink
4. **Elevated platforms**: Mesh correction fights carrier deck altitude
5. **Control surface fighting**: Sending axes to user aircraft causes shaking

### MSFS 2024 Unknowns (TODO for H1)
- **Exact SimConnect version**: verify SDK paths & DLL compatibility
- **New SimConnect calls**: any FS2024-specific APIs for object creation?
- **Object limits**: confirmed max simultaneous AI objects in FS2024?
- **Model query API**: how to ask sim for installed FSLTL/AIG models?

---

## 9. Attribution

Code patterns adapted from **JoinFS** (MIT License):
- SimConnect threading & message pump
- Ground placement algorithm with weight ramp
- Height adjustment per-model pattern
- Model matching by ICAO type + airline

See `THIRD_PARTY_NOTICES` for full MIT license text.

---

## 10. Next Steps for H1

**Before coding H1**, verify:
1. ✅ SDK path: `C:\MSFS 2024 SDK\SimConnect SDK\lib\managed\`
2. ⚠️ One installed FSLTL or AIG model (get exact `title` from aircraft.cfg)
3. ⚠️ `AICreateNonATCAircraft` signature in FS2024 (may have changed)
4. ⚠️ Data definition for `STATIC_CG_TO_GROUND` (field name correct?)

**H1 Goal**: Spawn one aircraft 1 NM away, move in circle, verify no jitter and clean despawn.
