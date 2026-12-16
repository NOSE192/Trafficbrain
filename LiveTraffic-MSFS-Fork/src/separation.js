// Ground separation: live traffic on the ground treats the player and the other injected
// aircraft as aircraft - it slows down behind them and waits (e.g. in the departure queue)
// instead of driving through them.
//
// The recorded track is never changed. Each flight gets its own playback delay `f.lag`
// (seconds on top of bufferDelaySec) and its own playback rate:
//   - braking: the own track is predicted HORIZON_S ahead; if an obstacle lies on it closer
//     than the separation for these two aircraft, the playback slows down so the aircraft
//     stops that far behind it (planned DECEL_PLAN, at most DECEL_MAX);
//   - pulling away: the rate comes back to 1 with ACCEL once the way is free;
//   - catching up: the delay gained is played back faster where it does not show - quickly
//     while the recording stands still (holding point, stand), slightly while taxiing. In the
//     air nothing is caught up: the aircraft simply departs that much later. There is no limit
//     on the delay (real departure queues can be long).
// Separation (nose to tail) = half lengths of both aircraft + gapFactor x own length, so it
// depends on the aircraft sizes. Two injected aircraft blocking each other: the one with the
// smaller delay goes first; one waiting for other traffic longer than DEADLOCK_S ignores traffic
// (never the player) for DEADLOCK_FREE_S.
// Runway protection (runwayprotect.js): while the player uses a runway, its hold-short line is
// one more obstacle for traffic on the ground.
import { LocalFrame, trackVec, distanceM, angleDiff, norm360, clamp, rad, MS_PER_KT } from './geo.js';
import { diag } from './diag.js';
import { log } from './log.js';
import { RunwayProtect } from './runwayprotect.js';

const STEP_S = 0.5; // prediction step (own playback time)
const HORIZON_S = 20; // how far the own track is checked ahead
const PLAN_INTERVAL_S = 0.2; // real seconds between two checks
const DECEL_PLAN = 0.8; // m/s2, braking towards the stop point
const DECEL_MAX = 4; // m/s2, hardest braking (obstacle appearing close ahead)
const ACCEL = 0.7; // m/s2, pulling away after a stop
const LAT_MARGIN_M = 3; // wingtip clearance
const STILL_MS = 0.3; // below this the recording counts as standing
const FF_RATE = 5; // catch-up while the recording stands still...
const FF_CHECK_S = 6; // ...and keeps standing for at least this long
const TAXI_CATCHUP_MAX_KT = 35; // above this (runway) no catch-up
const DEADLOCK_S = 120;
const DEADLOCK_FREE_S = 30;

// Length and wingspan (m) of common types; others from the Doc8643 class / wake category.
const SIZES = {
    A388: [73, 80], B748: [76, 68], B744: [71, 64], B77W: [74, 65], B77L: [64, 65], B772: [64, 61], B773: [74, 61],
    B778: [70, 72], B779: [77, 72], B788: [57, 60], B789: [63, 60], B78X: [68, 60], A359: [67, 65], A35K: [74, 65],
    A332: [59, 60], A333: [64, 60], A338: [59, 64], A339: [64, 64], A343: [64, 60], A346: [75, 64], MD11: [61, 52],
    B763: [55, 48], B764: [61, 52], B752: [47, 38], B753: [54, 38], A306: [54, 45], A310: [47, 44],
    A321: [45, 36], A21N: [45, 36], A320: [38, 36], A20N: [38, 36], A319: [34, 36], A19N: [34, 36], A318: [31, 34],
    B739: [42, 36], B39M: [42, 36], B738: [40, 36], B38M: [40, 36], B737: [34, 36], B37M: [36, 36], B712: [38, 28],
    BCS1: [35, 35], BCS3: [38, 35], E190: [36, 29], E195: [39, 29], E290: [36, 34], E295: [42, 35], E170: [30, 26],
    E75L: [32, 26], E75S: [32, 26], CRJ9: [36, 25], CRJ7: [33, 23], CRJ2: [27, 21], AT76: [27, 27], AT75: [27, 27],
    AT72: [27, 27], DH8D: [33, 28], SF34: [20, 21],
};

