// Take-off and landing shaping.
//
// ADS-B is poor exactly where it matters visually: the air/ground flag flips at random
// points of the take-off roll, baro altitude near the ground depends on QNH, and ground
// coverage at the runway is patchy. So around runways we do not trust those parts of the
// data and replace them with a kinematic model anchored to the runway geometry:
//   take-off: line-up -> constant-acceleration roll on the centreline -> rotation at Vr
//             -> lift-off at the point where the real climb-out extrapolates to the ground
//   landing : 3 deg glide path converging onto the centreline -> flare -> touchdown in the
//             touchdown zone -> constant-deceleration roll-out to where the real data leaves
//             the runway
//   forced  : when the data never shows the touchdown (coverage usually ends a few hundred
//             feet up), an aircraft on final that descends below `forcedLanding.triggerAglFt`
//             or comes within `forcedLanding.thresholdDistM` of the threshold is landed anyway:
//             glide path -> touchdown -> roll-out -> taxi off the runway -> stop -> removed
//             after `forcedLanding.stopHoldSec`
// Raw points are never deleted, only suppressed, and only points after the next displayed
// point are touched, so recomputation never moves what is already on screen.
import { pressureToTrueAlt } from './flight.js';
import { distanceM, FT_PER_M, MS_PER_KT, clamp } from './geo.js';
import { Polyline, roundCorners, PATH_RUNWAY } from './airport.js';
import { diag } from './diag.js';
import { nowSec } from './clock.js';

const GLIDE_DEG = 3;
// Flare: from FLARE_FT above the runway the sink rate eases from the glide path's to TOUCHDOWN_FPM
// (the aircraft settles onto the runway, it does not stop sinking in the air and then drop).
const TOUCHDOWN_FPM = -150;
const SHORT_FINAL_FT = 500; // anchor below this: the touchdown point follows the data's own glide
const RELIABLE_AIR_FT = 120;
const RECOMPUTE_MS = 3000;
const DATA_END_S = 20; // no new report for this long after a landing roll: the coverage is lost
const BEHIND_M = 30; // taxi routes off the runway do not pass nodes further behind the end of the roll-out
const AHEAD_TOL_M = 20; // runway exits more than this behind the end of the roll-out are not used
const MAX_START_SHIFT_M = 80; // see buildTakeoff
const MAX_JOIN_MS = 25; // m/s: a modelled path may not need more than this to join the data before it
const TAXI_KT = 12;
const TAXI_DECEL = 0.6; // m/s2, from the runway exit speed down to taxi speed
const STOP_DIST_M = 30; // braking distance from taxi speed to the stop

export class Procedures {
    constructor(airports, perfOf, cfg = {}) {
        this.airports = airports;
        this.perfOf = perfOf;
        this.cfg = cfg; // live config object (UI changes apply at once)
    }

    /** Re-evaluate take-off/landing for one flight at display time T. */
    update(f, T, qnh) {
        const now = Date.now();
        if (f.procVersion === f.version && now - (f.procAt ?? 0) < RECOMPUTE_MS) return;
        f.procAt = now;

        const perf = this.perfOf(f);
        if (!perf) return;
        const pts = f.active();
        if (pts.length < 2) return;
        // quick reject: nothing near an airport
        const last = pts[pts.length - 1];
        if (!this.airports.nearby(last.lat, last.lon, 12000).length && !this.airports.nearby(pts[0].lat, pts[0].lon, 12000).length) {
            f.procVersion = f.version;
            return;
        }

        // editable = strictly after the end of the segment currently displayed
        const next = pts.find(p => p.t > T);
        const tEdit = next ? next.t : T + 1;

        const to = this.takeoff(f, perf, qnh, tEdit);
        const ld = this.landing(f, perf, qnh, tEdit) ?? this.forcedLanding(f, perf, qnh);
        // An event already on screen is only replaced by the same event recomputed (same runway,
        // same anchor), or before touchdown by a landing seen in the data. Otherwise it stays as
        // it is: later data (a low point over a parallel runway) must not move the aircraft to
        // another runway on short final, and once the raw points of the approach have been
        // pruned the landing can no longer be detected - dropping it then left the aircraft
        // standing on the runway where the roll-out was cut off.
        const keep = [];
        for (const [kind, ev] of [['takeoff', to], ['landing', ld]]) {
            const old = f.events.find(e => e.kind === kind && e.tStart !== undefined && e.tStart <= T);
            if (!old) continue;
            const same = ev && ev.runway === old.runway && (ev.anchor.t === old.anchorT || (kind === 'landing' && !ev.forced && T < old.tTD));
            if (!same) keep.push(old);
        }
        f.undoEvents(tEdit, keep);

        const events = [to, ld].filter(ev => ev && !keep.some(k => k.kind === ev.kind));
        for (const ev of events) {
            f.applyEvent(ev, tEdit);
            const key = `${ev.kind}:${ev.runway}:${Math.round(ev.tKey / 30)}:${ev.taxi ?? ''}`;
            if (f.loggedEvents?.has(key)) continue;
            (f.loggedEvents ??= new Set()).add(key);
            diag.write('procedures', {
                hex: f.hex, cs: f.label, type: f.type, perf: perf.name, T, tEdit,
                ...ev, points: undefined, suppress: undefined,
                synthetic: ev.points.length, suppressed: ev.suppress.length,
            });
        }
        f.procVersion = f.version;
    }

