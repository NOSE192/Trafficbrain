// Per-aircraft position buffer and LiveTraffic-style interpolation.
//
// Like LiveTraffic, aircraft are displayed `bufferDelaySec` in the past, so the
// displayed time almost always lies between two real positions. Between those we
// fit a cubic Hermite curve whose end tangents follow the reported tracks, which
// gives smooth turns instead of straight polyline segments.
//
// The buffer holds raw ADS-B points plus synthetic ones:
//   'bridge'            start of a new segment at the displayed position after a data gap
//   'takeoff'/'landing' runway procedures (see procedures.js); raw points they replace are
//                       kept but marked `suppressed`
// On the ground the curve can be pulled onto the taxiway network (see snapSegment).
import {
    LocalFrame, trackVec, vecHeading, angleDiff, norm360, distanceM,
    clamp, lerp, rad, deg, MS_PER_KT, G,
} from './geo.js';
import { Polyline, roundCorners, PATH_RUNWAY } from './airport.js';
import fs from 'node:fs';
import path from 'node:path';
import { ROOT } from './config.js';

const MAX_EXTRAPOLATE_AIR_S = 30; // low (near airports): manoeuvring is likely, don't guess for long
const MAX_EXTRAPOLATE_CRUISE_S = 60; // high: steady flight, a damped extrapolation stays believable
const CRUISE_ALT_FT = 8000;
const MAX_HOLD_GROUND_S = 180;
const MAX_EXTRAPOLATE_GROUND_S = 3; // fast ground movement (roll) without a taxiway graph
const EXT_TURN_TAU_S = 8; // an extrapolated turn rate fades out with this time constant
const EXT_TURN_MAX = 3.5; // deg/s
const EXT_VS_TAU_S = 15; // ...and the vertical speed (levels off)
const TAXI_GRACE_S = 2; // taxiing without data: keep the speed this long, then brake...
const TAXI_DECEL = 0.7; // ...at this rate (m/s^2)
const TAXI_MAX_DECEL = 3; // hard limit when a runway holding point is close
const TAXI_FOLLOW_MAX_GS = 40; // kt: above this no graph following (take-off/landing roll)
const TAXI_FOLLOW_MAX_DIST = 35; // m: the last position must be this close to a taxiway
const HOLD_SHORT_EXTRA_M = 30; // stop this far before the runway edge
const AIR_FILTER_MIN_AGL_FT = 150; // above this the displayed pitch/bank targets are low-passed
const PITCH_FILTER_TAU_S = 4;
const BANK_FILTER_TAU_S = 1.5;
const CORRECTION_OMEGA = 0.6; // 1/s: natural frequency of the critically damped position correction
const MAX_SEGMENT_S = 120; // gaps longer than this are interpolated linearly
const KEEP_HISTORY_S = 30;
const MIN_SPACING_S = 2.0;
const SNAP_MAX_GS = 60; // above this (take-off/landing roll) no taxiway snapping
const PUSHBACK_MAX_GS = 5;
const PUSHBACK_MAX_M = 200; // a pushback never goes further than this
const PUSHBACK_MIN_STOP_S = 20; // ...and only starts after standing this long
const STOPPED_GS = 1.5; // below this on the ground the heading is frozen
const MIN_MOVE_M = 5; // ...and also when the segment moves less than this
const STILL_DEADBAND_M = 8; // a standing aircraft ignores position jitter within this of where it stands...
const STILL_FOLLOW_MS = 1; // ...beyond it creeps after the reports at most this fast (m/s)...
const STILL_HOLD_M = 40; // ...and only a jump beyond this moves it at once (glided by smoothPosition)
// Sources timestamp the same aircraft differently (measured: OpenSky 2-7 s behind adsb.fi,
// adsb.lol ~0.5 s). Interleaving them made airborne aircraft surge ahead and fall back, so
// per aircraft only the best source with data is used; the others just fill its gaps.
const SOURCE_RANK = { 'adsb.fi': 0, 'adsb.lol': 1, OpenSky: 2 };
const SOURCE_HOLD_S = 15; // ...other sources are used only in gaps of the best one longer than this
const BACKWARD_TOL_M = 20; // airborne: a new point may lie at most this far behind the displayed one

/** Pressure altitude (ft) -> true altitude (ft) for the given QNH (hPa). */
export function pressureToTrueAlt(pressAltFt, qnh) {
    if (!qnh || qnh < 900 || qnh > 1100) return pressAltFt;
    return pressAltFt + 145366.45 * (1 - (1013.25 / qnh) ** 0.190284);
}

function hermite(s) {
    const s2 = s * s;
    const s3 = s2 * s;
    return {
        h00: 2 * s3 - 3 * s2 + 1, h10: s3 - 2 * s2 + s, h01: -2 * s3 + 3 * s2, h11: s3 - s2,
        d00: 6 * s2 - 6 * s, d10: 3 * s2 - 4 * s + 1, d01: -6 * s2 + 6 * s, d11: 3 * s2 - 2 * s,
    };
}

let iataMap = null;
/** IATA -> ICAO airline codes (resources/airlines-iata.txt), loaded once. */
export function iataToIcao() {
    if (!iataMap) {
        iataMap = new Map();
        try {
            for (const raw of fs.readFileSync(path.join(ROOT, 'resources', 'airlines-iata.txt'), 'utf8').split(/\r?\n/)) {
                const [iata, icao] = raw.replace(/;.*$/, '').trim().split(/\s+/);
                if (iata && icao) iataMap.set(iata.toUpperCase(), icao.toUpperCase());
            }
        } catch {
            // table missing: ICAO callsigns only
        }
    }
    return iataMap;
}

/** Monotone-limited tangent for scalar Hermite interpolation. */
function limitSlope(m, d) {
    if (m === null || Math.sign(m) !== Math.sign(d)) return 0;
    return Math.sign(d) * Math.min(Math.abs(m), 3 * Math.abs(d));
}

/**
 * Distance/speed over time for an aircraft that keeps its speed `v0` for TAXI_GRACE_S and then
 * brakes to a stop. With a finite `limit` (m) it brakes earlier and harder to stop within it.
 */
function stopProfile(v0, limit) {
    let grace = TAXI_GRACE_S;
    let a = TAXI_DECEL;
    if (v0 * grace + (v0 * v0) / (2 * a) > limit) {
        grace = 0;
        a = clamp((v0 * v0) / (2 * Math.max(limit, 0.5)), TAXI_DECEL, TAXI_MAX_DECEL);
    }
    const tb = v0 / a;
    return {
        total: v0 * grace + (v0 * v0) / (2 * a),
        tStop: grace + tb,
        dist: t => (t <= grace ? v0 * t : v0 * grace + v0 * Math.min(t - grace, tb) - 0.5 * a * Math.min(t - grace, tb) ** 2),
        speed: t => (t <= grace ? v0 : Math.max(0, v0 - a * (t - grace))),
    };
}

export class Flight {
    constructor(hex) {
        this.hex = hex;
        this.callsign = null;
        this.reg = null;
        this.type = null;
        this.category = null;
        this.pos = [];
        this.version = 0;
        this.events = []; // take-off/landing events (for the pitch profile)
        this.rejected = 0;
        this.rejectStreak = 0;
        this.lastRejected = null;
        this.lastResult = null;
        this.lastHeading = null;
        this.sources = new Set();
        this._active = null;
    }

    get airline() {
        const cs = this.callsign ?? '';
        const m = /^([A-Z]{3})\d/.exec(cs);
        if (m) return m[1];
        // IATA form ("JL436"), unless the callsign is just the registration
        const i = /^([A-Z][A-Z0-9]|[0-9][A-Z])\d{1,4}[A-Z]?$/.exec(cs);
        if (i && cs.replace(/-/g, '') !== (this.reg ?? '').replace(/-/g, '')) return iataToIcao().get(i[1]) ?? null;
        return null;
    }

