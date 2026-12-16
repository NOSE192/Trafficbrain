// Airport ground vehicles that transmit ADS-B (follow-me cars, fire trucks, tugs, ops cars...).
//
// They are recognised by the ADS-B emitter category (C1 emergency vehicle, C2 service vehicle,
// C3-C7 obstacles) or by the pseudo type the aircraft databases give them ("GND", "TWR").
// Once recognised, a transmitter stays a vehicle for the whole session: some sources (OpenSky)
// do not report the category, and the same vehicle would otherwise come back as an aircraft.
//
// groundVehicles.mode:
//   vehicles - shown with MSFS ground vehicle models (fire truck, tug, airport car...)
//   hide     - not shown
//   aircraft - old behaviour: treated like any other target (shown as an aircraft)
// Obstacles (towers, C3-C7) are never shown.
import { distanceM, LocalFrame, angleDiff, M_PER_NM } from './geo.js';
import { log } from './log.js';
import { diag } from './diag.js';

const OBSTACLE_TYPES = new Set(['TWR', 'OBST', 'MAST']);
const VEHICLE_TYPES = new Set(['GND', 'GRND', 'VEH', 'SERV', 'SVC']);
const EMERGENCY_TYPES = new Set(['EMER', 'EMRG']);
const KEEP_S = 120; // positions kept per vehicle
const STALE_S = 60; // no data for this long (at display time): removed
const MAX_CREATES_PER_TICK = 2;
const MAX_TURN_DEG_S = 90; // heading smoothing
const MIN_MOVE_M = 1.5; // segment shorter than this: keep the heading

// MSFS default ground vehicles (also in MSFS 2020 except where noted); groundVehicles.models overrides.
const DEFAULT_MODELS = {
    emergency: ['ASO_Firetruck02'],
    tug: ['ASO_Tug01_White', 'ASO_Tug02_White'],
    bus: ['ASO_Shuttle_01', 'ASO_Shuttle_01_Yellow'],
    truck: ['ASO_TruckFacility01_Yellow', 'ASO_TruckFacility01_White', 'ASO_TruckUtility01'],
    service: ['ASO_CarFacillity01', 'ASO_Operation_Truck_Yellow', 'ASO_CarFacillity01_White', 'ASO_CarUtility01'],
};
// what the callsign tells about the vehicle (callsigns differ everywhere: these are only hints)
const ROLE_BY_CALLSIGN = [
    ['emergency', /FIRE|RESC|ARFF|RFFS|CRASH|FEUER|POMP|BOMB|AMBU|MEDIC|^FD\d/],
    ['tug', /TUG|TOW|PUSH/],
    ['bus', /BUS|SHUTL|SHUTTLE/],
    ['truck', /SNOW|PLOW|SWEEP|DEIC|FUEL|TRUCK|TANK/],
];

function hash(s) {
    let h = 2166136261;
    for (let i = 0; i < s.length; i++) h = Math.imul(h ^ s.charCodeAt(i), 16777619);
    return h >>> 0;
}

export class Vehicles {
    constructor(cfg, sim) {
        this.cfg = cfg;
        this.sim = sim;
        this.kinds = new Map(); // hex -> 'obstacle' | 'emergency' | 'service' (sticky)
        this.list = new Map(); // hex -> vehicle
        this.blocked = new Set(); // titles the sim could not create
    }

    get opts() {
        const legacy = this.cfg.ignoreGroundVehicles === false ? 'aircraft' : 'vehicles';
        return { mode: legacy, maxDistanceNm: 3, ...(this.cfg.groundVehicles ?? {}) };
    }

    /**
     * 'obstacle' | 'emergency' | 'service' for a vehicle or fixed transmitter, null for an
     * aircraft. Remembered per transmitter. With mode 'aircraft' nothing is a vehicle.
     */
    classify(r) {
        if (this.opts.mode === 'aircraft') return null;
        const known = this.kinds.get(r.hex);
        const cat = r.category ?? '';
        const type = (r.type ?? '').toUpperCase();
        let kind = null;
        if (cat === 'C1' || EMERGENCY_TYPES.has(type)) kind = 'emergency';
        else if (cat === 'C2' || VEHICLE_TYPES.has(type)) kind = 'service';
        else if (/^C[3-7]$/.test(cat) || OBSTACLE_TYPES.has(type)) kind = 'obstacle';
        if (!kind) return known ?? null;
        if (known !== kind && !(known === 'emergency' && kind === 'service')) {
            this.kinds.set(r.hex, kind);
            diag.write('vehicles', { ev: 'classified', hex: r.hex, cs: r.callsign ?? null, kind, cat: r.category ?? null, type: r.type ?? null, src: r.source, was: known ?? null });
        }
        return this.kinds.get(r.hex);
    }

    /** Should a vehicle of this kind be shown (else it is dropped)? */
    shows(kind) {
        return kind !== 'obstacle' && this.opts.mode === 'vehicles';
    }

    /** A received position of a vehicle. */
    add(r, kind) {
        let v = this.list.get(r.hex);
        if (!v) this.list.set(r.hex, (v = { hex: r.hex, kind, cs: null, pts: [], vis: null }));
        v.kind = kind;
        if (r.callsign?.trim()) v.cs = r.callsign.trim().toUpperCase();
        if (!Number.isFinite(r.lat) || !Number.isFinite(r.lon) || !Number.isFinite(r.t)) return;
        if (v.pts.some(p => Math.abs(p.t - r.t) < 0.5)) return; // the same position from another source
        v.pts.push({ t: r.t, lat: r.lat, lon: r.lon, trk: r.track ?? null });
        v.pts.sort((a, b) => a.t - b.t);
        const cut = v.pts[v.pts.length - 1].t - KEEP_S;
        while (v.pts.length > 2 && v.pts[0].t < cut) v.pts.shift();
    }