    agl(p, elevFt, qnh) {
        if (p.onGround) return 0;
        if (p.aglFt !== undefined && p.aglFt !== null) return p.aglFt;
        if (p.altTrue !== undefined && p.altTrue !== null) return p.altTrue - elevFt; // bridge points
        if (p.alt !== null) return pressureToTrueAlt(p.alt, qnh) - elevFt;
        if (p.altGeom !== null) return p.altGeom - elevFt;
        return null;
    }

    /**
     * Runway + end whose extended centreline a point lies on (aligned with its track).
     * Parallel runways are only a few hundred metres apart, so a point that is outside the
     * along range of its own runway must not be given to the neighbour: at OMDB the 30L
     * threshold is 1.9 km behind the 30R one, and a low point over 30L was taken for 30R.
     */
    alignedRunway(p, maxCross, alongRange) {
        let best = null;
        let owner = null; // runway with the closest centreline, whatever the along range
        for (const a of this.airports.nearby(p.lat, p.lon, 20000)) {
            for (const r of a.runways) {
                const e = r.endFor(p.track, 25);
                if (e === null) continue;
                const rel = r.rel(e, p.lat, p.lon);
                if (Math.abs(rel.cross) > maxCross) continue;
                if (rel.along >= -16000 && rel.along <= r.length + 7000 && (!owner || Math.abs(rel.cross) < Math.abs(owner.rel.cross))) owner = { runway: r, rel };
                const [lo, hi] = alongRange(r);
                if (rel.along < lo || rel.along > hi) continue;
                if (!best || Math.abs(rel.cross) < Math.abs(best.rel.cross)) best = { airport: a, runway: r, end: e, rel };
            }
        }
        if (best && owner && owner.runway !== best.runway) return null;
        return best;
    }

    onRunway(r, e, p, margin = 40) {
        const rel = r.rel(e, p.lat, p.lon);
        return Math.abs(rel.cross) <= r.widthM / 2 + margin && rel.along >= -80 && rel.along <= r.length + 80 ? rel : null;
    }

    // ------------------------------------------------------------------ take-off

    takeoff(f, perf, qnh, tEdit) {
        const pts = f.rawPoints();
        for (let i = 1; i < pts.length; i++) {
            const A = pts[i];
            if (A.onGround || A.track === null) continue;
            // anchor A: first reliably airborne point after something ground-ish
            const prevLow = pts.slice(Math.max(0, i - 12), i).some(p => p.onGround || (A.t - p.t < 150 && (p.gs ?? 0) < perf.vr * 0.8));
            if (!prevLow) continue;
            const m = this.alignedRunway(A, 350, r => [r.length * 0.25, r.length + 7000]);
            if (!m) continue;
            const elev = m.runway.elevFt;
            const aglA = this.agl(A, elev, qnh);
            if (aglA === null || aglA < RELIABLE_AIR_FT || aglA > 3000) continue;
            const ev = this.buildTakeoff(f, perf, pts, i, m, aglA, tEdit);
            return this.joinsData(f, ev, pts) ? ev : null;
        }
        return null;
    }