    get lastT() {
        const a = this.active();
        return a.length ? a[a.length - 1].t : 0;
    }

    get label() {
        return this.callsign || this.reg || this.hex;
    }

    /** Points used for interpolation (without suppressed raw points). */
    active() {
        this._active ??= this.pos.filter(p => !p.suppressed);
        return this._active;
    }

    /** Raw data points (plus bridges), including suppressed ones - for procedure detection. */
    rawPoints() {
        return this.pos.filter(p => !p.synthetic || p.synthetic === 'bridge');
    }

    changed() {
        this._active = null;
    }

    insertSorted(p) {
        let i = this.pos.length;
        while (i > 0 && this.pos[i - 1].t > p.t) i--;
        this.pos.splice(i, 0, p);
        this.changed();
    }

    /**
     * Adds a position. `minT` is the earliest acceptable timestamp: positions at or
     * before the time already being displayed would change the curve under the
     * aircraft and make it jump, so they are dropped (as LiveTraffic does).
     */
    add(r, minT = 0) {
        this.callsign = r.callsign ?? this.callsign;
        this.reg = r.reg ?? this.reg;
        this.type = r.type ?? this.type;
        this.category = r.category ?? this.category;
        this.sources.add(r.source);

        const rank = SOURCE_RANK[r.source] ?? 9;
        const p = {
            t: r.t, lat: r.lat, lon: r.lon,
            alt: r.altBaroFt, altGeom: r.altGeomFt,
            onGround: r.onGround, gs: r.gsKt, track: r.track, vs: r.vsFpm,
            src: r.source, rank,
        };

        this.lastResult = 'ok';
        // MLAT positions are much noisier: ignore them while the aircraft also sends ADS-B
        if (r.kind === 'adsb_icao') this.lastAdsbT = Math.max(this.lastAdsbT ?? 0, r.t);
        else if (r.kind === 'mlat') {
            if (this.lastAdsbT && r.t - this.lastAdsbT < 60) {
                this.lastResult = 'mlat ignored (ADS-B available)';
                return false;
            }
            // different networks compute different MLAT solutions (seen: 22 km apart) - stick to one
            if (this.mlatSource && this.mlatSource !== r.source && r.t - this.mlatSourceT < 60) {
                this.lastResult = `mlat ignored (using ${this.mlatSource})`;
                return false;
            }
        }
        const act = this.active();
        if (act.length && p.t <= minT) {
            this.lastResult = 'late (already displayed)';
            return false;
        }
        const better = this.pos.find(q => q.rank < rank && Math.abs(q.t - p.t) < SOURCE_HOLD_S);
        if (better) {
            this.lastResult = `secondary source ignored (${better.src} has data)`;
            return false;
        }

        let i = act.length;
        while (i > 0 && act[i - 1].t > p.t) i--;
        const prev = act[i - 1];
        const next = act[i];
        // Same report from several sources, or near-simultaneous reports from different
        // receivers (ADS-B vs MLAT): keep one, otherwise small offsets become zig-zags.
        const raw = this.rawPoints();
        if (raw.some(q => Math.abs(q.t - p.t) < MIN_SPACING_S)) {
            this.lastResult = 'duplicate / too close in time';
            return false;
        }
        // never change the segment the aircraft is currently flying (it would jump)
        if (prev && next && prev.t <= minT) {
            this.lastResult = 'inside current segment';
            return false;
        }
        // Plausibility is judged against the previous *data* point: synthetic take-off/landing
        // points are model output with their own timing and would reject good data.
        let ref = prev;
        for (let k = raw.length - 1; k >= 0; k--) {
            if (raw[k].t < p.t) {
                ref = raw[k];
                break;
            }
        }
        const bad = ref ? this.implausible(ref, p) : null;
        if (bad) {
            this.rejected++;
            const r0 = this.lastRejected;
            // Two consecutive points agreeing with each other but not with `ref`:
            // then `ref` was the outlier - accept both (or drop it if not yet displayed).
            if (r0 && r0.t < p.t && r0.t > (ref?.t ?? 0) && !this.implausible(r0, p)) {
                if (ref === prev && prev.t > minT && i === act.length && !prev.synthetic) this.pos.splice(this.pos.indexOf(prev), 1);
                this.insertSorted(r0);
                this.insertSorted(p);
                this.lastRejected = null;
                this.rejectStreak = 0;
                this.version++;
                this.lastResult = `accepted with previous rejected point (${bad})`;
                return true;
            }
            this.lastRejected = p;
            if (++this.rejectStreak < 6) {
                this.lastResult = `implausible: ${bad}`;
                return false;
            }
            this.lastResult = `accepted after 6 rejections (${bad})`;
        }
        this.rejectStreak = 0;
        this.lastRejected = null;
        // New data while we were extrapolating (or holding) past the last point: start the
        // new segment where the aircraft is actually displayed, so there is no jump at all.
        const ls = this.lastState;
        if (i === act.length && prev && ls && ls.T > prev.t + 0.5 && ls.T < p.t - 0.5 && ls.alt !== null) {
            // The extrapolation may have overshot a late (or slowing) report: flying back to it
            // would be visible, so wait for the next report ahead of the displayed position.
            if (!ls.onGround && !p.onGround && ls.heading !== null) {
                const [dx, dy] = new LocalFrame(ls.lat, ls.lon).toXY(p.lat, p.lon);
                const [ex, ey] = trackVec(ls.heading);
                const along = dx * ex + dy * ey;
                if (along < BACKWARD_TOL_M) {
                    this.lastResult = `behind displayed position (${Math.round(along)} m)`;
                    return false;
                }
            }
            this.insertSorted({
                t: ls.T, lat: ls.lat, lon: ls.lon, alt: null, altGeom: null, altTrue: ls.onGround ? null : ls.alt,
                onGround: ls.onGround, gs: ls.gs, track: ls.heading, vs: ls.vs, synthetic: 'bridge',
            });
            this.lastResult = 'ok (bridged from displayed position)';
        }
        this.insertSorted(p);
        // points of worse sources around it are replaced - unless already on screen
        const segEnd = this.active().find(q => q.t >= minT - 1)?.t ?? minT;
        const worse = this.pos.filter(q => !q.synthetic && q.rank > rank && q.t > segEnd && q !== p && Math.abs(q.t - p.t) < SOURCE_HOLD_S);
        if (worse.length) {
            this.pos = this.pos.filter(q => !worse.includes(q));
            this.changed();
            this.lastResult = `ok (replaced ${worse.length} point(s) of ${worse[0].src})`;
        }
        this.version++;
        if (r.kind === 'mlat') {
            this.mlatSource = r.source;
            this.mlatSourceT = r.t;
        }
        return true;
    }