    /** Model title for a vehicle: by kind and callsign, stable per transmitter, skipping titles that failed. */
    titleFor(v) {
        const models = { ...DEFAULT_MODELS, ...(this.opts.models ?? {}) };
        let role = v.kind === 'emergency' ? 'emergency' : 'service';
        if (role === 'service' && v.cs) role = ROLE_BY_CALLSIGN.find(([, re]) => re.test(v.cs))?.[0] ?? 'service';
        for (const r of [role, 'service']) {
            const list = [].concat(models[r] ?? []).filter(t => !this.blocked.has(t));
            if (list.length) return list[hash(v.hex) % list.length];
        }
        return null;
    }

    /** Position at display time T: interpolated, held at the last one when the data stops. */
    stateAt(v, T) {
        const p = v.pts;
        if (!p.length || T < p[0].t) return null;
        let i = p.length - 1;
        while (i > 0 && p[i - 1].t > T) i--;
        if (T >= p[p.length - 1].t) {
            const a = p[p.length - 2] ?? p[p.length - 1];
            const b = p[p.length - 1];
            return { lat: b.lat, lon: b.lon, heading: this.headingOf(a, b) };
        }
        const a = p[i - 1] ?? p[i];
        const b = p[i];
        const f = b.t > a.t ? (T - a.t) / (b.t - a.t) : 1;
        return { lat: a.lat + (b.lat - a.lat) * f, lon: a.lon + (b.lon - a.lon) * f, heading: this.headingOf(a, b) };
    }

    headingOf(a, b) {
        if (distanceM(a.lat, a.lon, b.lat, b.lon) >= MIN_MOVE_M) {
            const [x, y] = new LocalFrame(a.lat, a.lon).toXY(b.lat, b.lon);
            return ((Math.atan2(x, y) * 180) / Math.PI + 360) % 360;
        }
        return b.trk ?? a.trk ?? null;
    }

    /** Once a second: create vehicles near the player, remove stale or far ones. */
    tick(user, T, paused) {
        const o = this.opts;
        let created = 0;
        for (const [hex, v] of this.list) {
            const last = v.pts[v.pts.length - 1];
            const stale = !last || T - last.t > STALE_S;
            const shown = v.objectId !== undefined;
            const st = stale ? null : this.stateAt(v, T);
            const far = !st || !user || distanceM(user.lat, user.lon, st.lat, st.lon) > o.maxDistanceNm * M_PER_NM * (shown ? 1.1 : 1);
            if (stale || paused || !this.shows(v.kind) || far) {
                if (shown) this.remove(v, stale ? 'no data' : paused ? 'paused' : !this.shows(v.kind) ? 'hidden' : 'out of range');
                if (stale && !v.creating) this.list.delete(hex);
                continue;
            }
            if (shown || v.creating || created >= MAX_CREATES_PER_TICK || !this.sim.connected) continue;
            const title = this.titleFor(v);
            if (!title) continue;
            v.title = title;
            v.creating = true;
            v.vis = null;
            created++;
            this.sim.create(`veh:${hex}`, title, '', { lat: st.lat, lon: st.lon, alt: user.ground ?? 0, heading: st.heading ?? 0, onGround: true, gs: 0 }, { simObject: true });
            diag.write('vehicles', { ev: 'create', hex, cs: v.cs, kind: v.kind, title });
        }
    }

    /** Every frame: move the shown vehicles along their track, on the ground. */
    frame(T, dt) {
        for (const v of this.list.values()) {
            if (v.objectId === undefined) continue;
            const st = this.stateAt(v, T);
            const ground = this.sim.groundAltFt(v.objectId);
            if (!st || ground === null) continue;
            let hdg = st.heading ?? v.vis?.heading ?? 0;
            if (v.vis) {
                const d = angleDiff(v.vis.heading, hdg);
                const max = MAX_TURN_DEG_S * dt;
                hdg = (v.vis.heading + Math.max(-max, Math.min(max, d)) + 360) % 360;
            }
            v.vis = { heading: hdg };
            this.sim.setPosition(v.objectId, st.lat, st.lon, ground, 0, 0, hdg);
        }
    }

    onCreated(hex, objectId) {
        const v = this.list.get(hex);
        if (!v || !v.creating) {
            this.sim.remove(objectId);
            return;
        }
        v.creating = false;
        v.objectId = objectId;
        log.info(`+ ${(v.cs ?? hex).padEnd(8)} vehicle  ${v.title}`);
    }

    onFailed(hex, title, why) {
        const v = this.list.get(hex);
        if (v) v.creating = false;
        if (!this.blocked.has(title)) {
            this.blocked.add(title);
            log.warn(`Ground vehicle model "${title}" not available (${why}) - using another one`);
        }
    }

    onLost(hex) {
        const v = this.list.get(hex);
        if (!v) return;
        delete v.objectId;
        v.creating = false;
    }

    remove(v, why) {
        diag.write('vehicles', { ev: 'remove', hex: v.hex, cs: v.cs, why });
        this.sim.remove(v.objectId);
        delete v.objectId;
    }

    removeAll(why) {
        for (const v of this.list.values()) if (v.objectId !== undefined) this.remove(v, why);
    }

    get shownCount() {
        let n = 0;
        for (const v of this.list.values()) if (v.objectId !== undefined) n++;
        return n;
    }
}
