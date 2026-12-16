# TrafficBrain H4 — Phase 3 Test Results: INITPOSITION Failure + Pitch-Down at Liftoff

## Context

**TrafficBrain** is an AI traffic system for MSFS 2024 (Microsoft Flight Simulator). We're testing phase-based aircraft behavior: TAXI, TAKEOFF, LANDING as independent test phases.

## ✅ Phase 1 & 2 Patch Results (Successfully Applied)

**Your patches fixed:**
- ✅ TAXI phase: **100% working** — smooth movement, follows taxiways perfectly, NO vibration
- ✅ Smooth taxi turns implemented — yaw rate proportional to heading error, acceleration-limited (5°/s²), max 8°/s
- ✅ Missing switch cases added (`TakingOff`, `FinalApproach`)
- ✅ Velocity body axes fixed (Z=longitudinal, Y=vertical)
- ✅ Ground/air data definitions separated
- ✅ Spawn state respects `_spawnOnGround` flag
- ✅ TAKEOFF rotation works (pitch increases from 135-145 kt)
- ✅ Liftoff trigger fires at 145 kt
- ✅ LANDING glidepath implemented (3° descent, flare, aim point logic)
- ✅ Build successful (1 warning only: processor arch)

**All patches integrated and rotation/liftoff trigger working. Thank you!**

---

## ❌ Phase 3 Test Results: INITPOSITION Fails, Aircraft Pitches Nose-Down at Liftoff

### Critical Issue: INITPOSITION Data Definition Not Recognized by MSFS

**Log evidence:**
```
2026-12-16 16:10:43.413 [INF] ✈ Liftoff at 145 kt, pitch 6.5°
2026-12-16 16:10:43.434 [WRN] SimConnect exception: UNRECOGNIZED_ID (SendID=2462, Index=1)
```

**What works:**
- ✅ Aircraft spawns on runway threshold
- ✅ Accelerates down runway smoothly (135-145 kt in ~26 sec)
- ✅ Rotation starts at 135 kt (pitch increases)
- ✅ **Liftoff trigger fires at 145 kt** (log confirms)
- ✅ Vertical speed accumulation starts (smooth climb buildup at 600 fpm/sec)

**What fails:**
- ❌ **INITPOSITION write fails** — SimConnect returns `UNRECOGNIZED_ID` exception immediately after liftoff
- ❌ **Aircraft pitches nose-down** (steep, like -20° to -30°, not just level) right after liftoff trigger
- ❌ Aircraft stays ground-locked (wheels on runway) despite altitude writes climbing
- ❌ MSFS physics fights the conflicting state: ground lock + climbing altitude → nose pitch down

**Root cause analysis:**

**Problem 1: INITPOSITION definition not registered or not recognized**
- `AddToDataDefinition(DataDefinition.InitPosition, null, null, SIMCONNECT_DATATYPE.INITPOSITION, ...)` is called in `RegisterDataDefinitions()`
- But MSFS returns `UNRECOGNIZED_ID` when `SetDataOnSimObject(DataDefinition.InitPosition, ...)` is called
- **Possible causes:**
  1. Definition registered BEFORE `SimConnect.Open()` completed (timing issue)
  2. MSFS 2024 changed how `INITPOSITION` is handled vs. MSFS 2020
  3. Definition ID conflict (though DataDefinition.InitPosition = 13 should be unique)
  4. `SIMCONNECT_DATA_INITPOSITION` struct layout incompatible with MSFS 2024

**Problem 2: Pitch at liftoff is too low (6.5° instead of 10°)**
- Rotation logic: `if (_currentSpeedKts >= 135.0) _currentPitch = Math.Min(10.0, _currentPitch + 2.5 * dt);`
- Expected: reach 10° by 145 kt (10 kt difference @ 2.5°/sec → 4 seconds → should accumulate 10°)
- **Actual: only 6.5° reached**
- **Possible causes:**
  1. High framerate (60+ fps) → tiny dt (~0.016 sec) → slow accumulation (but math should still reach 10° in 4 sec)
  2. `_currentPitch` being reset or clamped somewhere else before liftoff
  3. Rotation starts late (after 135 kt) due to frame timing

