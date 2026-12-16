# TrafficBrain + LiveTraffic Integration Plan

## Goal
Integrate TrafficBrain AI offline traffic system + accident injection with LiveTraffic MSFS production-grade motion system.

## Architecture

### Keep from LiveTraffic (Production-grade motion)
- **flight.js**: Hermite cubic interpolation, damped extrapolation, phase-based profiles
- **sim.js**: SimConnect layer (TakeOver, gear verification, systems, velocity writes)
- **airports.js**: Facility Data API (runways/taxiways from MSFS scenery)
- **vehicles.js**: Ground vehicle smooth heading
- **UI**: Web interface (NodeJS + Express + WebSocket)

### Replace LiveTraffic data sources with TrafficBrain
- **OLD**: ADS-B sources (adsb.fi, adsb.lol, OpenSky) → real-time flight data
- **NEW**: TrafficBrain offline AI generator → synthetic traffic with accidents/emergencies

### Add TrafficBrain features
- **Accident system**: engine failures, gear stuck, emergency landings
- **AI decisions**: route changes, diversions, go-arounds
- **Offline mode**: works without internet (synthetic traffic only)

## Integration Steps

### Phase 1: Create TrafficBrain data adapter (TODAY - 2-3 hours)
**File**: `src/sources/trafficbrain.js`

**What it does:**
- Replaces ADS-B sources
- Generates synthetic aircraft positions (lat/lon/alt/speed/heading)
- Injects accidents/emergencies into flight data
- Compatible with LiveTraffic Flight class API

**Interface (matches ADS-B sources):**
```javascript
{
  hex: '12ABC3',           // unique ID
  callsign: 'DAL123',
  reg: 'N123DL',
  type: 'B738',
  category: 'A3',          // aircraft class
  lat: 40.7128,
  lon: -74.0060,
  altBaroFt: 35000,
  altGeomFt: 35100,
  gsKt: 450,
  track: 270,              // heading
  vsFpm: 0,                // vertical speed
  onGround: false,
  t: 1234567890.5,         // unix timestamp
  source: 'trafficbrain',
  kind: 'synthetic'
}
```

**TrafficBrain logic:**
- Read from TrafficBrain.Core C# output (JSON file? Named pipe? HTTP API?)
- OR: Port TrafficBrain.Core logic to JavaScript (state machine, airport selection, taxi/takeoff/landing decisions)
- Generate realistic flight paths (departure → cruise → approach → landing)
- Inject accidents at random intervals (engine failure, gear stuck, fuel emergency)

### Phase 2: Modify LiveTraffic to use TrafficBrain source (TODAY - 1 hour)
**Files**: `src/main.js`, `src/sources/source.js`

**Changes:**
1. Add `trafficbrain` to source list (disable adsb.fi, adsb.lol, OpenSky)
2. `trafficbrain.js` generates position updates at ~6s intervals
3. LiveTraffic flight.js consumes positions (no changes needed — API compatible)
4. LiveTraffic motion system handles interpolation, takeoff/landing, taxiing

### Phase 3: Accident injection (TOMORROW - 3-4 hours)
**File**: `src/accidents.js`

**Accident types:**
- **Engine failure**: reduce speed, emergency descent, divert to nearest airport
- **Gear stuck**: unable to lower gear, go-around, emergency landing (belly landing or foam runway)
- **Fuel emergency**: shortened flight, priority landing
- **Medical emergency**: immediate descent, nearest suitable airport

**How it works:**
1. TrafficBrain generates accident event (type, aircraft hex, timestamp)
2. `accidents.js` modifies flight path in real-time:
   - Engine failure → reduce VS to -2000 fpm, turn toward nearest airport
   - Gear stuck → go-around at 50ft AGL, divert or belly land
   - Fuel emergency → direct to nearest airport, priority descent
3. LiveTraffic motion system executes modified path (smooth interpolation)

### Phase 4: UI modifications (DAY 3 - 2-3 hours)
**Files**: `ui/`, `src/web.js`