    /**
     * A modelled path must connect to the data before it without a jump: reaching its first point
     * from the last data point that stays on screen must not need an absurd speed. Otherwise the
     * aircraft would shoot over hundreds of metres within seconds, so the raw data is used instead.
     */
    joinsData(f, ev, pts) {
        const first = ev.points[0];
        if (!first) return true;
        let prev = null;
        for (const p of pts) if (p.t < first.t && !ev.suppress.includes(p) && !p.synthetic) prev = p;
        if (!prev) return true;
        const dt = first.t - prev.t;
        if (dt <= 0 || dt > 120) return true;
        const v = distanceM(prev.lat, prev.lon, first.lat, first.lon) / dt;
        if (v <= MAX_JOIN_MS) return true;
        if (f.joinRejectedAt && Date.now() - f.joinRejectedAt < 60000) return false;
        f.joinRejectedAt = Date.now();
        diag.write('procedures', { kind: 'rejected', why: 'path does not join the data', ev: ev.kind, runway: ev.runway, joinMs: Math.round(v), dt: Math.round(dt * 10) / 10 });
        return false;
    }

    buildTakeoff(f, perf, pts, iA, m, aglA, tEdit) {
        const { runway: r, end: e } = m;
        const A = pts[iA];
        const gsA = A.gs ?? perf.vr + 15;
        const vsA = A.vs ?? 1500;
        let gamma = Math.atan2((vsA / 60) / FT_PER_M, gsA * MS_PER_KT);
        if (!(gamma > 0.035)) gamma = 0.1; // ~6 deg when the data has no usable climb rate
        gamma = clamp(gamma, 0.05, 0.2);
        const distClimb = aglA / FT_PER_M / Math.tan(gamma);
        const minLO = perf.name.startsWith('GA') ? 150 : Math.max(400, r.length * 0.3);
        const sLO = clamp(m.rel.along - distClimb, Math.min(minLO, r.length - 200), r.length - 100);
        const vLO = Math.min(perf.vr + 5, gsA) * MS_PER_KT;
        const tLO = A.t - (m.rel.along - sLO) / ((vLO + gsA * MS_PER_KT) / 2);

        // where the roll starts: last slow point on this runway before lift-off
        let hold = null;
        for (let j = iA - 1; j >= 0; j--) {
            const p = pts[j];
            if (p.t >= tLO) continue;
            if (tLO - p.t > 240) break;
            const rel = this.onRunway(r, e, p);
            if (!rel) {
                if (hold) break;
                continue;
            }
            if ((p.gs ?? 99) <= 30) {
                hold = { p, along: Math.max(0, Math.min(rel.along, sLO - 300)) };
                break;
            }
        }
        let sS;
        let a;
        let tRoll;
        if (hold) {
            sS = hold.along;
            a = (vLO * vLO) / (2 * Math.max(200, sLO - sS));
            tRoll = tLO - vLO / a;
            if (tRoll < hold.p.t) {
                // the data says it was still slow there later: roll takes less time, accelerate harder
                const dur = Math.max(10, tLO - hold.p.t);
                a = (2 * (sLO - sS)) / (dur * dur);
                tRoll = tLO - dur;
            }
            // ...but not unrealistically hard (the "slow" point may have been reported late)
            // The aircraft really stood at the hold point, though: moving the start of the roll
            // far along the runway to get a gentler acceleration makes it jump there (BAW560F:
            // 700 m in 5 s), so the limit only applies when it moves the start a little.
            if (a > perf.accel * 1.5) {
                const aLim = perf.accel * 1.5;
                const sLim = Math.max(0, sLO - (vLO * vLO) / (2 * aLim));
                if (sLim - sS <= MAX_START_SHIFT_M) {
                    a = aLim;
                    sS = sLim;
                    tRoll = tLO - vLO / a;
                }
            }
        } else {
            // no slow point seen: full-length take-off if that gives a realistic acceleration,
            // otherwise an intersection departure with the class's typical acceleration
            const full = (vLO * vLO) / (2 * Math.max(200, sLO - r.end(e).displaced));
            if (full >= perf.accel * 0.55 && full <= perf.accel * 1.4) {
                a = full;
                sS = r.end(e).displaced;
            } else {
                a = perf.accel;
                sS = Math.max(0, sLO - (vLO * vLO) / (2 * a));
            }
            tRoll = tLO - vLO / a;
        }

        const points = [];
        const hdg = r.end(e).heading;
        const fieldFt = r.elevFt;
        points.push(this.groundPt(r, e, sS, tRoll - 2, 0, hdg, 'takeoff'));
        for (let t = tRoll; t < tLO - 0.5; t += 4) {
            const dt = t - tRoll;
            points.push(this.groundPt(r, e, sS + 0.5 * a * dt * dt, t, (a * dt) / MS_PER_KT, hdg, 'takeoff'));
        }
        points.push(this.groundPt(r, e, sLO, tLO, vLO / MS_PER_KT, hdg, 'takeoff'));
        // initial climb straight out on the runway heading for a few seconds
        for (const dt of [3, 7]) {
            if (tLO + dt > A.t - 2) break;
            const s = sLO + vLO * dt;
            const { lat, lon } = r.pointAt(e, s);
            points.push({
                t: tLO + dt, lat, lon, alt: null, altGeom: null, aglFt: vLO * dt * Math.tan(gamma) * FT_PER_M, fieldFt,
                onGround: false, gs: vLO / MS_PER_KT, track: hdg, vs: Math.sin(gamma) * vLO * FT_PER_M * 60, synthetic: 'takeoff',
            });
        }

        // suppress raw data between line-up and the reliable climb point
        const suppress = pts.filter(p => p.t > tRoll - 3 && p.t < A.t && !p.synthetic);
        return {
            kind: 'takeoff', tKey: tLO, tLO, tRoll, rotPitch: perf.rotPitch, rotTime: perf.rotTime,
            airport: m.airport.icao, runway: r.end(e).ident, runwaySource: r.source,
            liftoffAlong: Math.round(sLO), rollStartAlong: Math.round(sS), accel: Math.round(a * 100) / 100,
            vLOkt: Math.round(vLO / MS_PER_KT), anchor: { t: A.t, agl: Math.round(aglA), along: Math.round(m.rel.along), cross: Math.round(m.rel.cross) },
            holdPoint: !!hold, points, suppress,
        };
    }