    /** Returns a reason string if b cannot follow a, else null. */
    implausible(a, b) {
        const dt = b.t - a.t;
        if (dt <= 0) return 'non-increasing time';
        const kt = distanceM(a.lat, a.lon, b.lat, b.lon) / dt / MS_PER_KT;
        let maxKt = a.onGround && b.onGround ? 150 : 900;
        // movement must roughly match the reported ground speed
        if (a.gs !== null && b.gs !== null && dt < 60) maxKt = Math.min(maxKt, Math.max(a.gs, b.gs) * 1.5 + 40);
        if (kt > maxKt && dt < 300) return `implied speed ${Math.round(kt)} kt > ${Math.round(maxKt)} kt over ${dt.toFixed(1)} s`;
        // Airborne the aircraft must progress along its track at roughly its speed: a point that
        // lies behind (late timestamp, stale report) makes it fly back and forth.
        // Projected on the mean of both tracks, so turns (up to ~120 deg) are not affected.
        if (!a.onGround && !b.onGround && dt >= 1 && dt < 60 && a.track !== null && b.track !== null) {
            const [ax, ay] = trackVec(a.track);
            const [bx, by] = trackVec(b.track);
            const len = Math.hypot(ax + bx, ay + by);
            const gs = Math.min(a.gs ?? kt, b.gs ?? kt);
            if (len > 1 && gs > 60) {
                const [dx, dy] = new LocalFrame(a.lat, a.lon).toXY(b.lat, b.lon);
                const along = (dx * (ax + bx) + dy * (ay + by)) / len;
                const expect = gs * MS_PER_KT * dt;
                if (along < expect * 0.4 - 50) return `falls back along track: ${Math.round(along)} m instead of ~${Math.round(expect)} m over ${dt.toFixed(1)} s`;
            }
        }
        if (a.alt !== null && b.alt !== null && dt < 300) {
            const fpm = (Math.abs(b.alt - a.alt) / dt) * 60;
            if (fpm > 15000) return `implied vertical speed ${Math.round(fpm)} fpm`;
        }
        return null;
    }

    // ------------------------------------------------------------------ procedures

    /**
     * Remove the future part of all procedure edits (they get recomputed), except those of the
     * events in `keep` (records from this.events), which stay exactly as they are.
     */
    undoEvents(tEdit, keep = []) {
        const kept = new Set(keep.map(e => e.id));
        const before = this.pos.length;
        this.pos = this.pos.filter(p => !(p.t > tEdit && (p.synthetic === 'takeoff' || p.synthetic === 'landing') && !kept.has(p.ev)));
        let changed = this.pos.length !== before;
        for (const p of this.pos) {
            if (p.suppressed && p.t > tEdit && !kept.has(p.suppressedBy)) {
                delete p.suppressed;
                delete p.suppressedBy;
                changed = true;
            }
        }
        this.events = this.events.filter(e => e.tKey <= tEdit || kept.has(e.id));
        if (changed) this.changed();
    }

    applyEvent(ev, tEdit) {
        const rec = {
            id: (this.eventSeq = (this.eventSeq ?? 0) + 1),
            kind: ev.kind, tKey: ev.tKey, tLO: ev.tLO, tRoll: ev.tRoll, rotPitch: ev.rotPitch, rotTime: ev.rotTime,
            tTD: ev.tTD, tEnd: ev.tEnd, flare: ev.flare, runway: ev.runway,
            forced: ev.forced, trigger: ev.trigger, taxi: ev.taxi, tStop: ev.tStop, tDataEnd: ev.tDataEnd, tRemove: ev.tRemove,
            anchorT: ev.anchor?.t,
            // from here on the aircraft is displayed on the modelled path
            tStart: Math.min(ev.anchor?.t ?? Infinity, ev.points[0]?.t ?? Infinity),
        };
        for (const p of ev.suppress) {
            if (p.t > tEdit) {
                p.suppressed = ev.kind;
                p.suppressedBy = rec.id;
            }
        }
        this.changed();
        for (const p of ev.points) {
            if (p.t <= tEdit + 0.5) continue;
            // keep a minimum spacing to remaining points
            const act = this.active();
            if (act.some(q => Math.abs(q.t - p.t) < 1)) continue;
            p.ev = rec.id;
            this.insertSorted(p);
        }
        this.events = this.events.filter(e => !(e.kind === ev.kind && Math.abs(e.tKey - ev.tKey) < 120));
        this.events.push(rec);
    }

    /** Drop positions no longer needed for display time T. */
    prune(T) {
        const act = this.active();
        let j = act.length - 1;
        while (j > 0 && act[j].t > T) j--;
        const cut = Math.min(T - KEEP_HISTORY_S, act[Math.max(0, j - 1)]?.t ?? T);
        const before = this.pos.length;
        this.pos = this.pos.filter(p => p.t >= cut);
        this.events = this.events.filter(e => Math.max(e.tRemove ?? 0, e.tEnd ?? e.tTD ?? e.tLO ?? 0) > T - 120);
        if (this.pos.length !== before) this.changed();
    }

    /** True if data is too old to keep showing the aircraft at display time T. */
    isStale(T) {
        const act = this.active();
        if (!act.length) return true;
        const last = act[act.length - 1];
        const over = T - last.t;
        if (last.onGround) return over > MAX_HOLD_GROUND_S;
        return over > (last.alt !== null && last.alt > CRUISE_ALT_FT ? MAX_EXTRAPOLATE_CRUISE_S : MAX_EXTRAPOLATE_AIR_S);
    }

    /**
     * On the ground and no data for longer than MAX_HOLD_GROUND_S of unlagged display time `T0`.
     * isStale() uses the own playback time, which a queue delay holds back: an aircraft that
     * switched its transponder off while waiting behind traffic would otherwise stay forever.
     */
    isGhost(T0) {
        const act = this.active();
        const last = act[act.length - 1];
        return !!last?.onGround && T0 - last.t > MAX_HOLD_GROUND_S;
    }

    /** Time of the newest real (not synthetic) data point. */
    lastRawT() {
        let t = 0;
        for (const p of this.pos) if (!p.synthetic && p.t > t) t = p.t;
        return t;
    }

    /** A forced landing that has come to its stop and whose hold time is over (no newer data). */
    forcedLandingDone(T) {
        const e = this.events.find(x => x.forced && x.tRemove !== null && x.tRemove !== undefined);
        return !!e && T >= e.tRemove && this.lastRawT() <= Math.max(e.tStop, e.tDataEnd ?? 0);
    }

    canShow(T) {
        const act = this.active();
        return act.length > 0 && act[0].t <= T && !this.isStale(T);
    }

    /** Just after a modelled lift-off the aircraft is legitimately a few feet above the runway. */
    inLiftoff(T) {
        return this.events.some(e => e.kind === 'takeoff' && T >= e.tLO && T < e.tLO + 10);
    }

    /** Seconds from display time T to the touchdown of a planned landing (negative just after it), or null. */
    touchdownIn(T) {
        for (const e of this.events) if (e.kind === 'landing' && e.tTD !== undefined && T <= e.tTD + 60) return e.tTD - T;
        return null;
    }

    /** Current flight phase for UI/diagnostics. */
    phaseAt(T, st) {
        for (const e of this.events) {
            if (e.kind === 'takeoff' && T >= e.tRoll - 5 && T <= e.tLO + 30) return T < e.tLO ? 'takeoff roll' : 'initial climb';
            if (e.kind === 'landing' && T >= e.tTD - 90 && T <= e.tTD + 60) return T < e.tTD ? 'final' : 'roll-out';
            if (e.forced && e.tStop && T > e.tTD + 60) return T < e.tStop ? 'taxi' : 'stopped';
        }
        if (!st) return null;
        if (st.onGround) return st.gs < 1 ? 'parked' : st.pushback ? 'pushback' : 'taxi';
        if (st.agl !== null && st.agl !== undefined && st.agl < 3000) return st.vs < 0 ? 'approach' : 'departure';
        return st.vs > 500 ? 'climb' : st.vs < -500 ? 'descent' : 'cruise';
    }

    // ------------------------------------------------------------------ interpolation