**Problem 3: Nose pitch-down after liftoff**
- Because INITPOSITION fails, aircraft never transitions from ground-locked to airborne
- Altitude writes (`_currentAlt += _verticalSpeedFpm / 60.0 * dt`) climb the position to 50-100 ft
- But ground lock keeps `SIM ON GROUND = 1` (read-only, can't be cleared without INITPOSITION)
- MSFS physics: "you're on the ground at 100 ft altitude" → interprets as extreme nose-down attitude to reconcile the conflict

---

## Diagnostic Data from Latest Test (2026-12-16 16:10)

**Timeline:**
- 16:10:14.424 — Aircraft spawned on RWY30660 secondary (41.292952, 2.066373, hdg 66°)
- 16:10:16.938 — State: TakingOff
- 16:10:43.413 — **✈ Liftoff at 145 kt, pitch 6.5°** ← Liftoff trigger fired, pitch logged
- 16:10:43.434 — **⚠️ SimConnect exception: UNRECOGNIZED_ID (SendID=2462, Index=1)** ← INITPOSITION write failed
- 16:10:51.535 — State: Climb to 2000ft (transition happened despite INITPOSITION failure)
- 16:10:56.588 — Phase complete

**Key observations:**
1. Liftoff trigger fires correctly at 145 kt
2. Pitch at liftoff is 6.5° (target was 10°)
3. INITPOSITION write fails immediately with `UNRECOGNIZED_ID`
4. Aircraft visually pitches nose-down steep (user reports "mirando hacia abajo", looking downward)
5. Climb state transition happens anyway (altitude > groundAlt + 200), but aircraft remains ground-locked

**Additional observations:**
- Gear deploy animation not visible (expected — not in scope yet)
- Physics not synced with sim time/winds yet (planned for later phase)
- LANDING touchdown zone still not tested (blocked by TAKEOFF issue)

---

## Technical Details: INITPOSITION Registration & Usage

**Current implementation (from your Phase 2 patch):**

**Registration (line ~200):**
```csharp
// INITPOSITION is how an AI object is switched between ground
// and airborne: PLANE ALTITUDE writes do not break the ground
// lock, and SIM ON GROUND is read-only.
sc.AddToDataDefinition(DataDefinition.InitPosition, null, null,
                       SIMCONNECT_DATATYPE.INITPOSITION, 0.0f,
                       SimConnect.SIMCONNECT_UNUSED);
```

**Usage at liftoff (line ~550, in UpdateTakeoff):**
```csharp
if (!_liftoffSent)
{
    _liftoffSent = true;
    _pendingLiftoffInit = true;
    // Altitude jump removed in local fix (was: _currentAlt = _groundAltitudeFt + 3.0)
    _logger.LogInformation("✈ Liftoff at {Speed:F0} kt, pitch {Pitch:F1}°", _currentSpeedKts, _currentPitch);
}
```

**Write in SendPositionToSim (line ~954):**
```csharp
if (_pendingLiftoffInit || _pendingTouchdownInit)
{
    var init = new SIMCONNECT_DATA_INITPOSITION
    {
        Latitude = _currentLat,
        Longitude = _currentLon,
        Altitude = _currentAlt,
        Pitch = _currentPitch,  // ← 6.5° at liftoff (should be ~10°)
        Bank = _currentBank,
        Heading = _currentHeading,
        OnGround = _pendingTouchdownInit ? 1u : 0u,
        Airspeed = (uint)Math.Max(0, (int)Math.Round(_currentSpeedKts))
    };
    sc.SetDataOnSimObject(DataDefinition.InitPosition, objectId,
                          SIMCONNECT_DATA_SET_FLAG.DEFAULT, init);
    // ⚠️ This call returns UNRECOGNIZED_ID exception
    _pendingLiftoffInit = false;
    _pendingTouchdownInit = false;
}
```

**Rotation logic (line ~538):**
```csharp
if (_currentSpeedKts >= 135.0)
    _currentPitch = Math.Min(10.0, _currentPitch + 2.5 * dt);
```
- Target: 10° by 145 kt
- Actual: 6.5° reached (40% short)
- Time window: 135→145 kt ≈ 4 seconds @ current acceleration
- Expected accumulation: 2.5°/sec × 4 sec = 10° ✓
- **But actual: only 6.5° → pitch accumulation running slow or starting late**

---

## Request for Phase 3 Patch

Please provide fixes for the following issues:

### Fix 1: INITPOSITION Definition Not Recognized by MSFS 2024

**Problem:** `SetDataOnSimObject(DataDefinition.InitPosition, ...)` returns `UNRECOGNIZED_ID` exception

**Possible solutions to investigate:**
1. **Registration timing:** Is `AddToDataDefinition(DataDefinition.InitPosition, ...)` being called BEFORE `SimConnect.Open()` completes? 
   - Current flow: `SimConnect.Open()` → wait for `OnRecvOpen` → call `RegisterDataDefinitions()` → register INITPOSITION
   - Maybe MSFS 2024 requires INITPOSITION to be registered differently or at a different time?

2. **MSFS 2024 compatibility:** Does MSFS 2024 handle `SIMCONNECT_DATATYPE.INITPOSITION` differently than MSFS 2020?
   - Is the struct layout changed?
   - Does INITPOSITION work at all in MSFS 2024 for AI objects?
   - Alternative: use `SIMCONNECT_DATA_LATLONALT` + separate attitude writes?

3. **Struct definition:** Is `SIMCONNECT_DATA_INITPOSITION` struct complete and correctly marshaled?
   - Current fields: Latitude, Longitude, Altitude, Pitch, Bank, Heading, OnGround, Airspeed
   - Are all fields required? Are types correct (uint vs double)?

4. **Alternative approach:** If INITPOSITION doesn't work in MSFS 2024, what's the correct way to transition an AI object from ground-locked to airborne?
   - Despawn + respawn airborne?
   - Different SimConnect API?
   - Different data definition?

### Fix 2: Pitch Accumulation Too Slow (6.5° instead of 10° at liftoff)

**Problem:** Rotation starts at 135 kt, liftoff at 145 kt, but pitch only reaches 6.5° (target was 10°)

**Current logic:** `if (_currentSpeedKts >= 135.0) _currentPitch = Math.Min(10.0, _currentPitch + 2.5 * dt);`

**Expected:** 2.5°/sec × 4 sec (135→145 kt) = 10°

**Actual:** 6.5° (only 65% of target)

**Possible solutions:**
1. Increase pitch rate: `2.5 * dt` → `4.0 * dt` (faster rotation)
2. Start rotation earlier: `>= 130.0` instead of `>= 135.0` (more time to accumulate)
3. Check if `_currentPitch` is being reset or clamped elsewhere before liftoff

### Fix 3: Nose Pitch-Down After Liftoff (Secondary Issue)

**Problem:** Aircraft pitches nose-down steep (~-20° to -30°) after liftoff trigger

**Root cause:** INITPOSITION failure leaves aircraft ground-locked while altitude climbs → MSFS physics conflict

**Expected:** Once Fix 1 (INITPOSITION) works, this should resolve automatically

**But check:** Is pitch being written correctly in INITPOSITION? Is sign inverted? Is it in degrees or radians?
- Current: `Pitch = _currentPitch` (6.5° at liftoff)
- MSFS might expect: radians? negative = pitch up?

---

## Next Steps After Phase 3 Fixes

1. Test TAKEOFF: confirm wheels leave ground, pitch stays positive, smooth climb
2. Test LANDING: confirm touchdown in zone (first 1000ft/300m past threshold)
3. If both work → test lighting system (day + night)
4. Then full sequence: taxi → takeoff → pattern → landing with lights
5. Later: add physics sync (winds, weight, temperature effects)

---

## Delivery Format

**Same as Phase 1 & 2:** Complete updated `AircraftManager.cs` file (or specific code sections if changes are small and localized)

**Testing plan after fixes:**
1. TAKEOFF test: 
   - Confirm no `UNRECOGNIZED_ID` exception in log
   - Confirm wheels leave ground at 145 kt
   - Confirm pitch stays positive (8-10°), no nose-down dive
   - Confirm smooth climb buildup (vertical speed ramping)
2. LANDING test: confirm touchdown in zone (first 1000ft/300m past threshold)
3. If both work → lighting system (day/night)
4. Then full sequence: taxi → takeoff → pattern → landing with lights

**Priority:** Fix 1 (INITPOSITION) is critical — blocks everything else. Fix 2 (pitch rate) is secondary but important for realism.

Absolute olliE to whoever tackles this. Phase 1 & 2 patches were excellent — same quality expected. This is the last major blocker before full sequence testing. 6767. 🥔

---

## Appendix: Code Files & Architecture

**Main file:** `C:\Users\User\Music\MAFA\src\TrafficBrain.SimInterface\AircraftManager.cs`

**Architecture:**
- **SimConnect pump thread** runs `VisualFrame` event every render frame (~60 fps)
- `VisualFrame` handler calls `_aircraftManager.UpdateKinematics()`
- `UpdateKinematics()` calculates new position based on `_state`
- `SendPositionToSim()` writes position to MSFS via `SetDataOnSimObject()`
- **Command queue** (`SimConnectClient.Enqueue()`) ensures spawn/despawn/register calls are thread-safe

No threading issues — your Phase 1 patch solved that perfectly.