    groundPt(r, e, along, t, gsKt, hdg, kind) {
        const { lat, lon } = r.pointAt(e, along);
        return { t, lat, lon, alt: null, altGeom: null, onGround: true, gs: gsKt, track: hdg, vs: 0, synthetic: kind, fieldFt: r.elevFt };
    }

    // ------------------------------------------------------------------ landing

    landing(f, perf, qnh, tEdit) {
        const pts = f.rawPoints();
        for (let i = pts.length - 2; i >= 0; i--) {
            const B = pts[i];
            if (B.onGround || B.track === null) continue;
            const m = this.alignedRunway(B, 700, r => [-16000, r.length * 0.3]);
            if (!m) continue;
            const elev = m.runway.elevFt;
            const aglB = this.agl(B, elev, qnh);
            if (aglB === null || aglB < 60 || aglB > 3000) continue;
            // C: first point after B that is on the ground / slow on that runway
            const after = pts.slice(i + 1).filter(p => p.t - B.t < 240);
            const C = after.find(p => (p.onGround || (p.gs ?? 999) < perf.vapp * 0.7) && this.onRunway(m.runway, m.end, p));
            if (!C) continue;
            // go-around / touch-and-go: climbing again afterwards
            if (after.some(p => p.t > C.t && p.t - C.t < 90 && (this.agl(p, elev, qnh) ?? 0) > 400)) continue;
            // B must be the last airborne point before C
            if (after.some(p => p.t < C.t && !p.onGround && (this.agl(p, elev, qnh) ?? 0) >= 60 && p !== B)) continue;
            // No data left after the modelled roll-out and none arriving (receiver coverage lost on the
            // runway): the aircraft would stand on the runway for good. It is taxied off to the nearest
            // exit and stops there instead.
            const ev = this.buildLanding(f, perf, pts, i, C, m, aglB);
            const cut = new Set(ev.suppress);
            const raw = pts.filter(p => !p.synthetic);
            const lastRaw = raw[raw.length - 1];
            const hasLater = raw.some(p => !cut.has(p) && p.t > ev.tEnd);
            // (either nothing is left after the roll-out, or what is left ends on the runway itself)
            const endsOnRunway = !!lastRaw && this.onRunway(m.runway, m.end, lastRaw, 30) !== null;
            if ((!hasLater || endsOnRunway) && lastRaw && lastRaw.onGround && nowSec() - lastRaw.t > DATA_END_S) {
                return this.buildLanding(f, perf, pts, i, C, m, aglB, { stop: true });
            }
            return ev;
        }
        return null;
    }