    /**
     * Interpolated state at display time T.
     * env: { qnh, groundFt, ground } - groundFt is the altitude (ft MSL) at which this
     * aircraft sits on the ground in the sim (terrain + gear offset), or null;
     * ground = { airports, k } enables taxiway snapping with strength k (0..1).
     */
    stateAt(T, env) {
        const P = this.active();
        if (!P.length || P[0].t > T) return null;

        let i = P.length - 1;
        while (i > 0 && P[i].t > T) i--;
        const p0 = P[i];
        const p1 = P[i + 1];

        const st = p1 ? this.interpolate(p0, p1, T, env) : this.extrapolate(p0, T, env, P[i - 1]);
        if (!st) return null;
        // diagnostics: which segment we are on and the altitude before ground clamping
        st.seg = { t0: p0.t, t1: p1?.t ?? null, idx: i, n: P.length, extrap: !p1, k0: p0.synthetic ?? 'raw', k1: p1?.synthetic ?? (p1 ? 'raw' : null) };
        st.altRaw = st.alt;

        // ground clamping
        if (env.groundFt !== null && env.groundFt !== undefined) {
            if (st.onGround || st.alt < env.groundFt) st.alt = env.groundFt;
            st.agl = st.alt - env.groundFt;
            // ADS-B often keeps saying "airborne" during the roll: at ground level it is on the ground
            if (st.agl < 3 && !st.onGround && !this.inLiftoff(T)) st.onGround = true;
        } else {
            st.agl = st.onGround ? 0 : null;
        }

        this.holdStill(st, T);
        if (st.heading === null) st.heading = this.lastHeading ?? p0.track ?? 0;
        this.lastHeading = st.heading;
        st.pitch = this.pitchAt(T, st);
        st.phase = this.phaseAt(T, st);
        if (st.seg.extrap) this.lastState = { ...st, T };
        else this.lastState = null;
        return st;
    }

    /**
     * A standing aircraft stays where it stopped. Its heading is already frozen (interpolate), but
     * the position still followed the ADS-B jitter of a stopped transponder (~1 m, some 15-25 m)
     * wherever no parking spot holds it: at a holding point, in a queue, without a taxiway graph.
     * Some transponders report 0 kt while the aircraft creeps forward in a queue (seen: BAW894 at
     * EGLL, 17 m in 30 s): beyond the jitter deadband the anchor follows slowly instead of
     * holding back until a big jump. When the aircraft really moves off, smoothPosition glides
     * it from the anchor back onto its track.
     */
    holdStill(st, T) {
        if (!st.onGround || !st.still || st.pushback) {
            this.stillAt = null;
            return;
        }
        const a = this.stillAt;
        const d = a ? distanceM(a.lat, a.lon, st.lat, st.lon) : Infinity;
        if (d > STILL_HOLD_M) {
            this.stillAt = { lat: st.lat, lon: st.lon, T };
            return;
        }
        if (d > STILL_DEADBAND_M) {
            const step = Math.min(d - STILL_DEADBAND_M, STILL_FOLLOW_MS * clamp(T - a.T, 0, 1));
            const f = new LocalFrame(a.lat, a.lon);
            const [x, y] = f.toXY(st.lat, st.lon);
            [a.lat, a.lon] = f.toLatLon((x / d) * step, (y / d) * step);
        }
        a.T = T;
        st.lat = a.lat;
        st.lon = a.lon;
        st.curveGs = 0;
    }

    /**
     * States at T, T+step ... T+horizon for looking ahead (ground separation). The display
     * bookkeeping that stateAt keeps between frames is restored afterwards.
     */
    predict(T, step, horizon, env) {
        const keep = [this.lastHeading, this.lastState, this.parkSpot, this.stoppedAt, this.pushback, this.stillAt && { ...this.stillAt }];
        const out = [];
        try {
            for (let k = 0; k * step <= horizon; k++) {
                const t = T + k * step;
                const st = this.stateAt(t, env);
                if (!st) break;
                out.push({ t, lat: st.lat, lon: st.lon, heading: st.heading, gs: st.curveGs ?? st.gs, onGround: st.onGround, pushback: st.pushback });
            }
        } finally {
            [this.lastHeading, this.lastState, this.parkSpot, this.stoppedAt, this.pushback, this.stillAt] = keep;
        }
        return out;
    }

    altOf(p, env) {
        if (p.onGround) return env.groundFt ?? null;
        if (p.aglFt !== undefined && p.aglFt !== null) {
            const base = env.groundFt ?? (p.fieldFt !== undefined ? p.fieldFt + 8 : null);
            return base === null ? null : base + p.aglFt;
        }
        if (p.altTrue !== undefined && p.altTrue !== null) return p.altTrue;
        if (p.alt !== null) return pressureToTrueAlt(p.alt, env.qnh);
        return p.altGeom;
    }

