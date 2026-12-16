// Runway protection: while the player is on final, on the runway or taking off, traffic on
// the ground does not enter that runway - it stops at the hold-short line (or at the edge of
// the runway if it is already closer than that) and goes on when the player has left the
// runway. The waiting time becomes the usual playback delay (separation.js), so the real
// track is only played back later, nothing is invented.
//
// Active while (checked every plan step, ~5 per second):
//   approach: airborne, below `maxAglFt` above the runway, heading within HDG_TOL of the
//             runway, on the extended centreline (lateral limit grows with the distance) up to
//             `approachNm` before the threshold, not climbing (vs <= CLIMB_FPM)
//   over rwy: airborne low over the runway, aligned with it (flare, go-around, climb-out)
//   runway  : on the ground on the runway surface (take-off roll, roll-out, backtrack)
// Released when none of that holds for RELEASE_S, or after `maxHoldSec` in total.
// Aircraft already on the runway (or on another runway, or faster than MOVING_KT) are not held.
import { distanceM } from './geo.js';
import { diag } from './diag.js';
import { log } from './log.js';

const HDG_TOL = 30; // deg between the player's heading and the runway
const CLIMB_FPM = 500; // on approach: not climbing faster than this
const OVER_RWY_AGL_FT = 1000; // over the runway: below this
const RELEASE_S = 3; // conditions must fail this long before the runway is released
const MOVING_KT = 45; // traffic faster than this is rolling on a runway: never held
const SURFACE_MARGIN_M = 10; // "on the runway" for traffic: half width + this
const END_EXT_M = 60; // the zone extends this far beyond both runway ends
const VS_SMOOTH = 0.3;

export class RunwayProtect {
    constructor(cfg, airports) {
        this.cfg = cfg;
        this.airports = airports;
        this.active = null; // { airport, runway, end, ident, mode, since, lastMatch }
        this.prev = null; // previous player sample for the vertical speed
        this.vs = 0;
    }

    get opts() {
        return this.cfg.runwayProtect ?? {};
    }

    get enabled() {
        return !!this.airports && this.opts.enabled !== false;
    }

    /** Updates the state from the player's position. Returns the active protection or null. */
    update(user, now) {
        if (!this.enabled || !user || !Number.isFinite(user.lat) || !Number.isFinite(user.heading)) {
            if (this.active) this.release(now, !this.enabled ? 'disabled' : 'no player data');
            this.prev = null;
            return null;
        }
        this.updateVs(user, now);
        const a = this.active;
        if (a && now - a.since > (this.opts.maxHoldSec ?? 300)) {
            // timed out: do not take the same runway again until the player has left it
            this.release(now, `timeout ${this.opts.maxHoldSec ?? 300} s`);
            this.blocked = { runway: a.runway, until: Infinity };
        }
        const m = this.match(user);
        if (this.blocked && (!m || m.runway !== this.blocked.runway)) this.blocked = null;
        if (m && !this.blocked) {
            if (!this.active || this.active.runway !== m.runway) {
                if (this.active) this.release(now, `player now on ${m.ident}`);
                this.active = { ...m, since: now, lastMatch: now };
                log.info(`Runway ${m.airport.icao} ${m.ident} protected (${m.mode}) - ground traffic holds short`);
                diag.write('separation', { ev: 'runway-protect', on: true, airport: m.airport.icao, runway: m.ident, mode: m.mode, ...this.userInfo(user, m) });
            } else {
                if (m.mode !== this.active.mode) diag.write('separation', { ev: 'runway-protect-mode', airport: m.airport.icao, runway: m.ident, mode: m.mode, ...this.userInfo(user, m) });
                Object.assign(this.active, { mode: m.mode, end: m.end, ident: m.ident, lastMatch: now });
            }
        } else if (this.active && now - this.active.lastMatch > RELEASE_S) {
            this.release(now, this.reason(user));
        }
        return this.active;
    }

    updateVs(user, now) {
        if (this.prev && now > this.prev.t + 0.05 && Number.isFinite(user.alt)) {
            const vs = ((user.alt - this.prev.alt) / (now - this.prev.t)) * 60;
            this.vs += (vs - this.vs) * VS_SMOOTH;
        }
        if (Number.isFinite(user.alt)) this.prev = { alt: user.alt, t: now };
    }