function sizeFromDoc(doc, category) {
    if (doc) {
        const { cls, wtc } = doc;
        if (wtc === 'J') return [73, 80];
        if (wtc === 'H') return [66, 62];
        if (wtc === 'M') return cls.endsWith('J') ? [38, 35] : cls.endsWith('T') ? [27, 27] : [20, 20];
        return cls.endsWith('J') ? [16, 15] : cls.endsWith('T') ? [14, 16] : [8, 11];
    }
    return { A1: [8, 11], A2: [25, 25], A3: [38, 35], A4: [55, 48], A5: [66, 62] }[category] ?? [38, 35];
}

/** Who a flight waits for: 'player', 'runway <ident> (...)' or the other aircraft's label. */
function labelOf(o) {
    if (!o) return null;
    if (o.key === 'user') return 'player';
    if (o.key === 'runway') return `runway ${o.label}`;
    return o.f?.label ?? null;
}

/** Own playback time of a flight at global display time T. */
export function flightTime(f, T) {
    return T - (f.lag ?? 0);
}

export class GroundSeparation {
    /** docOf(type) -> Doc8643 entry {cls, wtc} or undefined */
    constructor(cfg, docOf, airports = null) {
        this.cfg = cfg;
        this.docOf = docOf;
        this.planAt = 0;
        this.runway = new RunwayProtect(cfg, airports);
    }

    get opts() {
        return this.cfg.groundSeparation ?? {};
    }

    get enabled() {
        return this.opts.enabled !== false;
    }

    /** { len, span } in metres. */
    sizeOf(f) {
        if (!f.sepSize || f.sepSize.type !== f.type) {
            const t = f.type?.toUpperCase();
            const [len, span] = SIZES[t] ?? sizeFromDoc(t ? this.docOf(t) : null, f.category);
            f.sepSize = { type: f.type, len, span };
        }
        return f.sepSize;
    }

    /** The player's aircraft as an obstacle (only on the ground), or null. */
    userObstacle(user) {
        if (!user || !user.onGround || !Number.isFinite(user.lat) || !Number.isFinite(user.heading)) return null;
        const span = user.spanFt > 5 ? user.spanFt * 0.3048 : 36;
        return { key: 'user', lat: user.lat, lon: user.lon, heading: user.heading, len: span * 1.05, span };
    }

    /**
     * Once per frame, before the positions are computed: advances the playback clock of every
     * shown flight. T = global display time; envOf(f) -> interpolation environment of f.
     */
    frame(list, T, dt, user, envOf) {
        const now = performance.now() / 1000;
        if (now - this.planAt >= PLAN_INTERVAL_S) {
            this.planAt = now;
            this.plan(list, T, user, envOf, now);
        }
        for (const f of list) this.advance(f, dt);
    }

    /** Scales the speeds of a state computed at the flight's own time to the displayed rate. */
    apply(f, st) {
        const r = f.sep?.rate ?? 1;
        st.lag = f.lag ?? 0;
        if (r === 1) return;
        st.gsRec = st.gs;
        st.gs *= r;
        if (st.curveGs !== undefined) st.curveGs *= r;
        st.vs *= r;
        st.turnRate = (st.turnRate ?? 0) * r;
    }

    advance(f, dt) {
        const s = (f.sep ??= { rate: 1, target: 1, v: 0 });
        let r = s.target;
        const v = s.v;
        if (!s.hard && v > STILL_MS) {
            // limit the change of the displayed speed, not of the rate
            const vis = s.rate * v;
            if (r > s.rate) r = Math.max(s.rate, Math.min(r, (vis + ACCEL * dt) / v));
            else if (r < s.rate) r = Math.max(r, (vis - DECEL_MAX * dt) / v);
        }
        const lag = f.lag ?? 0;
        if (lag <= 0 && r > 1) r = 1;
        f.lag = Math.max(0, lag + (1 - r) * dt);
        s.rate = r;
    }