    interpolate(p0, p1, T, env) {
        const dt = p1.t - p0.t;
        const s = clamp((T - p0.t) / dt, 0, 1);
        const onGround = p0.onGround && p1.onGround;

        // --- horizontal ---
        const f = new LocalFrame(p0.lat, p0.lon);
        const [x1, y1] = f.toXY(p1.lat, p1.lon);
        const chord = Math.hypot(x1, y1);
        let x, y, heading, gs;

        if (chord < 3 || dt > MAX_SEGMENT_S) {
            x = x1 * s;
            y = y1 * s;
            heading = chord < 3 ? null : vecHeading(x1, y1);
            gs = chord / dt / MS_PER_KT;
        } else {
            const cdir = [x1 / chord, y1 / chord];
            // Tangent = reported velocity over the segment, so speed changes (take-off roll,
            // landing roll-out) are reproduced; limited relative to the chord to avoid loops.
            // Airborne the limits are tight: a tangent much longer than the chord makes the
            // aircraft race at the segment ends and crawl in the middle (seen as surging), and a
            // track far off the chord makes it swing sideways - there the chord direction wins.
            const [lo, hi, minDot] = onGround ? [0.5, 1.5, 0.2] : [0.85, 1.2, 0.7];
            const tan = p => {
                let dir = cdir;
                if (p.track !== null) {
                    const v = trackVec(p.track);
                    const dot = v[0] * cdir[0] + v[1] * cdir[1];
                    if (dot > minDot) dir = v;
                    else if (!onGround && dot > 0) {
                        // blend towards the chord instead of switching abruptly
                        const w = dot / minDot;
                        const bx = cdir[0] + (v[0] - cdir[0]) * w;
                        const by = cdir[1] + (v[1] - cdir[1]) * w;
                        const l = Math.hypot(bx, by) || 1;
                        dir = [bx / l, by / l];
                    }
                }
                const mag = p.gs === null ? chord : clamp(p.gs * MS_PER_KT * dt, lo * chord, hi * chord);
                return [dir[0] * mag, dir[1] * mag];
            };
            const t0 = tan(p0);
            const t1 = tan(p1);
            const h = hermite(s);
            x = h.h10 * t0[0] + h.h01 * x1 + h.h11 * t1[0];
            y = h.h10 * t0[1] + h.h01 * y1 + h.h11 * t1[1];
            const vx = h.d10 * t0[0] + h.d01 * x1 + h.d11 * t1[0];
            const vy = h.d10 * t0[1] + h.d01 * y1 + h.d11 * t1[1];
            heading = vecHeading(vx, vy);
            gs = Math.hypot(vx, vy) / dt / MS_PER_KT;
        }
        // speed along the curve (used to keep the displayed position continuous)...
        const curveGs = gs;
        // ...and for pitch/bank/systems the reported speeds, which are steadier than the derivative
        if (p0.gs !== null && p1.gs !== null && chord >= 3) gs = lerp(p0.gs, p1.gs, s);
        let [lat, lon] = f.toLatLon(x, y);

        // A standing aircraft's ADS-B position jitters by ~1 m; the direction of that jitter is
        // meaningless, so on the ground the heading only follows real movement.
        // A reported speed of ~0 at both ends wins over position jumps: some parked aircraft
        // jump by 15-25 m between reports (seen: N996JL at KJFK), which looked like 2-3 kt.
        const reportedStill = p0.gs !== null && p1.gs !== null && Math.max(p0.gs, p1.gs) < 1;
        const moving = !onGround || (!reportedStill && chord >= MIN_MOVE_M && Math.max(curveGs, gs ?? 0) >= STOPPED_GS);
        if (onGround && moving && gs > 3) this.parkSpot = null; // left the parking spot

        // --- taxiway snapping ---
        let snap = null;
        let pushback = false;
        if (onGround && env.ground?.k > 0 && Math.max(p0.gs ?? 0, p1.gs ?? 0) < SNAP_MAX_GS && !p0.synthetic?.match?.(/takeoff|landing/)) {
            snap = this.snapSegment(p0, p1, s, lat, lon, heading, env.ground, moving);
            if (snap) {
                lat = snap.lat;
                lon = snap.lon;
                heading = snap.heading ?? heading;
            }
        }
        if (!moving && !snap?.info?.parking) heading = null; // keep the last heading (see stateAt)

        // Standing-still bookkeeping: a pushback can only start after the aircraft stood at a spot
        // (cleared below, after the pushback check, once it moves forward).
        if (onGround && !moving) this.stoppedAt ??= T;

        // Pushback: slow movement opposite to where the nose points - but only as a limited
        // manoeuvre starting from a standstill. (Unrestricted, one reversed frame made aircraft
        // taxi backwards for minutes, since the next frame compared against the reversed nose.)
        if (onGround && moving && heading !== null && this.lastHeading !== null) {
            const reversed = Math.abs(angleDiff(this.lastHeading, heading)) > 135;
            const pb = this.pushback;
            if (pb) {
                const far = distanceM(pb.lat, pb.lon, lat, lon) > PUSHBACK_MAX_M;
                if (reversed && gs <= PUSHBACK_MAX_GS && !far) pushback = true;
                else this.pushback = null;
            } else if (reversed && gs <= PUSHBACK_MAX_GS && this.stoppedAt !== null && T - this.stoppedAt >= PUSHBACK_MIN_STOP_S) {
                this.pushback = { t: T, lat, lon };
                pushback = true;
            }
            if (pushback) heading = norm360(heading + 180);
        }
        if (onGround && !moving && this.pushback) this.pushback = null; // stopped: pushback complete
        if (moving && !this.pushback) this.stoppedAt = null;

        // --- vertical ---
        let a0 = this.altOf(p0, env);
        let a1 = this.altOf(p1, env);
        if (a0 === null) a0 = a1;
        if (a1 === null) a1 = a0;
        let alt = null;
        let vs = 0;
        if (a0 !== null) {
            const d = a1 - a0;
            // small steps linearly (ADS-B altitude comes in 25 ft steps) - but not the modelled final
            // approach and flare, whose points are close together and carry their own sink rate
            const modelled = p0.synthetic === 'landing' || p1.synthetic === 'landing';
            if (Math.abs(d) < 15 && !(modelled && !p0.onGround)) {
                alt = lerp(a0, a1, s);
                vs = (d / dt) * 60;
            } else {
                // ground ends get a zero slope: gives a flare on landing and a smooth start of the climb
                const m0 = limitSlope(p0.onGround ? 0 : p0.vs === null ? d : (p0.vs / 60) * dt, d);
                // (a modelled touchdown arrives with its sink rate, tdVs, see procedures.js)
                const m1 = limitSlope(p1.onGround ? (p1.tdVs ?? 0) / 60 * dt : p1.vs === null ? d : (p1.vs / 60) * dt, d);
                const h = hermite(s);
                alt = h.h00 * a0 + h.h10 * m0 + h.h01 * a1 + h.h11 * m1;
                vs = ((h.d00 * a0 + h.d10 * m0 + h.d01 * a1 + h.d11 * m1) / dt) * 60;
            }
        }
        // alt stays null only on the ground while the sim hasn't told us the ground elevation yet
        if (alt === null && !onGround) return null;

        return { lat, lon, alt, heading, gs, curveGs, vs, onGround, still: onGround && !moving, pushback, snap: snap?.info ?? null, turnRate: this.turnRateAt(p0, p1) };
    }

    /** Taxiway position of a data point (cached on the point). */
    snapPoint(p, ap) {
        if (p.snapAp === ap.icao) return p.snap;
        const g = ap.graph;
        const [x, y] = ap.frame.toXY(p.lat, p.lon);
        let snap = null;
        if ((p.gs ?? 0) < 1) {
            // Stay on the spot the aircraft already parked at: jittering positions must not make
            // it hop between neighbouring spots (each with its own heading).
            let pk = null;
            const ps = this.parkSpot?.icao === ap.icao ? this.parkSpot : null;
            const sticky = ps ? g.nodes[ps.node] : null;
            if (sticky) {
                const d = Math.hypot(sticky.x - x, sticky.y - y);
                if (d <= Math.max(sticky.radius ?? 0, 25) + 25) pk = { node: ps.node, dist: d, ...sticky };
            }
            pk ??= g.nearestParking(x, y, 35);
            const edge = pk ? g.adj[pk.node][0] : undefined;
            if (pk && edge !== undefined) {
                const e = g.edges[edge];
                let ph;
                if (ps && ps.node === pk.node) ph = ps.heading;
                else {
                    // parking heading: of the two orientations, take the one closest to how the aircraft arrived
                    const ref = this.lastHeading ?? p.track;
                    ph = pk.heading;
                    if (ref !== null && ref !== undefined && Math.abs(angleDiff(ph, ref)) > 90) ph = norm360(ph + 180);
                    this.parkSpot = { icao: ap.icao, node: pk.node, heading: ph };
                }
                snap = { edge, t: e.a === pk.node ? 0 : 1, x: pk.x, y: pk.y, dist: pk.dist, parking: true, parkHeading: ph };
            }
        }
        snap ??= g.snap(x, y, (p.gs ?? 0) > 3 ? p.track : null, 45);
        p.snap = snap;
        p.snapAp = ap.icao;
        return snap;
    }

