# TrafficBrain H5 — Realistic A320 Physics + Teleport Fixes (TAKEOFF & LANDING)

## Context

**TrafficBrain** is an AI traffic system for MSFS 2024. We're refining TAKEOFF and LANDING phases to match real A320 performance and eliminate teleport glitches.

## ✅ Current Status (Phase 1-3 Patches Applied)

**What works:**
- ✅ TAXI: 100% working — smooth, follows taxiways, no vibration
- ✅ TAKEOFF rotation: nose pitches up correctly (pitch sign inversion fixed)
- ✅ TAKEOFF liftoff trigger: fires at 145 kt, INITPOSITION works (no UNRECOGNIZED_ID)
- ✅ Wheels leave ground, aircraft climbs
- ✅ LANDING approach: descends on glidepath, reaches runway

**What needs fixing:**
- ❌ **TAKEOFF teleport**: aircraft lifts off, then **teleports down for ~2 seconds**, then climbs again (not realistic)
- ❌ **LANDING teleport**: aircraft lands, then **teleports UP**, then back down with gear deployed (very unrealistic)
- ❌ **Physics not realistic**: rotation/liftoff/flare don't match real A320 performance
- ⚠️ **Movements too abrupt**: need smoother, more progressive kinematics throughout

---

## 🎯 Goal: Realistic A320 Performance + Eliminate Teleports

### Real A320 Takeoff Performance (Standard Weight ~65-70 tons)

**Speeds:**
- V1 (decision speed): ~140-150 kt
- VR (rotation speed): ~145-155 kt
- V2 (takeoff safety speed): ~155-165 kt
- Liftoff speed: VR + 5-10 kt ≈ 150-165 kt

**Rotation profile:**
- Rotation starts at VR (~145-150 kt)
- Rotation rate: ~2-3°/sec (gentle, not abrupt)
- Target pitch at liftoff: 10-12°
- Liftoff happens when lift > weight, NOT at a fixed speed trigger

**Climb profile:**
- Initial climb rate: 1500-2000 fpm
- Climb speed: V2 + 10-20 kt ≈ 165-180 kt
- Pitch attitude in climb: 10-15°

### Real A320 Landing Performance

**Approach speeds:**
- Final approach speed (VAPP): 130-140 kt (depends on weight)
- Threshold crossing speed: VAPP ≈ 135-140 kt
- Touchdown speed (VREF): 125-135 kt

**Descent profile:**
- Glideslope: 3° (318 ft/nm descent rate)
- Descent rate at VAPP 140 kt: ~700-750 fpm
- Stabilized approach: constant speed, constant descent rate

**Flare sequence (critical for realism):**
- **50 ft AGL**: begin flare (reduce descent rate)
- **30 ft AGL**: pitch up 2-3° (flare attitude ~2-4°)
- **20 ft AGL**: reduce thrust to idle
- **10 ft AGL**: hold attitude, let sink rate decrease to 100-200 fpm
- **Touchdown**: mains touch first at 100-150 fpm, speed ~130 kt
- **After touchdown**: hold nose up 3-5 seconds (aerodynamic braking), then lower nose gear gently

**Post-touchdown:**
- Mains touch, nose stays UP (pitch ~5-7°) for 3-5 seconds
- Speed bleeds off: 130 kt → 100 kt during nose-up phase
- Nose gear touches at ~80-100 kt
- Spoilers deploy on weight-on-wheels (not before)
- Reverse thrust (not modeled yet)

---

## ❌ Current Issues (Detailed)

### Issue 1: TAKEOFF Teleport

**What happens:**
1. Aircraft accelerates down runway ✓
2. Rotation starts at 133 kt (too early — should be 145 kt) ✓
3. Liftoff trigger fires at 145 kt ✓
4. Nose pitches up ✓
5. **Wheels leave ground, aircraft climbs ~10-20 ft** ✓
6. **❌ Aircraft suddenly TELEPORTS DOWN to ground level** (stays there 1-2 seconds)
7. **❌ Then climbs again** (this time smoothly)

**Root cause hypothesis:**
- INITPOSITION re-init at liftoff sets OnGround=0, BUT:
  - Next frame, altitude hasn't accumulated enough (vertical speed just started ramping)
  - MSFS physics or ground contact model fights the airborne state
  - Aircraft "bounces" back to ground briefly before vertical speed establishes positive climb

**What we tried:**
- Removed instant altitude jump at liftoff (`_currentAlt = groundAlt + 3 ft` → commented out)
- Slower vertical speed ramp (400 fpm/sec instead of 1200 fpm/sec)
- BUT: teleport still happens (or just happened once in last test?)

### Issue 2: LANDING Teleport

**What happens:**
1. Aircraft descends on approach ✓
2. Crosses threshold ✓
3. **Lands on runway (wheels touch)** ✓
4. **❌ Aircraft suddenly TELEPORTS UP ~10-20 ft** 
5. **❌ Falls back to ground with gear already deployed** (looks like a crash, not a landing)

