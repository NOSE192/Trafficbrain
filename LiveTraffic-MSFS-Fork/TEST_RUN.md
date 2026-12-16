# Test Run Instructions

## What's ready:
1. ✅ LiveTraffic forked to `C:\Users\User\Music\MAFA\LiveTraffic-MSFS-Fork`
2. ✅ TrafficBrain source created: `src/sources/trafficbrain.js`
3. ✅ main.js modified to load TrafficBrain source
4. ✅ config.json updated: TrafficBrain enabled, ADS-B sources disabled

## Test procedure:

### 1. Start LiveTraffic (WITHOUT MSFS running)
```bash
cd C:\Users\User\Music\MAFA\LiveTraffic-MSFS-Fork
node src\main.js --dry --window=none
```

**What happens:**
- Runs in DRY mode (no simulator required)
- TrafficBrain generates 1 synthetic aircraft (TEST123)
- Aircraft state: parked → taxi (10s) → takeoff (70s) → climb → cruise
- Console logs position updates every 1 second

**Expected output:**
```
LiveTraffic MSFS 5.0.0 starting
Sources: TrafficBrain
TrafficBrain source: starting offline AI traffic generator
TrafficBrain synthetic: TEST123 starting taxi
TrafficBrain synthetic: TEST123 starting takeoff
TrafficBrain synthetic: TEST123 airborne
TrafficBrain synthetic: TEST123 cruise
```

### 2. Start LiveTraffic WITH MSFS (simulator test)
```bash
cd C:\Users\User\Music\MAFA\LiveTraffic-MSFS-Fork
.\start.bat
```

**What happens:**
- Connects to MSFS via SimConnect
- Spawns 1 synthetic aircraft (FSLTL A320 model)
- Aircraft executes: parked → taxi → takeoff → climb
- LiveTraffic motion system handles smooth interpolation, rotation, liftoff

**Expected:**
- Aircraft appears in MSFS at JFK (approximate)
- Taxis for ~60 seconds
- Takeoff roll, rotation at 145 kt, liftoff ~155 kt
- Smooth climb to 2000 ft
- NO TELEPORTS (smooth ground → air transition)

### 3. Check logs
Logs saved to: `C:\Users\User\Music\MAFA\LiveTraffic-MSFS-Fork\logs\<timestamp>\`

**Key files:**
- `main.log`: general log (source start, aircraft creation)
- `flights.jsonl`: per-aircraft position updates
- `sim.jsonl`: SimConnect events (spawn, position writes)
- `procedures.jsonl`: takeoff/landing procedures

**What to look for:**
- TrafficBrain source started
- Position updates arriving (1/sec)
- Aircraft spawned in MSFS
- Smooth takeoff (no altitude jumps)

## Next steps (if test successful):

### Phase 2: Connect TrafficBrain.Core C#
Replace synthetic fallback with real TrafficBrain data:

**Option A: JSON file bridge (recommended)**
1. TrafficBrain.Core writes: `C:\Users\User\Music\MAFA\trafficbrain-output.json`
2. Format:
```json
[
  {
    "hex": "12ABC3",
    "callsign": "DAL123",
    "registration": "N123DL",
    "type": "B738",
    "lat": 40.6413,
    "lon": -73.7781,
    "altFt": 14.0,
    "speedKts": 0,
    "heading": 90,
    "verticalSpeedFpm": 0,
    "onGround": true
  }
]
```
3. `trafficbrain.js` polls file every 1 second
4. LiveTraffic motion handles rest (interpolation, takeoff, landing)

**Option B: Named pipe / HTTP API**
(More complex, implement later if needed)

### Phase 3: Accident injection
Add accident types to JSON:
```json
{
  "hex": "12ABC3",
  "callsign": "DAL123",
  ...
  "accident": {
    "type": "engine_failure",
    "severity": "major",
    "timestamp": 1234567890
  }
}
```

Create `src/accidents.js` to modify flight paths in real-time.

---

## Troubleshooting

**"No traffic source enabled"**
- Check config.json: `sources.trafficbrain.enabled: true`

**"Cannot find module './sources/trafficbrain.js'"**
- File must be at: `C:\Users\User\Music\MAFA\LiveTraffic-MSFS-Fork\src\sources\trafficbrain.js`

**Aircraft not spawning in MSFS**
- Verify FSLTL models installed in Community folder
- Check logs/sim.jsonl for spawn errors
- Try different aircraft title in trafficbrain.js (line 160: type: 'A320')

**Teleports still happening**
- This is LiveTraffic motion system — should be fixed already
- Check logs/flights.jsonl for altitude jumps
- Report in logs if still occurring

---

## STATUS: READY TO TEST 🚀

Run test NOW:
```bash
cd C:\Users\User\Music\MAFA\LiveTraffic-MSFS-Fork
node src\main.js --dry --window=none
```

Bench waiting for test results, chef. 6767 absolute olliE! 🔥