    /**
     * Pulls the live ground position towards the taxiway network: the aircraft follows
     * the shortest taxi route between the snapped data points; `k` (0..1) blends between
     * the live position (0) and the exact centreline (1).
     */
    snapSegment(p0, p1, s, lat, lon, heading, ground, moving) {
        const ap = ground.airports.graphAt(p0.lat, p0.lon);
        if (!ap) return null;
        const g = ap.graph;
        const sp0 = this.snapPoint(p0, ap);
        const sp1 = this.snapPoint(p1, ap);
        if (!sp0 || !sp1) return null;
        const k = clamp(ground.k, 0, 1);
        const [lx, ly] = ap.frame.toXY(lat, lon);

        let route = p1.routeFrom === p0 && p1.routeAp === ap.icao ? p1.route : undefined;
        if (route === undefined) {
            const poly = g.route(sp0, sp1);
            const chord = Math.hypot(sp1.x - sp0.x, sp1.y - sp0.y);
            route = poly ? new Polyline(roundCorners(poly)) : null;
            if (route && route.length > chord * 3 + 150) route = null;
            p1.route = route;
            p1.routeFrom = p0;
            p1.routeAp = ap.icao;
        }
        if (!route) return null;

        // Progress along the route: cubic Hermite in the distance, with the reported speeds as end
        // slopes. The speed is then continuous across segment joins (a route whose length does not
        // match speed x time used to change speed abruptly at every report) and starts/ends at
        // standstill when the aircraft does.
        const dtSeg = p1.t - p0.t;
        const L = route.length;
        let u = s;
        if (p0.gs !== null && p1.gs !== null && dtSeg > 0 && L > 0.5) {
            const slope = v => (v < 0.5 ? 0 : clamp(v * MS_PER_KT * dtSeg, 0.4 * L, 1.5 * L));
            const h = hermite(s);
            u = clamp((h.h10 * slope(p0.gs) + h.h01 * L + h.h11 * slope(p1.gs)) / L, 0, 1);
        }
        const rp = route.at(u * route.length);
        const atGate = !moving && sp0.parking && sp1.parking && route.length < MIN_MOVE_M;
        // standing at the gate: exactly on the spot and with its heading (no live jitter there)
        const kk = atGate ? 1 : k;
        const x = rp.x + (lx - rp.x) * (1 - kk);
        const y = rp.y + (ly - rp.y) * (1 - kk);
        const [slat, slon] = ap.frame.toLatLon(x, y);

        let hdg = heading;
        if (atGate) {
            hdg = sp0.parkHeading;
        } else if (moving && route.length >= MIN_MOVE_M && rp.heading !== null &&
            (heading === null || Math.abs(angleDiff(heading, rp.heading)) <= 100)) {
            // taxiing: follow the taxiway direction - unless it contradicts the real movement
            // (a snapped end point slightly behind the aircraft makes the route start backwards)
            hdg = heading === null ? rp.heading : norm360(heading + angleDiff(heading, rp.heading) * k);
        }
        return {
            lat: slat, lon: slon, heading: hdg,
            info: { icao: ap.icao, k, dev: Math.round(Math.hypot(lx - rp.x, ly - rp.y) * 10) / 10, route: Math.round(route.length), parking: atGate, snapDist0: Math.round(sp0.dist ?? 0) },
        };
    }

    extrapolate(p, T, env, prev) {
        const dtx = T - p.t;
        const alt0 = this.altOf(p, env);
        if (alt0 === null && !p.onGround) return null;
        // Without reported speed/track (typical for MLAT) derive them from the previous point.
        let gsKt = p.gs;
        let track = p.track;
        if ((gsKt === null || track === null) && prev && p.t - prev.t < 60) {
            const fr = new LocalFrame(prev.lat, prev.lon);
            const [dx, dy] = fr.toXY(p.lat, p.lon);
            gsKt ??= Math.hypot(dx, dy) / (p.t - prev.t) / MS_PER_KT;
            track ??= vecHeading(dx, dy);
        }
        const moving = !p.onGround || (gsKt ?? 0) > 3;
        if (!moving || gsKt === null) {
            let lat = p.lat;
            let lon = p.lon;
            // standing: keep the nose where it was (the reported track of a stopped aircraft is noise)
            let heading = this.lastHeading ?? track;
            // parked: stand exactly on the parking spot
            if (p.onGround && env.ground?.k > 0) {
                const ap = env.ground.airports.graphAt(p.lat, p.lon);
                const sp = ap ? this.snapPoint(p, ap) : null;
                if (sp?.parking) {
                    [lat, lon] = ap.frame.toLatLon(sp.x, sp.y);
                    heading = sp.parkHeading;
                }
            }
            return { lat, lon, alt: alt0, heading, gs: 0, vs: 0, onGround: p.onGround, still: p.onGround, turnRate: 0 };
        }
        track ??= this.lastHeading ?? 0;
        if (p.onGround) return this.extrapolateGround(p, dtx, env, gsKt, track, alt0);

        // Airborne: dead reckoning that keeps the turn the aircraft was in but lets it fade out
        // (a straight line from a turning aircraft leaves its real path at once - the "UFO"
        // effect), and levels off the climb/descent.
        let omega = 0;
        if (prev && !prev.onGround && prev.track !== null && p.track !== null && p.t - prev.t >= 1 && p.t - prev.t < 40) {
            omega = clamp(angleDiff(prev.track, p.track) / (p.t - prev.t), -EXT_TURN_MAX, EXT_TURN_MAX);
            if (Math.abs(omega) < 0.1) omega = 0;
        }
        const v = gsKt * MS_PER_KT;
        const steps = Math.max(1, Math.min(40, Math.ceil(dtx / 1.5)));
        const h = dtx / steps;
        let x = 0;
        let y = 0;
        for (let k = 0; k < steps; k++) {
            const tm = (k + 0.5) * h;
            const hd = rad(track + omega * EXT_TURN_TAU_S * (1 - Math.exp(-tm / EXT_TURN_TAU_S)));
            x += Math.sin(hd) * v * h;
            y += Math.cos(hd) * v * h;
        }
        const fade = Math.exp(-dtx / EXT_TURN_TAU_S);
        const heading = norm360(track + omega * EXT_TURN_TAU_S * (1 - fade));
        const [lat, lon] = new LocalFrame(p.lat, p.lon).toLatLon(x, y);
        const vs0 = clamp(p.vs ?? 0, -3000, 3000);
        const vsFade = Math.exp(-dtx / EXT_VS_TAU_S);
        return {
            lat, lon, alt: alt0 === null ? null : alt0 + (vs0 / 60) * EXT_VS_TAU_S * (1 - vsFade),
            heading, gs: gsKt, vs: vs0 * vsFade, onGround: false, turnRate: omega * fade,
        };
    }

    /**
     * Taxiing aircraft without fresh data: keep going along the taxiway it is on (at junctions
     * the straightest continuation), brake smoothly and stop on the centreline - at the latest
     * before a runway it has not entered yet (holding point).
     */
    extrapolateGround(p, dtx, env, gsKt, track, alt0) {
        const v0 = gsKt * MS_PER_KT;
        const ap = gsKt < TAXI_FOLLOW_MAX_GS && env.ground?.k > 0 ? env.ground.airports.graphAt(p.lat, p.lon) : null;
        const ahead = ap ? this.groundAhead(p, ap, track, v0) : null;
        if (!ahead) {
            // no graph (or a fast roll): straight on for a few seconds, then stand
            const stopped = dtx > MAX_EXTRAPOLATE_GROUND_S;
            const tx = stopped ? MAX_EXTRAPOLATE_GROUND_S : dtx;
            const [ex, ey] = trackVec(track);
            const [lat, lon] = new LocalFrame(p.lat, p.lon).toLatLon(ex * v0 * tx, ey * v0 * tx);
            return { lat, lon, alt: alt0, heading: track, gs: stopped ? 0 : gsKt, vs: 0, onGround: true, turnRate: 0 };
        }
        const prof = ahead.profile;
        const s = Math.min(prof.dist(dtx), ahead.path.length);
        const rp = ahead.path.at(s);
        const done = s >= ahead.path.length - 0.01 || dtx >= prof.tStop;
        const k = clamp(env.ground.k, 0, 1);
        const [lat, lon] = ap.frame.toLatLon(rp.x + ahead.off[0] * (1 - k), rp.y + ahead.off[1] * (1 - k));
        return {
            lat, lon, alt: alt0, heading: rp.heading ?? track, gs: done ? 0 : prof.speed(dtx) / MS_PER_KT,
            vs: 0, onGround: true, turnRate: 0,
        };
    }