    plan(list, T, user, envOf, now) {
        const on = this.enabled;
        const rwy = this.runway.update(user, now);
        const obstacles = [];
        const u = on ? this.userObstacle(user) : null;
        if (u) obstacles.push(u);
        if (on) {
            for (const f of list) {
                const st = f.last;
                if (!st?.onGround || !Number.isFinite(st.lat)) continue;
                obstacles.push({ key: f.hex, f, lat: st.lat, lon: st.lon, heading: f.vis?.heading ?? st.heading ?? 0, ...this.sizeOf(f) });
            }
        }
        const res = new Map();
        for (const f of list) {
            const s = (f.sep ??= { rate: 1, target: 1, v: 0 });
            const ignoreTraffic = s.freeUntil > now;
            res.set(f, this.check(f, T, obstacles, envOf, on, o => o.f === f || (ignoreTraffic && o.f), rwy));
        }
        // two injected aircraft blocking each other: the one with the smaller delay goes first
        for (const [f, r] of res) {
            const o = r.by?.f;
            if (!o || res.get(o)?.by?.f !== f) continue;
            const fFirst = (f.lag ?? 0) < (o.lag ?? 0) || ((f.lag ?? 0) === (o.lag ?? 0) && f.hex < o.hex);
            if (fFirst) res.set(f, this.check(f, T, obstacles, envOf, on, x => x.f === f || x.f === o, rwy));
        }
        for (const [f, r] of res) this.setTarget(f, r, now);
    }

    /**
     * Looks along the own predicted track for the first obstacle closer than the separation.
     * Returns { v, dStop, by, still } - recorded speed now (m/s), distance to the stop point
     * (Infinity if free), the obstacle, and whether the recording stands still for FF_CHECK_S.
     */
    check(f, T, obstacles, envOf, on, skip, rwy = null) {
        const Tf = flightTime(f, T);
        const path = f.predict(Tf, STEP_S, HORIZON_S, envOf(f));
        const p0 = path[0];
        if (!p0) return { v: 0, dStop: Infinity, by: null, still: false, air: true };
        const v = (p0.gs ?? 0) * MS_PER_KT;
        let still = true;
        for (const p of path) {
            if (p.t - Tf > FF_CHECK_S) break;
            if ((p.gs ?? 0) * MS_PER_KT > STILL_MS || distanceM(p0.lat, p0.lon, p.lat, p.lon) > 1) {
                still = false;
                break;
            }
        }
        const out = { v, dStop: Infinity, by: null, still, air: !p0.onGround };
        if ((!on && !rwy) || !p0.onGround) return out;

        // the protected runway: stop at the hold-short line
        if (rwy) {
            const dRwy = this.runway.stopOnPath(path);
            if (dRwy !== null) {
                const me = this.sizeOf(f);
                out.dStop = Math.max(0, dRwy - me.len / 2); // the nose stays outside
                out.by = { key: 'runway', label: `${rwy.ident} (${rwy.mode === 'approach' ? 'you on final' : 'you on the runway'})` };
            }
        }
        if (!on) return out;

        let len = 0;
        for (let k = 1; k < path.length; k++) len += distanceM(path[k - 1].lat, path[k - 1].lon, path[k].lat, path[k].lon);
        const reach = len + 150;
        const near = obstacles.filter(o => !skip(o) && distanceM(p0.lat, p0.lon, o.lat, o.lon) < reach);
        if (!near.length) return out;

        const me = this.sizeOf(f);
        const gap = Math.max(8, (this.opts.gapFactor ?? 0.6) * me.len);
        let d = 0;
        for (let k = 1; k < path.length; k++) {
            const p = path[k];
            if (!p.onGround) break;
            d += distanceM(path[k - 1].lat, path[k - 1].lon, p.lat, p.lon);
            const dir = p.heading === null || p.heading === undefined ? null : p.pushback ? norm360(p.heading + 180) : p.heading;
            if (dir === null) continue;
            const [ex, ey] = trackVec(dir);
            const fr = new LocalFrame(p.lat, p.lon);
            for (const o of near) {
                const [dx, dy] = fr.toXY(o.lat, o.lon);
                const along = dx * ex + dy * ey;
                if (along <= 0) continue;
                const cross = Math.abs(dx * ey - dy * ex);
                const a = rad(angleDiff(dir, o.heading));
                const c = Math.abs(Math.cos(a));
                const sn = Math.abs(Math.sin(a));
                const needAlong = me.len / 2 + c * (o.len / 2) + sn * (o.span / 2) + gap;
                const needCross = me.span / 2 + sn * (o.len / 2) + c * (o.span / 2) + LAT_MARGIN_M;
                if (along < needAlong && cross < needCross) {
                    const dStop = Math.max(0, d - (needAlong - along));
                    if (dStop < out.dStop) {
                        out.dStop = dStop;
                        out.by = o;
                    }
                }
            }
            if (out.by && out.by.key !== 'runway') break; // the first conflicting point along the track decides
            if (d > out.dStop) break; // beyond the hold-short line
        }
        return out;
    }