**Root cause hypothesis:**
- Reverse of takeoff issue: INITPOSITION re-init at touchdown sets OnGround=1
- BUT altitude/velocity haven't synced yet
- Aircraft "bounces" up before settling

**Expected behavior:**
- Smooth flare (nose up 2-4°) starting at 50 ft
- Mains touch at ~100-150 fpm sink rate
- Nose stays UP (5-7° pitch) for 3-5 seconds (aerodynamic braking)
- Nose gear lowers gently at ~80-100 kt
- NO teleports, NO bouncing

### Issue 3: Physics Not Realistic

**Current TAKEOFF issues:**
- Rotation starts too early (133 kt — should be 145 kt)
- Rotation too fast (3.5°/sec — should be 2-3°/sec for realism)
- Liftoff is a fixed speed trigger (145 kt), not aerodynamic (should lift when lift > weight)
- Climb rate builds too slowly (400 fpm/sec — takes 4.5 sec to reach 1800 fpm)

**Current LANDING issues:**
- Approach speed unknown (need to verify it's 135-140 kt)
- Descent rate unknown (should be 700-750 fpm on 3° glidepath)
- Flare profile unknown (does it pitch up? when? how much?)
- Touchdown likely has no "hold nose up" phase (critical for realism)
- No progressive nose gear lowering after mains touch

---

## 🔧 Requested Fixes

### Fix 1: Eliminate TAKEOFF Teleport

**Requirement:** Smooth liftoff with NO downward teleport/bounce after wheels leave ground

**Suggested approach:**
1. Don't use INITPOSITION re-init at liftoff IF it causes teleport
2. Alternative: gradually transition OnGround flag using altitude + vertical speed threshold
3. OR: delay INITPOSITION by 0.5-1 sec after wheels leave ground (let altitude/velocity stabilize first)
4. OR: use INITPOSITION but set initial altitude to current altitude + small offset (not groundAlt + 3)

**Success criteria:**
- Rotation at VR (145-150 kt)
- Liftoff happens smoothly when pitch + speed generate enough lift
- Positive climb established immediately (no drop back to ground)
- Vertical speed ramps from 0 → 1500 fpm over 1-2 seconds (faster than current 400 fpm/sec)

### Fix 2: Eliminate LANDING Teleport

**Requirement:** Smooth touchdown with NO upward teleport/bounce

**Suggested approach:**
1. Same as takeoff: avoid INITPOSITION at touchdown if it causes teleport
2. OR: use INITPOSITION but transition smoothly (delay by 0.5 sec after mains touch?)
3. Flare MUST be progressive: 50 ft → 30 ft → 10 ft → touchdown (sink rate decreases smoothly)

**Success criteria:**
- Flare starts at 50 ft AGL (pitch up begins)
- Mains touch first at 100-150 fpm, speed ~130 kt
- NO bounce, NO teleport up
- Nose stays up (5-7° pitch) for 3-5 seconds after mains touch
- Nose gear touches gently at ~80-100 kt

### Fix 3: Realistic A320 Takeoff Physics

**Rotation:**
- Start: VR = 145 kt (not 133 kt)
- Rate: 2.5°/sec (not 3.5°/sec — gentler rotation)
- Target: 10-12° pitch at liftoff

**Liftoff:**
- Should happen when aerodynamic lift > weight (pitch + speed combination)
- Expected speed: VR + 5-10 kt ≈ 150-155 kt
- NOT a hard-coded speed trigger at exactly 145 kt

**Initial climb:**
- Vertical speed: 0 → 1500 fpm over 1-2 seconds (not 4.5 seconds)
- Climb speed: accelerate to 165-180 kt (V2 + 10-20)
- Pitch: hold 10-12° initially, adjust to maintain climb speed

### Fix 4: Realistic A320 Landing Physics

**Approach:**
- Speed: 135-140 kt (VAPP)
- Descent rate: 700-750 fpm (3° glidepath)
- Pitch: slightly nose-down (~1-2°) to maintain glidepath

**Flare (50 ft → touchdown):**
- **50 ft AGL**: begin flare
  - Reduce descent rate from 700 fpm → 400 fpm
  - Pitch up to ~2°
- **30 ft AGL**: continue flare
  - Descent rate 400 fpm → 200 fpm
  - Pitch up to ~3-4°
- **20 ft AGL**: idle thrust (simulate, don't actually control thrust)
- **10 ft AGL**: hold pitch ~3-4°, let sink rate drop to 100-150 fpm
- **Touchdown**: mains touch, sink rate 100-150 fpm, speed ~130 kt

**Post-touchdown (critical for realism):**
1. Mains touch at ~130 kt
2. **Hold nose UP** (pitch 5-7°) for 3-5 seconds
   - Speed bleeds: 130 kt → 100 kt
   - Aerodynamic braking effect
3. At ~80-100 kt, **lower nose gear gently** (pitch 5° → 0° over 1-2 seconds)
4. Continue rollout with nose on ground

**Touchdown sequence code should:**
- Detect mains touchdown (altitude ≈ groundAlt, sink rate positive, OnGround transition)
- Set pitch to 5-7° (hold nose up)
- Decelerate naturally (reduce speed gradually)
- After 3-5 seconds OR speed < 100 kt: lower nose gear (pitch → 0°)

### Fix 5: Smoother Movements Throughout

**Current movements feel "robotic" or "abrupt" — need progressive kinematics:**

**Rotation:**
- Not instant pitch change, but smooth ramp-up
- Maybe add slight delay/lag to pitch response (simulate inertia)

**Liftoff:**
- Not instant climb, but gradual as lift builds
- Pitch attitude should lead, then altitude follows naturally

**Flare:**
- Not step changes at 50/30/10 ft, but continuous smooth curve
- Sink rate should decrease exponentially, not linearly

**General:**
- All attitude changes (pitch, bank) should have acceleration limits
- Position should integrate smoothly from velocity (no jerks)

---

## 📊 Expected A320 Performance Data Summary

| Phase | Speed (kt) | Pitch (°) | V/S (fpm) | Notes |
|-------|-----------|-----------|-----------|-------|
| Takeoff roll | 0 → 145 | 0 | 0 | Accelerate on ground |
| Rotation | 145 → 155 | 0 → 10-12 | 0 → 500 | Rotate at 2.5°/sec |
| Liftoff | ~150-155 | 10-12 | 500 → 1500 | Smooth transition off ground |
| Initial climb | 155 → 180 | 10-12 | 1500-2000 | Accelerate to V2+20 |
| Approach | 135-140 | 1-2° down | -700 to -750 | Stabilized, 3° glidepath |
| Flare start (50 ft) | 135-140 | 2 | -400 | Begin pitch up |
| Flare mid (30 ft) | 133-137 | 3-4 | -200 | Continue pitch up |
| Flare end (10 ft) | 130-135 | 3-4 | -100 to -150 | Hold attitude |
| Touchdown | ~130 | 5-7 (nose up) | -100 to -150 | Mains touch, hold nose up |
| Rollout (nose up) | 130 → 100 | 5-7 | 0 | Aerodynamic braking, 3-5 sec |
| Nose gear down | ~80-100 | 7 → 0 | 0 | Lower nose gently |

---

## 🎯 Deliverable Request

**Please provide updated `AircraftManager.cs` with:**

1. ✅ TAKEOFF teleport eliminated (smooth liftoff, no bounce)
2. ✅ LANDING teleport eliminated (smooth touchdown, no bounce)
3. ✅ Realistic A320 rotation: VR=145 kt, 2.5°/sec, target 10-12°
4. ✅ Realistic A320 liftoff: aerodynamic (not hard speed trigger), smooth climb buildup
5. ✅ Realistic A320 approach: 135-140 kt, 700-750 fpm descent
6. ✅ Realistic A320 flare: progressive 50 ft → touchdown, exponential sink rate decrease
7. ✅ Realistic A320 touchdown sequence: mains first, nose up 3-5 sec, nose gear down gently
8. ✅ Smoother movements: progressive kinematics, no abrupt changes

**Testing plan after fixes:**
1. TAKEOFF: rotation smooth, liftoff clean (no teleport), climb realistic
2. LANDING: approach stable, flare progressive, touchdown smooth (no teleport), nose-up phase visible, nose gear lowers gently
3. Log touchdown distance: `🛬 Touchdown XXX m past threshold` (should be 300-500 m)

**Same delivery format:** Complete updated `AircraftManager.cs` file (or specific code sections if changes are localized)

**Priority:** Teleport fixes are CRITICAL (blocks testing). Physics realism is HIGH (affects believability).

Absolute olliE to whoever tackles this. This is the final polish before full sequence testing (taxi → takeoff → pattern → landing with lights). Let's make it look like a real A320. 6767. 🥔

---

## Appendix: Current Code Locations

**Main file:** `C:\Users\User\Music\MAFA\src\TrafficBrain.SimInterface\AircraftManager.cs`

**Key methods:**
- `UpdateTakeoff(dt)` — line ~528 (rotation, liftoff trigger)
- `UpdateFinalApproach(dt)` — line ~750 (glidepath, flare)
- `SendPositionToSim()` — line ~948 (INITPOSITION writes, ground/air position writes)

**Current rotation parameters:**
- Start: 133 kt (should be 145 kt)
- Rate: 3.5°/sec (should be 2.5°/sec)
- Target: 10°

**Current liftoff:**
- Trigger: `if (_currentSpeedKts >= 145.0 && !_liftoffSent)`
- Action: `_pendingLiftoffInit = true` → sends INITPOSITION with OnGround=0
- Vertical speed ramp: 400 fpm/sec → 1800 fpm (takes 4.5 sec)

**Current landing:**
- Approach speed: unknown (needs verification)
- Flare logic: exists but profile unknown (needs tuning)
- Touchdown: probably uses INITPOSITION with OnGround=1 (causing teleport)

**Latest log snippet (if helpful):**
```
[INF] ▶ State: TakingOff
[INF] ✈ Liftoff at 145 kt, pitch 10.5°
[INF] ▶ State: Climb to 2000ft
```
