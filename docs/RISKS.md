# Known Risks & Mitigations

## High Priority (H0-H1)

### RISK-001: SimConnect Window Handle (IntPtr.Zero)
**Severity**: HIGH  
**Probability**: MEDIUM

**Problem**: Using `IntPtr.Zero` for SimConnect window handle may not receive messages in MSFS 2024.

**Symptoms**: Connected event fires, but no data arrives (`OnRecvSimobjectData` never called).

**Mitigation**:
1. Test in H0 — user position updates should appear in log every second
2. If no data: create real HWND with Win32 `CreateWindowEx`
3. Code marked with `// SUPUESTO` comment

**Status**: To be verified in H0 test.

---

### RISK-002: SimConnect SDK Path
**Severity**: HIGH  
**Probability**: LOW

**Problem**: Assumed SDK path `C:\MSFS 2024 SDK\SimConnect SDK\` may be incorrect on user's machine.

**Symptoms**: Build fails with "Could not find Microsoft.FlightSimulator.SimConnect.dll"

**Mitigation**:
1. Check actual SDK install path before first build
2. Document correct path in README
3. Add MSBuild property for custom SDK location

**Status**: User confirmed path exists.

---

### RISK-003: .NET 8 vs SimConnect Compatibility
**Severity**: MEDIUM  
**Probability**: LOW

**Problem**: MSFS 2024 SimConnect may require .NET 10 (JoinFS uses it).

**Symptoms**: Runtime COM errors, missing methods, type marshalling failures.

**Mitigation**:
1. Test H0 connection and data reads
2. If fails: upgrade to .NET 10 (ADR-001 override)
3. JoinFS uses .NET 10 but SDK docs don't mandate it

**Status**: To be verified in H0 test.

---

### RISK-004: AICreateNonATCAircraft Signature Change
**Severity**: HIGH  
**Probability**: MEDIUM

**Problem**: MSFS 2024 may have changed `AICreateNonATCAircraft` parameters vs FS2020.

**Symptoms**: Exception when calling spawn method in H1.

**Mitigation**:
1. Research SimConnect SDK docs before H1
2. Test with minimal case (spawn stationary aircraft)
3. Fallback: use `AICreateSimulatedObject` if needed (despite AI plan risks)

**Status**: To be verified before H1 coding starts.

---

## Medium Priority (H1-H3)

### RISK-005: Object Culling by Sim
**Severity**: MEDIUM  
**Probability**: MEDIUM

**Problem**: MSFS may despawn AI objects at unknown distance/count threshold.

**Symptoms**: Aircraft disappear before reaching despawn radius (60 NM).

**Mitigation**:
1. Log every `OnRecvEventObjectRemoved` to detect culling
2. Test with varying aircraft counts (10, 50, 100)
3. Reduce max simultaneous aircraft if culling observed

**Status**: To be measured in H1 testing.

---

### RISK-006: Frame Rate Insufficient for Smooth Movement
**Severity**: MEDIUM  
**Probability**: LOW

**Problem**: 30 Hz update rate may cause visible jitter on ground.

**Symptoms**: Aircraft "hop" when taxiing, especially on camera close-up.

**Mitigation**:
1. Measure actual frame time in H1
2. Increase to 60 Hz if tick time allows
3. Implement velocity interpolation (write accel vectors)

**Status**: To be measured in H1 testing.

---

### RISK-007: Ground Height Mismatch (Mesh Differences)
**Severity**: MEDIUM  
**Probability**: MEDIUM

**Problem**: Terrain elevation differs between MSFS installs (scenery add-ons).

**Symptoms**: Wheels sink into ground or float above on specific scenery.

**Mitigation**:
1. Implement JoinFS ground placement algorithm (weight ramp)
2. Read `STATIC_CG_TO_GROUND` per model
3. Allow per-model manual adjustment (config file)

**Status**: Algorithm studied, to be implemented in H1.

---

### RISK-008: Model Matching — Can't Query Sim in FS2024
**Severity**: MEDIUM  
**Probability**: MEDIUM

**Problem**: JoinFS says "ask sim for models" but doesn't document which API call.

**Symptoms**: H2 model catalog can't auto-discover installed FSLTL/AIG.

**Mitigation**:
1. Research SimConnect enumerations (ask SDK forum if needed)
2. Fallback: scan folders like FS2020 (parse aircraft.cfg files)
3. Manual JSON for first version (airlines.json, aircraft-types.json)

**Status**: To be researched before H2.

---

## Low Priority (H4+)

### RISK-009: Little Navmap DB Schema Change
**Severity**: LOW  
**Probability**: MEDIUM

**Problem**: Little Navmap may change SQLite schema for MSFS 2024.

**Symptoms**: H3 fails to read runway/parking data.

**Mitigation**:
1. Inspect actual DB schema before coding H3 (don't assume field names)
2. Document required Little Navmap version in README
3. Add schema version check on startup

**Status**: To be verified before H3.

---

### RISK-010: Apron Life Pro Integration Unknown
**Severity**: LOW  
**Probability**: HIGH

**Problem**: Don't know if Apron Life exposes API, how it handles AI objects, or who controls position during pushback.

**Symptoms**: H5 pushback detection fails or conflicts with Apron Life.

**Mitigation**:
1. H5 starts with **measurement mode** (read-only, log to CSV)
2. Analyze real pushback telemetry before writing detection logic
3. Contact Apron Life dev if needed (ask permission first)

**Status**: Deferred to H5. User will test measurement mode first.

---

### RISK-011: Runway Conflict Detection False Positives
**Severity**: LOW  
**Probability**: MEDIUM

**Problem**: Virtual aircraft (not in sim) may cause false runway conflicts.

**Symptoms**: H8 go-arounds triggered by ghosts, or real aircraft blocked.

**Mitigation**:
1. Only check materialized aircraft for runway occupancy
2. Virtual layer uses scheduled slots (pre-allocated times)
3. Live conflict resolution only for active objects

**Status**: Design pattern defined, to be implemented in H8.

---

### RISK-012: Performance Degradation with 100 Aircraft
**Severity**: LOW  
**Probability**: MEDIUM

**Problem**: 100 simultaneous aircraft may exceed CPU/GPU budget.

**Symptoms**: Frame rate drops below 30 FPS in sim, or our tick time > 33 ms.

**Mitigation**:
1. Measure tick time per aircraft in H1
2. LOD system designed for this (despawn distant aircraft)
3. Reduce max count in config if needed

**Status**: Design assumes viable, to be measured in H7.

---

## Mitigation Strategy Summary

| Risk | Detect When | Fallback Plan |
|------|-------------|---------------|
| RISK-001 | H0 test | Create real HWND |
| RISK-002 | Build time | Document SDK path |
| RISK-003 | H0 test | Upgrade to .NET 10 |
| RISK-004 | H1 test | Use AICreateSimulatedObject |
| RISK-005 | H1 test | Reduce max aircraft |
| RISK-006 | H1 test | Increase update rate |
| RISK-007 | H1 test | Implement ground placement |
| RISK-008 | H2 research | Scan folders manually |
| RISK-009 | H3 coding | Version check + docs |
| RISK-010 | H5 measurement | Contact dev or skip integration |
| RISK-011 | H8 test | Virtual slots only |
| RISK-012 | H7 test | Reduce max count |

---

**Rule**: If risk invalidates core assumption (e.g., kinematic control impossible), **STOP** and consult user before continuing.

**Updated**: 2024-12-13 (H0 completion)