    /** Path ahead of a taxiing data point and the braking profile along it (cached on the point). */
    groundAhead(p, ap, track, v0) {
        if (p.ahead !== undefined && p.aheadAp === ap.icao) return p.ahead;
        p.aheadAp = ap.icao;
        p.ahead = null;
        const sp = this.snapPoint(p, ap);
        if (!sp || sp.parking || (sp.dist ?? 0) > TAXI_FOLLOW_MAX_DIST) return null;
        const g = ap.graph;
        const natural = stopProfile(v0, Infinity);
        const w = this.walkGraph(g, sp, track, natural.total + 10);
        const prof = Number.isFinite(w.limit) ? stopProfile(v0, w.limit) : natural;
        const [px, py] = ap.frame.toXY(p.lat, p.lon);
        p.ahead = { path: new Polyline(roundCorners(w.pts)), profile: prof, off: [px - sp.x, py - sp.y] };
        return p.ahead;
    }

    /**
     * Polyline of about `need` metres along the graph from snap `sp` in the direction of `track`
     * (shorter at a dead end or a parking spot). `limit` = distance within which the aircraft must
     * have stopped: before the edge of a runway that the path would enter from a taxiway.
     */
    walkGraph(g, sp, track, need) {
        const e0 = g.edges[sp.edge];
        const fwd = Math.abs(angleDiff(g.edgeHeading(e0), track)) <= 90;
        let eid = sp.edge;
        let node = fwd ? e0.b : e0.a;
        let head = fwd ? g.edgeHeading(e0) : norm360(g.edgeHeading(e0) + 180);
        const pts = [[sp.x, sp.y], [g.nodes[node].x, g.nodes[node].y]];
        let len = Math.hypot(g.nodes[node].x - sp.x, g.nodes[node].y - sp.y);
        let limit = Infinity;
        for (let guard = 0; len < need && guard < 40; guard++) {
            const n = g.nodes[node];
            if (n.kind === 'parking') break;
            let best = null;
            for (const id of g.adj[node]) {
                if (id === eid) continue;
                const e = g.edges[id];
                const other = e.a === node ? e.b : e.a;
                const on = g.nodes[other];
                if (on.kind === 'parking') continue; // never drive into a stand on a guess
                const oh = vecHeading(on.x - n.x, on.y - n.y);
                const d = Math.abs(angleDiff(head, oh));
                if (!best || d < best.d) best = { id, e, other, on, oh, d };
            }
            if (!best || best.d > 100) break;
            if (best.e.type === PATH_RUNWAY && g.edges[eid].type !== PATH_RUNWAY) {
                limit = Math.max(0, len - clamp(best.e.width ?? 45, 20, 60) / 2 - HOLD_SHORT_EXTRA_M);
                break;
            }
            pts.push([best.on.x, best.on.y]);
            len += best.e.len;
            eid = best.id;
            node = best.other;
            head = best.oh;
        }
        return { pts, limit };
    }

    /** Turn rate (deg/s) over a segment, from the change of track between its ends. */
    turnRateAt(p0, p1) {
        if (p0.track === null || p1.track === null || p0.onGround) return 0;
        const dt = p1.t - p0.t;
        if (dt <= 0 || dt > MAX_SEGMENT_S) return 0;
        return clamp(angleDiff(p0.track, p1.track) / dt, -6, 6);
    }

    /** Pitch from the flight path, overridden around take-off rotation and landing flare. */
    pitchAt(T, st) {
        let pitch = 0;
        if (!st.onGround) {
            const gsMs = Math.max(st.gs, 60) * MS_PER_KT;
            const fpa = deg(Math.atan2((st.vs / 60) * 0.3048, gsMs));
            const aoa = clamp(5 - (st.gs - 130) / 40, 1.5, 6);
            pitch = clamp(fpa + aoa, -8, 18);
        }
        for (const e of this.events) {
            if (e.kind === 'takeoff') {
                // rotation: 60% of it on the ground, then hold and blend into the climb pitch
                const t0 = e.tLO - e.rotTime * 0.6;
                const t1 = e.tLO + e.rotTime * 0.4;
                if (T >= e.tRoll - 5 && T < t0) return 0;
                if (T >= t0 && T <= t1) return (e.rotPitch * (T - t0)) / (t1 - t0);
                if (T > t1 && T < t1 + 8) return lerp(e.rotPitch, pitch, (T - t1) / 8);
            } else if (e.kind === 'landing') {
                // flare over the last 5 s, then lower the nose within 4 s after touchdown
                const tdPitch = 2 + e.flare;
                if (T >= e.tTD - 5 && T <= e.tTD) return lerp(pitch, tdPitch, 1 - (e.tTD - T) / 5);
                if (T > e.tTD && T < e.tTD + 4) return tdPitch * (1 - (T - e.tTD) / 4);
            }
        }
        return pitch;
    }
}

/** Target bank angle (deg, right wing down positive) for a coordinated turn. */
export function bankFor(st) {
    if (st.onGround || !st.turnRate) return 0;
    const v = Math.max(st.gs, 60) * MS_PER_KT;
    return clamp(deg(Math.atan((v * rad(st.turnRate)) / G)), -30, 30);
}

// Flap settings by speed on the approach (airliner-like: 1 / 2 / 3 / full) and after take-off.
const APPROACH_FLAPS = [[150, 1], [165, 0.75], [185, 0.5], [215, 0.25]];
const CLIMB_FLAPS = [[175, 0.3], [210, 0.15]];
const TAKEOFF_FLAPS = 0.3;
const GEAR_DOWN_BEFORE_TD_S = 150; // ~6 NM out at approach speed, about the final approach fix
const PARKED_RESET_MS = 5 * 60 * 1000; // standing this long after landing: the next taxi is a departure

const flapsBySpeed = (table, gs) => table.find(([kt]) => gs <= kt)?.[1] ?? 0;

/**
 * Systems derived from the flight phase, LiveTraffic-style, with hysteresis from `prev` so nothing
 * goes up and down again with every bump in the vertical speed: gear and flaps come out on the
 * approach in stages and stay out, go up after take-off and on a go-around. `ctx.toTouchdown`: seconds
 * to a planned touchdown (landing procedure), or null.
 */
export function systemsFor(st, prev, ctx = {}) {
    const agl = st.agl ?? (st.onGround ? 0 : 99999);
    const now = ctx.now ?? Date.now();
    const toTD = ctx.toTouchdown ?? null;
    const landingSoon = toTD !== null && toTD > -5 && toTD < GEAR_DOWN_BEFORE_TD_S;

    // dep: after take-off until the descent; arr: descending towards an airport or a landing planned
    let mode = prev?.mode ?? null;
    if (st.phase === 'takeoff roll' || st.phase === 'initial climb') mode = 'dep';
    else if (!st.onGround && (landingSoon || (st.vs < -300 && agl < 12000))) mode = 'arr';
    else if (!st.onGround && mode === 'arr' && st.vs > 700 && agl > 400 && !landingSoon) mode = 'dep'; // go-around
    else if (!st.onGround && mode === null) mode = agl < 4000 && st.vs < 0 ? 'arr' : 'dep';

    // on the ground: arrived (flaps up, spoilers on the roll-out) or about to depart (flaps set for take-off)
    let arrived = prev?.arrived ?? null; // null: created on the ground, not known
    let stillSince = prev?.stillSince ?? null;
    if (!st.onGround) {
        arrived = mode === 'arr';
        stillSince = null;
    } else if (st.gs < 1) {
        stillSince ??= now;
        if (now - stillSince > PARKED_RESET_MS) arrived = false;
    } else stillSince = null;

    let gear = prev?.gear ?? (st.onGround || (mode === 'arr' && agl < 2000));
    if (st.onGround || landingSoon) gear = true;
    else if (mode === 'arr' && ((st.vs < -200 && agl < 2000) || agl < 1200)) gear = true;
    else if (mode === 'dep' && st.vs > 300 && agl > 100) gear = false; // positive climb (also a go-around)
    else if (agl > 3000) gear = false;

    const prevFlaps = prev?.flaps ?? 0;
    let flaps;
    if (st.phase === 'takeoff roll' || st.phase === 'initial climb') flaps = TAKEOFF_FLAPS;
    else if (st.onGround) {
        if (st.phase === 'roll-out' || st.gs > 40) flaps = arrived ? Math.max(prevFlaps, 0.5) : TAKEOFF_FLAPS;
        else flaps = arrived === false && st.gs >= 3 ? TAKEOFF_FLAPS : 0; // set while taxiing out, retracted after vacating
    } else if (mode === 'arr' && (agl < 5000 || landingSoon)) {
        // stages by speed, never retracted again on the approach
        flaps = Math.max(prevFlaps, flapsBySpeed(APPROACH_FLAPS, st.gs));
        if (landingSoon && toTD < 60) flaps = Math.max(flaps, 0.75);
    } else if (mode === 'dep' && agl < 4000) {
        // retracted in steps while accelerating, never extended again in the climb
        flaps = Math.min(prevFlaps || TAKEOFF_FLAPS, flapsBySpeed(CLIMB_FLAPS, st.gs));
    } else flaps = 0;

    const fast = st.gs > 40;
    return {
        gear,
        flaps,
        spoilers: st.onGround && arrived === true && (st.phase === 'roll-out' || st.gs > 50) ? 1 : 0,
        nav: true,
        beacon: true,
        strobe: !st.onGround || fast || st.phase === 'takeoff roll',
        landing: (!st.onGround && agl < 10000) || (st.onGround && fast) || st.phase === 'takeoff roll',
        taxi: st.onGround && st.gs > 3 && !fast,
        mode,
        arrived,
        stillSince,
    };
}