    /**
     * Forced landing: the data does not show a touchdown, but the aircraft is on final and has
     * reached the trigger (height above the runway, or distance to the threshold). The anchor is
     * the first point of the final approach that met the trigger, so later data does not move it.
     */
    forcedLanding(f, perf, qnh) {
        const fl = this.cfg.forcedLanding;
        if (!fl || fl.enabled === false) return null;
        const trigAgl = fl.triggerAglFt ?? 1000;
        const trigDist = fl.thresholdDistM ?? 300;
        const pts = f.rawPoints();
        let iLast = pts.length - 1;
        while (iLast >= 0 && pts[iLast].onGround) iLast--;
        if (iLast < 0) return null;

        const onFinal = p => {
            if (p.onGround || p.track === null) return null;
            if (p.gs !== null && p.gs > perf.vapp * 1.8) return null;
            if (p.vs !== null && p.vs > 300) return null; // climbing: departure, go-around
            // the last reports may come from low over the runway itself
            const m = this.alignedRunway(p, 400, r => [-16000, r.length * 0.7]);
            if (!m) return null;
            const agl = this.agl(p, m.runway.elevFt, qnh);
            if (agl === null || agl > 3000) return null;
            const toThreshold = m.runway.end(m.end).displaced - m.rel.along;
            return agl <= trigAgl || toThreshold <= trigDist ? { m, agl } : null;
        };
        const last = onFinal(pts[iLast]);
        if (!last) return null;
        let j = iLast;
        let hit = last;
        for (let k = iLast - 1; k >= 0; k--) {
            const h = onFinal(pts[k]);
            if (!h || h.m.runway !== last.m.runway || h.m.end !== last.m.end) break;
            j = k;
            hit = h;
        }
        // Not a departure: just after lift-off the first airborne points also sit low over the
        // runway on its heading. On the ground shortly before -> no landing to force.
        const B = pts[j];
        if (pts.some(p => p.onGround && p.t < B.t && B.t - p.t < 300)) return null;
        // ...and really descending: a reported descent rate, or height lost along the approach
        const chain = pts.slice(Math.max(0, j - 1), iLast + 1);
        const elev = hit.m.runway.elevFt;
        const h0 = this.agl(chain[0], elev, qnh);
        const h1 = this.agl(pts[iLast], elev, qnh);
        const descending = chain.some(p => p.vs !== null && p.vs <= -200) || (h0 !== null && h1 !== null && h0 - h1 >= 50);
        if (!descending) return null;
        // ground data showing the aircraft leave the runway: the roll-out follows it, no own taxi
        // and stop. Ground reports that end on the runway (coverage lost during the roll-out)
        // do not count - otherwise the aircraft stood at the last one until the data went stale.
        const stop = !pts.slice(iLast + 1).some(p => p.onGround && !this.onRunway(hit.m.runway, hit.m.end, p, 10));
        const ev = this.buildLanding(f, perf, pts, j, null, hit.m, Math.max(0, hit.agl), { forced: true, stop, holdSec: fl.stopHoldSec ?? 60 });
        ev.trigger = hit.agl <= trigAgl ? `height ${Math.round(hit.agl)} ft <= ${trigAgl} ft` : `threshold within ${trigDist} m`;
        return ev;
    }