    setTarget(f, r, now) {
        const s = f.sep;
        const lag = f.lag ?? 0;
        // catch-up where it does not show
        let cap = 1;
        if (lag > 0 && !r.air) {
            if (r.still) cap = FF_RATE;
            else if (r.v / MS_PER_KT < TAXI_CATCHUP_MAX_KT) cap = Math.max(1, this.opts.catchUpRate ?? 1.15);
        }
        let target = cap;
        s.hard = false;
        if (r.by) {
            if (r.dStop < 1) {
                target = 0;
                s.hard = true;
            } else if (r.v > STILL_MS) {
                target = Math.min(cap, Math.sqrt(2 * DECEL_PLAN * (r.dStop - 1)) / r.v);
            }
        }
        s.target = clamp(target, 0, FF_RATE);
        s.v = r.v;

        // who the aircraft waits for (log on change) and deadlock watch
        const waiting = r.by && target < 0.05 ? r.by : null;
        const key = waiting?.key ?? null;
        if (key !== (s.waitKey ?? null)) {
            if (key) {
                const who = key === 'user' ? 'you' : key === 'runway' ? `runway ${waiting.label}` : waiting.f.label;
                log.info(`  ${f.label.padEnd(8)} waits behind ${who} (queue delay ${Math.round(lag)} s)`);
            }
            diag.write('separation', {
                ev: key ? 'wait' : 'go', hex: f.hex, cs: f.label, behind: labelOf(waiting),
                lag, dStop: Number.isFinite(r.dStop) ? r.dStop : null,
            });
            s.waitKey = key;
            s.waitLabel = labelOf(waiting);
            s.waitSince = key ? now : null;
        }
        if (key && key !== 'user' && key !== 'runway' && now - s.waitSince > DEADLOCK_S) {
            s.freeUntil = now + DEADLOCK_FREE_S;
            s.waitSince = now;
            log.warn(`  ${f.label.padEnd(8)} waited ${DEADLOCK_S} s for traffic - ignoring traffic for ${DEADLOCK_FREE_S} s`);
            diag.write('separation', { ev: 'deadlock', hex: f.hex, cs: f.label, behind: waiting.f.label, lag });
        }
    }

    /** For the UI and the logs. */
    info(f) {
        const s = f.sep;
        if (!s && !f.lag) return null;
        return {
            lag: Math.round((f.lag ?? 0) * 10) / 10,
            rate: Math.round((s?.rate ?? 1) * 100) / 100,
            behind: s?.waitLabel ?? null,
        };
    }
}