/**
 * Keeps the displayed position continuous. If the interpolated ("raw") position moves
 * between frames more than its speed explains (new data after extrapolation, an accepted
 * outlier correction...), the difference is absorbed into an offset that decays over
 * ~2 s, so the aircraft glides to the new track instead of teleporting.
 * Mutates st (lat/lon/alt) and returns the raw discontinuity for diagnostics, or null.
 */
export function smoothPosition(vis, st, dtSec) {
    let jump = null;
    // dtSec 0 too (display clock restarted): whatever the raw position moved then is a jump
    dtSec = Math.max(dtSec, 0);
    if (vis.raw && dtSec < 1) {
        const f = new LocalFrame(vis.raw.lat, vis.raw.lon);
        const [dx, dy] = f.toXY(st.lat, st.lon);
        const [ex, ey] = trackVec(vis.raw.heading ?? 0);
        const speed = vis.raw.curveGs ?? vis.raw.gs;
        const expect = (vis.raw.pushback ? -speed : speed) * MS_PER_KT * dtSec;
        const jx = dx - ex * expect;
        const jy = dy - ey * expect;
        const explained = Math.max(st.curveGs ?? st.gs, speed) * MS_PER_KT * dtSec * 0.5 + 1;
        if (Math.hypot(jx, jy) > explained) {
            vis.cx = (vis.cx ?? 0) - jx;
            vis.cy = (vis.cy ?? 0) - jy;
            jump = { m: Math.hypot(jx, jy) };
        }
        if (st.alt !== null && vis.raw.alt !== null && !st.onGround) {
            const jz = st.alt - vis.raw.alt - (vis.raw.vs / 60) * dtSec;
            if (Math.abs(jz) > 15 + (Math.abs(st.vs) / 60) * dtSec) {
                vis.cz = (vis.cz ?? 0) - jz;
                jump = { ...(jump ?? {}), ft: jz };
            }
        }
    }
    vis.raw = { lat: st.lat, lon: st.lon, alt: st.alt, gs: st.gs, curveGs: st.curveGs, vs: st.vs, heading: st.heading, pushback: st.pushback };

    // Critically damped spring on the offset: the correction starts with zero speed, so a jump
    // never turns into a sudden speed change (an exponential decay does: offset/tau at once).
    const d = Math.min(Math.max(dtSec, 0), 0.25);
    const relax = (o, w) => {
        const w1 = w + (-2 * CORRECTION_OMEGA * w - CORRECTION_OMEGA * CORRECTION_OMEGA * o) * d;
        return [o + w1 * d, w1];
    };
    [vis.cx, vis.wx] = relax(vis.cx ?? 0, vis.wx ?? 0);
    [vis.cy, vis.wy] = relax(vis.cy ?? 0, vis.wy ?? 0);
    if (st.onGround) vis.cz = vis.wz = 0;
    else [vis.cz, vis.wz] = relax(vis.cz ?? 0, vis.wz ?? 0);
    if (Math.abs(vis.cx) + Math.abs(vis.cy) > 0.05) {
        const f = new LocalFrame(st.lat, st.lon);
        [st.lat, st.lon] = f.toLatLon(vis.cx, vis.cy);
    }
    if (st.alt !== null && vis.cz) {
        st.alt += vis.cz;
        if (st.agl !== null && st.agl !== undefined) {
            const ground = st.alt - vis.cz - st.agl;
            if (st.alt < ground) st.alt = ground;
            st.agl = st.alt - ground;
        }
    }
    return jump;
}

/** Rate-limited smoothing of heading, bank and pitch between frames. */
export function smoothAttitude(vis, st, dtSec) {
    const bankTarget = bankFor(st);
    if (!vis.init) {
        vis.heading = st.heading;
        vis.bank = bankTarget;
        vis.pitch = st.pitch;
        vis.init = true;
        return vis;
    }
    if (st.onGround) {
        // turn rate limited by speed (about an 18 m turn radius, 12-30 deg/s) and changed gradually
        // (angular acceleration limit): turns start and end smoothly instead of snapping
        const maxRate = clamp(deg((Math.max(st.gs, 1.5) * MS_PER_KT) / 18), 12, 30);
        const want = clamp(angleDiff(vis.heading, st.heading) * 4, -maxRate, maxRate);
        vis.hr = (vis.hr ?? 0) + clamp(want - (vis.hr ?? 0), -90 * dtSec, 90 * dtSec);
        vis.heading = norm360(vis.heading + vis.hr * dtSec);
    } else {
        vis.hr = 0;
        const maxTurn = 6 * dtSec;
        vis.heading = norm360(vis.heading + clamp(angleDiff(vis.heading, st.heading), -maxTurn, maxTurn));
    }
    // In the air the targets are low-passed: ADS-B altitude comes in 25 ft steps and the turn rate
    // is per segment, so the raw targets jump from segment to segment (pitch +-1.5 deg, bank steps).
    // Near the ground the pitch is left alone: rotation and flare are timed events.
    const cruising = !st.onGround && (st.agl === null || st.agl === undefined || st.agl > AIR_FILTER_MIN_AGL_FT);
    const k = (tau) => 1 - Math.exp(-Math.min(dtSec, 0.25) / tau);
    vis.bankF = cruising ? (vis.bankF ?? bankTarget) + (bankTarget - (vis.bankF ?? bankTarget)) * k(BANK_FILTER_TAU_S) : bankTarget;
    vis.pitchF = cruising ? (vis.pitchF ?? st.pitch) + (st.pitch - (vis.pitchF ?? st.pitch)) * k(PITCH_FILTER_TAU_S) : st.pitch;
    vis.bank += clamp(vis.bankF - vis.bank, -5 * dtSec, 5 * dtSec);
    // pitch never changes faster than 4 deg/s (a rotation takes ~2.5 deg/s)
    vis.pitch += clamp(vis.pitchF - vis.pitch, -4 * dtSec, 4 * dtSec);
    return vis;
}