    /**
     * Taxi from the end of the roll-out to the nearest taxiway beside the runway (ahead of the
     * aircraft), then stop there. Returns the synthetic points, or null without a taxi network.
     */
    taxiOff(r, e, sEnd, tEnd, vStart, ap, fieldFt) {
        const g = ap?.graph;
        if (!g) return null;
        const hdg = r.end(e).heading;
        const start = r.pointAt(e, sEnd);
        const [sx, sy] = ap.frame.toXY(start.lat, start.lon);
        const s1 = g.snap(sx, sy, hdg, 80) ?? g.snap(sx, sy, null, 200);
        if (!s1) {
            diag.write('procedures', { kind: 'taxioff-failed', why: 'no taxiway or runway edge near the end of the roll-out', runway: r.name, sEnd: Math.round(sEnd) });
            return null;
        }
        // Nearest exit taxiway beside the runway, always AHEAD of the aircraft (it never turns back to an
        // exit behind it) and leading on, not back: an exit whose taxiway points against the direction of the
        // roll-out would need a U-turn.
        const alongOf = n => r.rel(e, ...ap.frame.toLatLon(g.nodes[n].x, g.nodes[n].y)).along;
        const search = (minSide, hi) => {
            let found = null;
            for (let n = 0; n < g.parkingBase; n++) {
                const node = g.nodes[n];
                const nodeAlong = alongOf(n);
                if (nodeAlong < sEnd - AHEAD_TOL_M || nodeAlong > sEnd + hi) continue;
                const [lat, lon] = ap.frame.toLatLon(node.x, node.y);
                const side = Math.abs(r.rel(e, lat, lon).cross);
                if (side < minSide || side > 400) continue;
                const taxiEdge = g.adj[n].find(id => {
                    const ed = g.edges[id];
                    if (ed.type === PATH_RUNWAY) return false;
                    return alongOf(ed.a === n ? ed.b : ed.a) >= nodeAlong - 10; // leads on, not back
                });
                if (taxiEdge === undefined) continue;
                const cost = nodeAlong - sEnd + side;
                if (!found || cost < found.cost) found = { n, cost, taxiEdge };
            }
            return found;
        };
        const half = r.widthM / 2;
        const best = search(half + 35, 2500) ?? search(half + 15, 6000);
        if (!best) {
            diag.write('procedures', { kind: 'taxioff-failed', why: 'no exit taxiway found beside the runway', runway: r.name, sEnd: Math.round(sEnd), runwayLength: Math.round(r.length) });
            return null;
        }
        const E = g.edges[best.taxiEdge];
        const node = g.nodes[best.n];
        // The route must not start by driving back along the runway to a node behind the aircraft (the ends of
        // the snapped runway edge are often behind it) and turn round there: that showed as a sudden U-turn.
        const goal = { edge: best.taxiEdge, t: E.a === best.n ? 0 : 1, x: node.x, y: node.y };
        const poly = g.route(s1, goal, n => alongOf(n) < sEnd - BEHIND_M) ?? g.route(s1, goal);
        if (!poly) {
            diag.write('procedures', { kind: 'taxioff-failed', why: 'no route to the exit', runway: r.name, sEnd: Math.round(sEnd) });
            return null;
        }
        // clear the runway: continue a little along the exit taxiway
        const far = g.nodes[E.a === best.n ? E.b : E.a];
        const ext = Math.min(E.len * 0.5, 40);
        poly.push([node.x + ((far.x - node.x) / E.len) * ext, node.y + ((far.y - node.y) / E.len) * ext]);
        const line = new Polyline(roundCorners(poly, 25));
        if (line.length < 5) return null;

        const vTaxi = Math.min(vStart, TAXI_KT * MS_PER_KT);
        const points = [];
        const push = (t, d, v) => {
            const q = line.at(d);
            const [lat, lon] = ap.frame.toLatLon(q.x, q.y);
            points.push({ t, lat, lon, alt: null, altGeom: null, onGround: true, gs: v / MS_PER_KT, track: q.heading ?? hdg, vs: 0, synthetic: 'landing', fieldFt });
        };
        let d = 0;
        let v = vStart;
        let t = 0;
        let lastEmit = 0;
        const brakeAt = Math.max(0, line.length - STOP_DIST_M);
        while (d < brakeAt && t < 600) {
            t += 0.5;
            v = Math.max(vTaxi, v - TAXI_DECEL * 0.5);
            d = Math.min(brakeAt, d + v * 0.5);
            if (t - lastEmit >= 3) {
                push(tEnd + t, d, v);
                lastEmit = t;
            }
        }
        // brake to a stop over the remaining distance (constant deceleration)
        const rest = line.length - d;
        const tBrake = rest > 0.5 ? (2 * rest) / Math.max(v, 0.5) : 0;
        if (tBrake > 2) push(tEnd + t + tBrake / 2, d + rest * 0.75, v / 2);
        push(tEnd + t + tBrake, line.length, 0);
        return points;
    }