    /** The runway the player is using now, or null. The protected runway is preferred. */
    match(user) {
        const o = this.opts;
        const maxAgl = o.maxAglFt ?? 2000;
        const approachM = (o.approachNm ?? 8) * 1852;
        let best = null;
        for (const ap of this.airports.nearby(user.lat, user.lon, approachM + 8000)) {
            for (const r of ap.runways) {
                let m = null;
                if (user.onGround) {
                    if (!r.contains(user.lat, user.lon, 0)) continue;
                    const e = r.endFor(user.heading, 90) ?? 0;
                    m = { mode: 'runway', end: e, score: Math.abs(r.rel(e, user.lat, user.lon).cross) };
                } else {
                    const e = r.endFor(user.heading, HDG_TOL);
                    if (e === null) continue;
                    const rel = r.rel(e, user.lat, user.lon);
                    const agl = user.alt - r.elevFt;
                    if (!Number.isFinite(agl) || agl > maxAgl) continue;
                    const before = Math.max(0, -rel.along);
                    if (rel.along < -approachM || rel.along > r.length + 300) continue;
                    if (Math.abs(rel.cross) > r.widthM / 2 + 60 + before * 0.1) continue; // ~6 deg cone
                    if (rel.along < -300) {
                        if (this.vs > CLIMB_FPM) continue;
                        m = { mode: 'approach', end: e, score: Math.abs(rel.cross) };
                    } else {
                        if (agl > OVER_RWY_AGL_FT) continue;
                        m = { mode: 'over runway', end: e, score: Math.abs(rel.cross) };
                    }
                }
                if (this.active?.runway === r) m.score -= 1000;
                if (!best || m.score < best.score) best = { ...m, airport: ap, runway: r, ident: r.end(m.end).ident };
            }
        }
        return best;
    }

    reason(user) {
        if (user.onGround) return 'player left the runway';
        if (this.vs > CLIMB_FPM) return 'player climbing (go-around / departed)';
        return 'player no longer on final';
    }

    release(now, why) {
        const a = this.active;
        if (!a) return;
        this.active = null;
        log.info(`Runway ${a.airport.icao} ${a.ident} released: ${why} (protected ${Math.round(now - a.since)} s)`);
        diag.write('separation', { ev: 'runway-protect', on: false, airport: a.airport.icao, runway: a.ident, why, sec: Math.round(now - a.since) });
    }

    userInfo(user, m) {
        const rel = m.runway.rel(m.end, user.lat, user.lon);
        return {
            along: Math.round(rel.along), cross: Math.round(rel.cross), agl: Math.round(user.alt - m.runway.elevFt),
            vs: Math.round(this.vs), gs: Math.round(user.gs ?? 0), onGround: !!user.onGround,
        };
    }

    /**
     * Distance along a predicted ground path (array of {lat, lon, onGround, gs}) to where the
     * aircraft must stop to keep off the protected runway, or null if it need not stop.
     */
    stopOnPath(path) {
        const a = this.active;
        const p0 = path[0];
        if (!a || !p0?.onGround) return null;
        if ((p0.gs ?? 0) > MOVING_KT) return null;
        const r = a.runway;
        // already on the protected runway (or on another one): let it clear / go on
        for (const x of a.airport.runways) if (x.contains(p0.lat, p0.lon, SURFACE_MARGIN_M)) return null;
        const holdM = Math.max(this.opts.holdShortM ?? 75, r.widthM / 2 + SURFACE_MARGIN_M);
        const inside = (p, lim) => {
            const rel = r.rel(0, p.lat, p.lon);
            return Math.abs(rel.cross) <= lim && rel.along >= -END_EXT_M && rel.along <= r.length + END_EXT_M;
        };
        // between the hold-short line and the runway edge already: stop at the edge
        const lim = inside(p0, holdM) ? r.widthM / 2 + SURFACE_MARGIN_M : holdM;
        let d = 0;
        for (let k = 1; k < path.length; k++) {
            const p = path[k];
            if (!p.onGround) return null; // takes off before reaching it (another runway)
            if (inside(p, lim)) return d;
            d += distanceM(path[k - 1].lat, path[k - 1].lon, p.lat, p.lon);
        }
        return null;
    }

    /** For the UI. */
    info() {
        const a = this.active;
        return a ? { airport: a.airport.icao, runway: a.ident, mode: a.mode } : null;
    }
}