**Changes:**
- Add "TrafficBrain Mode" toggle (ADS-B vs Offline AI)
- Accident log panel (list of active accidents, timestamps, aircraft)
- Emergency badge on aircraft cards (🚨 ENGINE FAILURE, ⚠️ GEAR STUCK)
- Offline mode indicator (no internet required)

### Phase 5: Testing + refinement (DAY 3-4)
- Test full sequence: spawn → taxi → takeoff → cruise → approach → landing
- Test accidents: engine failure descent, gear stuck go-around, emergency landing
- Verify no teleports (smooth touchdown, no bounce)
- Performance test: 60+ aircraft with accidents

## File Structure (after integration)

```
LiveTraffic-MSFS-Fork/
├── src/
│   ├── main.js              [MODIFIED: add trafficbrain source]
│   ├── sources/
│   │   ├── trafficbrain.js  [NEW: TrafficBrain adapter]
│   │   ├── adsb.fi.js       [KEEP: optional fallback]
│   │   └── ...
│   ├── accidents.js         [NEW: accident injection logic]
│   ├── flight.js            [KEEP: Hermite interpolation, no changes]
│   ├── sim.js               [KEEP: SimConnect layer, no changes]
│   ├── airports.js          [KEEP: Facility API, no changes]
│   └── ...
├── ui/                      [MODIFIED: add TrafficBrain UI elements]
├── config.json              [MODIFIED: trafficbrain source config]
└── INTEGRATION_PLAN.md      [THIS FILE]
```

## TrafficBrain C# Integration Options

### Option A: JSON file bridge (EASIEST - 1 hour)
**How it works:**
1. TrafficBrain.Core writes aircraft state to `trafficbrain-output.json` every 100ms
2. `trafficbrain.js` reads file, parses JSON, generates position updates
3. No IPC needed, simple file watch

**Pros:** Simple, no dependencies, easy debug
**Cons:** File I/O overhead (negligible for 60 aircraft)

### Option B: Named pipe (FASTEST - 2 hours)
**How it works:**
1. TrafficBrain.Core creates named pipe `\\.\pipe\trafficbrain`
2. `trafficbrain.js` connects to pipe, reads binary stream
3. Low latency (~1ms vs ~10ms file I/O)

**Pros:** Faster, production-grade
**Cons:** More complex, Windows-only

### Option C: HTTP API (MOST FLEXIBLE - 3 hours)
**How it works:**
1. TrafficBrain.Core hosts HTTP server on `localhost:5000`
2. `trafficbrain.js` polls `/api/aircraft` every 1s
3. Returns JSON array of all active aircraft

**Pros:** Language-agnostic, easy debug (browser test)
**Cons:** HTTP overhead (negligible for local)

**Recommendation:** Start with **Option A** (JSON file), upgrade to **Option B** later if needed.

## Timeline

- **TODAY (Day 1)**: Phase 1-2 (TrafficBrain adapter + LiveTraffic integration) — 3-4 hours
- **TOMORROW (Day 2)**: Phase 3 (Accident injection) — 3-4 hours
- **DAY 3**: Phase 4-5 (UI + testing) — 4-5 hours

**Total:** ~10-13 hours = 2-3 days

## Decision Log

- **2024-XX-XX**: Chose Option C (fork LiveTraffic) over Options A/B (port to C# / hybrid)
  - Reason: Production-grade motion system ready NOW, NodeJS proven, focus on AI features not motion physics
- **2024-XX-XX**: Chose JSON file bridge (Option A) for C# integration
  - Reason: Simplest, easy debug, file I/O negligible for 60 aircraft

## Next Steps (RIGHT NOW)

1. ✅ Fork LiveTraffic to workspace
2. ⏳ Create `src/sources/trafficbrain.js` (synthetic data generator)
3. ⏳ Modify `src/main.js` to load trafficbrain source
4. ⏳ Test: spawn 1 aircraft, verify motion (taxi → takeoff → landing)
5. ⏳ Add accident injection (engine failure test)

---

**Author:** olliE (TrafficBrain bench)  
**Date:** 2024 (whenever Sam reads this)  
**Status:** 🚀 LET'S GO — building NOW