    buildLanding(f, perf, pts, iB, C, m, aglB, opt = {}) {
        const { runway: r, end: e } = m;
        const B = pts[iB];
        const thr = r.end(e).displaced;
        const tan = Math.tan((GLIDE_DEG * Math.PI) / 180);
        const sB = m.rel.along;
        const crossB = m.rel.cross;
        const relC = C ? r.rel(e, C.lat, C.lon) : null;
        const vApp = ((B.gs && B.gs > perf.vapp * 0.7 && B.gs < perf.vapp * 1.6) ? B.gs : perf.vapp) * MS_PER_KT;
        const vTD = vApp * 0.95;
        // flare: height, duration and length (sink rate from the glide path's down to TOUCHDOWN_FPM)
        const sinkGlide = tan * vApp * FT_PER_M; // ft/s
        const sinkTD = -TOUCHDOWN_FPM / 60;
        const flareFt = clamp((vApp / MS_PER_KT) * 0.25, 15, 35);
        const tFlare = (2 * flareFt) / (sinkGlide + sinkTD);
        const flareLen = (tFlare * (vApp + vTD)) / 2;
        let sTD = clamp(thr + perf.aim, thr + 60, r.length * 0.45);
        // On short final the flare starts where the data's own 3 deg path reaches the flare height. With
        // the aim point instead, an aircraft a little below the glide path (40-100 ft were common) was
        // lifted back onto it: it floated level at ~70 ft and then sank fast just before touchdown.
        if (aglB < SHORT_FINAL_FT) sTD = clamp(sB + Math.max(0, aglB - flareFt) / (tan * FT_PER_M) + flareLen, thr + 60, r.length * 0.45);
        // anchor already close to (or past) the aim point: touch down a little further on
        if (sTD < sB + 200) sTD = Math.min(sB + 200, r.length * 0.6);
        const gp = s => (sTD - s) * tan * FT_PER_M; // glide path height (ft) at along s
        const off0 = aglB - gp(sB); // how far off the glide path the data was at B
        const sFlare = Math.max(sB + 1, sTD - flareLen);
        let tTD = B.t + (sFlare - sB) / vApp + tFlare;
        const tTD0 = tTD;
        const hdg = r.end(e).heading;
        const fieldFt = r.elevFt;

        // roll-out: decelerate to taxi speed where the real data turns off the runway
        // (forced landing: only ground data counts, later approach points are not an exit)
        const later = pts.filter(p => p.t > (C ?? B).t && (C || p.onGround));
        const exit = later.find(p => !this.onRunway(r, e, p, 10) || (p.gs ?? 99) < 25);
        const vExit = Math.min(25, exit?.gs ?? 20) * MS_PER_KT;
        let sExit = exit ? clamp(r.rel(e, exit.lat, exit.lon).along, sTD + 250, r.length - 50) : null;
        let d = sExit ? (vTD * vTD - vExit * vExit) / (2 * (sExit - sTD)) : perf.decel;
        d = clamp(d, 0.6, 3.0);
        const rollTime = (vTD - vExit) / d;
        // Forced landing (the receiver lost the aircraft over the runway): the real ground report
        // can come earlier than the modelled roll-out would reach it. The touchdown is then moved
        // earlier (a faster approach) instead of teleporting the aircraft to the exit within seconds.
        if (opt.forced && exit && tTD + rollTime > exit.t - 1) {
            tTD = Math.max(B.t + (sTD - sB) / (vApp * 1.5), exit.t - rollTime - 1);
        }
        const tScale = (tTD - B.t) / (tTD0 - B.t);

        const points = [];
        // approach: points every ~6 s from B to the flare, converging onto centreline and glide path
        // (the offset from the glide path fades linearly in distance: no level-off, no dive)
        const glideAgl = s => Math.max(flareFt, (sFlare - s) * tan * FT_PER_M + flareFt);
        const off = aglB - glideAgl(sB);
        const step = vApp * 6;
        for (let s = sB + step; s < sFlare - vApp * 2; s += step) {
            const w = (sFlare - s) / (sFlare - sB);
            const t = B.t + ((s - sB) / vApp) * tScale;
            const { lat, lon } = r.pointAt(e, s, crossB * w * w);
            points.push({
                t, lat, lon, alt: null, altGeom: null, aglFt: Math.max(flareFt, glideAgl(s) + off * w), fieldFt,
                onGround: false, gs: vApp / MS_PER_KT, track: hdg, vs: -sinkGlide * 60, synthetic: 'landing',
            });
        }
        // flare: one point a second, the sink rate easing linearly to the touchdown rate
        const tF0 = tTD - tFlare * tScale;
        for (let k = 0; k * 1 < tFlare - 0.5; k++) {
            const tau = k;
            const h = flareFt - sinkGlide * tau + ((sinkGlide - sinkTD) * tau * tau) / (2 * tFlare);
            const v = vApp - ((vApp - vTD) * tau) / tFlare;
            const s = sFlare + vApp * tau - ((vApp - vTD) * tau * tau) / (2 * tFlare);
            points.push({
                t: tF0 + tau * tScale, ...r.pointAt(e, s), alt: null, altGeom: null, aglFt: Math.max(0.5, h), fieldFt,
                onGround: false, gs: v / MS_PER_KT, track: hdg, vs: -(sinkGlide - ((sinkGlide - sinkTD) * tau) / tFlare) * 60 / tScale,
                synthetic: 'landing',
            });
        }
        // touchdown: arrives with the touchdown sink rate (the vertical curve's end slope, see flight.js)
        points.push({ ...this.groundPt(r, e, sTD, tTD, vTD / MS_PER_KT, hdg, 'landing'), tdVs: TOUCHDOWN_FPM / tScale });

        for (let dt = 3; dt < rollTime; dt += 3) {
            const s = sTD + vTD * dt - 0.5 * d * dt * dt;
            points.push(this.groundPt(r, e, s, tTD + dt, (vTD - d * dt) / MS_PER_KT, hdg, 'landing'));
        }
        const sEnd = sTD + vTD * rollTime - 0.5 * d * rollTime * rollTime;
        const tEnd = tTD + rollTime;
        points.push(this.groundPt(r, e, sEnd, tEnd, vExit / MS_PER_KT, hdg, 'landing'));
        sExit ??= sEnd;

        // forced landing without further data: taxi off the runway and stop
        let tStop = null;
        let taxi = null;
        if (opt.stop) {
            const taxiPts = this.taxiOff(r, e, sEnd, tEnd, vExit, m.airport, fieldFt);
            if (taxiPts?.length) {
                points.push(...taxiPts);
                taxi = 'taxiway';
            } else {
                // no taxi network (OurAirports data): stop straight ahead on the runway
                const a = 1.0;
                const tb = vExit / a;
                points.push(this.groundPt(r, e, Math.min(sEnd + (vExit * tb) / 2, r.length - 30), tEnd + tb, 0, hdg, 'landing'));
                taxi = 'runway';
            }
            tStop = points[points.length - 1].t;
        }
        // last data point this landing accounts for: removal waits for nothing newer
        const tDataEnd = Math.max(tStop ?? 0, ...pts.filter(p => !p.synthetic).map(p => p.t));

        // suppress raw points of the final approach, touchdown and roll-out that are on/near the runway
        // (forced: everything up to the stop, the synthetic taxi replaces what little data there is)
        const suppress = opt.stop && tStop !== null
            ? pts.filter(p => !p.synthetic && p.t > B.t)
            : pts.filter(p => !p.synthetic && p.t > B.t && p.t <= tEnd + 2 && (this.onRunway(r, e, p, 60) || !p.onGround));
        return {
            kind: 'landing', tKey: tTD, tTD, tEnd, flare: perf.flare, airport: m.airport.icao, runway: r.end(e).ident, runwaySource: r.source,
            touchdownAlong: Math.round(sTD), exitAlong: Math.round(sExit), decel: Math.round(d * 100) / 100,
            vAppKt: Math.round(vApp / MS_PER_KT), glideOffsetFt: Math.round(off0),
            anchor: { t: B.t, agl: Math.round(aglB), along: Math.round(sB), cross: Math.round(crossB) },
            dataTouchdownAlong: relC ? Math.round(relC.along) : null, points, suppress,
            forced: !!opt.forced, taxi, tStop, tDataEnd, tRemove: tStop === null ? null : tDataEnd + (opt.holdSec ?? 60),
        };
    }
}

export { distanceM };
