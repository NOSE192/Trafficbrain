// Parked (static) aircraft so that the gates of the player's airport do not look empty,
// plus user-released parking spots.
//
// - Only at the priority airport (or, during the approach, at the destination - see
//   updateStaticAirport() in main.js), and only with the sim's own parking data (so the
//   spots match the installed scenery).
// - The model fits the spot: heavy gate -> widebody, medium -> A320/B737, small -> regional,
//   cargo ramp -> freighter, GA ramp -> light aircraft. Airlines are taken from the traffic
//   actually seen at the airport.
// - Live traffic always wins: a static aircraft is removed as soon as a real one comes to
//   its spot, and none are placed at the player's own position.
// - Terminals: an airline parks where it really does. Filters, strongest first: the size of the
//   spot (A380 / B747-8 only on code F stands), terminal rules from config.json, airline codes of
//   the scenery, bundled terminal rules (resources/gate-rules.json), where the airline was seen
//   parked by the live traffic. When no installed livery passes, the weakest filters are relaxed
//   (learned, then bundled rules) - never the stronger ones: the spot stays empty instead.
// - A spot released by the user gets no static aircraft, and live aircraft standing there
//   are hidden.
import { distanceM } from './geo.js';
import { PARKING_TYPE as PT } from './airport.js';
import { log } from './log.js';
import { diag } from './diag.js';
import { gateRulesFor, zoneOf, RULE_LEVEL } from './gaterules.js';
import { iataToIcao } from './flight.js';

const CLASS_TYPES = {
    heavy: ['B77W', 'B772', 'A333', 'A332', 'B789', 'B788', 'A359', 'B744', 'A388', 'B763', 'A346', 'B77L'],
    narrow: ['A320', 'A20N', 'A321', 'A21N', 'B738', 'B38M', 'A319', 'B739', 'B737', 'B733', 'B734'],
    regional: ['E190', 'E170', 'CRJ7', 'BCS3', 'BCS1', 'AT76', 'AT75', 'DH8D', 'SU95'],
    cargo: ['B738', 'B734', 'B733', 'AT75', 'A321'],
    cargoHeavy: ['B763', 'B77L', 'B744', 'B748', 'A306', 'A332'],
    bizjet: ['LJ25', 'C25C', 'C56X'],
    ga: ['P28A', 'C172', 'C152', 'SR22'],
};
const CARGO_AIRLINES = ['FDX', 'UPS', 'DHK', 'BCS', 'GTI', 'CLX', 'ABW', 'CKS', 'CAO', 'QTR'];
// airlines that only fly freight: never at passenger gates, always on cargo ramps
const CARGO_ONLY = new Set(['FDX', 'UPS', 'DHK', 'DHX', 'BCS', 'DAE', 'GTI', 'CLX', 'ABW', 'CKS', 'CAO', 'BOX', 'NCA', 'ABX',
    'ATN', 'AJT', 'KFS', 'MXY', 'SRR', 'TAY', 'GEC', 'CKK', 'CSS', 'LCO', 'MPH', 'ICV', 'RCH', 'AZG', 'WGN', 'FTH']);
// which aircraft classes a spot class takes, with a preference weight
const ACCEPTS = {
    heavy: { heavy: 1, narrow: 0.1 },
    narrow: { narrow: 1, regional: 0.4 },
    regional: { regional: 1 },
    cargoHeavy: { heavy: 1, narrow: 0.3 },
    cargo: { narrow: 1, regional: 0.5 },
    bizjet: { bizjet: 1, ga: 0.2 },
    ga: { ga: 1 },
};
// regional aircraft much smaller than a narrow-body: not on narrow-body gates of at least BIG_STAND_M radius
const SMALL_REGIONAL = new Set(['CRJ1', 'CRJ2', 'CRJ7', 'CRJ9', 'CRJX', 'E135', 'E145', 'E170', 'E75L', 'E75S', 'F70', 'RJ85', 'RJ1H',
    'AT43', 'AT45', 'AT46', 'AT72', 'AT73', 'AT75', 'AT76', 'DH8A', 'DH8B', 'DH8C', 'DH8D', 'SF34', 'SB20', 'JS41', 'D328', 'J328']);
const BIG_STAND_M = 20;
const NEIGHBOUR_M = 160; // gates within this distance count as the same terminal area
const STAND_SAME_M = 10; // a learned stand this close is the spot itself
const COOLDOWN_MS = 15 * 60 * 1000; // after live traffic used a spot, leave it empty for a while
// fill order: airline gates first, then cargo, GA last (lower = earlier)
// gates biggest first: a stand split into smaller ones (MARS) is filled with its big aircraft, the small
// sub-spots (regional jets far from the jetways) only if nothing overlapping is placed
const CLASS_ORDER = { heavy: 0, narrow: 0.1, regional: 0.2, cargoHeavy: 1, cargo: 1, bizjet: 2, ga: 2 };
// airline liveries need to know who flies here: wait for this many airline samples...
const MIN_AIRLINE_SAMPLES = 8;
// ...but not longer than this after arriving at the airport
const MAX_AIRLINE_WAIT_MS = 60000;
const MAX_CREATES_PER_TICK = 2;
// the same livery on more spots than this looks like a copy-paste apron: other liveries are preferred
const GATE_CLASSES = new Set(['heavy', 'narrow', 'regional']);
const SAME_TITLE_MAX = 2;
const SAME_TITLE_HARD_MAX = 4; // never more copies than this: the spot stays empty instead
const DIVERSITY_TRIES = 8;
// Approximate half wingspan (m) of the aircraft placed for each class. Sceneries often have
// overlapping spots (one big stand with two smaller ones inside it, "MARS" gates): only one
// of them may be used at a time, so wingtips of neighbours must not overlap.
const HALF_SPAN = { heavy: 32, cargoHeavy: 32, narrow: 18, cargo: 18, regional: 14, bizjet: 9, ga: 6 };
// Gates: the spot circle is sized for the largest aircraft and the jetway / stop line is at its
// front edge. A smaller aircraft at the centre stands far from the jetway, so it is moved forward
// until its nose is NOSE_GAP_M short of the front edge. Length (m) per type, else per class.
const LENGTH_M = {
    A318: 31.4, A319: 33.8, A19N: 33.8, A320: 37.6, A20N: 37.6, A321: 44.5, A21N: 44.5, BCS1: 35, BCS3: 38.7,
    B712: 37.8, B733: 33.4, B734: 36.4, B735: 31, B736: 31.2, B737: 33.6, B738: 39.5, B739: 42.1, B37M: 35.6,
    B38M: 39.5, B39M: 42.2, B3XM: 43.8, B752: 47.3, B753: 54.4, B762: 48.5, B763: 54.9, B764: 61.4, B772: 63.7,
    B77L: 63.7, B773: 73.9, B77W: 73.9, B778: 70.9, B779: 76.7, B788: 56.7, B789: 62.8, B78X: 68.3, B744: 70.7,
    B748: 76.3, A306: 54.1, A310: 46.7, A332: 58.8, A333: 63.7, A338: 58.8, A339: 63.7, A343: 63.6, A346: 75.3,
    A359: 66.8, A35K: 73.8, A388: 72.7, MD11: 61.6, MD82: 45, MD83: 45, MD88: 45, MD90: 46.5,
    E135: 26.3, E145: 29.9, E170: 29.9, E75L: 31.7, E75S: 31.7, E190: 36.2, E195: 38.7, E290: 36.2, E295: 41.5,
    CRJ1: 26.8, CRJ2: 26.8, CRJ7: 32.5, CRJ9: 36.4, CRJX: 39.1, SU95: 29.9, F70: 30.9, F100: 35.5, RJ85: 28.6,
    RJ1H: 31, B462: 28.6, B463: 31, AT43: 22.7, AT45: 22.7, AT46: 22.7, AT72: 27.2, AT75: 27.2, AT76: 27.2,
    DH8A: 22.3, DH8C: 25.7, DH8D: 32.8, SF34: 19.7, SB20: 27.3, D328: 21.3, J328: 21.3,
};
const CLASS_LENGTH_M = { heavy: 64, narrow: 38, regional: 30, bizjet: 20, ga: 9 };
const NOSE_GAP_M = 3;
// Better than the radius: the jetway of the gate (SimConnect jetway data). Sceneries put the spot
// circle anywhere from 5 to 50+ m behind the jetway rotunda (EGCC), so the aircraft is moved
// forward until its nose is JETWAY_NOSE_M behind the rotunda: the L1 door is then next to it.
const JETWAY_NOSE_M = 6;
const JETWAY_MAX_FORWARD_M = 45;
const JETWAY_MAX_CROSS_M = 45; // a rotunda further to the side does not belong to this stand
const LIVE_HALF_SPAN = 20; // live aircraft: size unknown here, assume a typical airliner
const WINGTIP_GAP = 3;
const PLACE_FRAMES = 90; // keep setting the position for ~3 s until the object settled
// cold & dark: everything off. The AI may start the engines again - they are shut down again,
// at most every ENGINE_RECHECK_MS, and after ENGINE_MAX_STOPS tries the object is left alone.
const COLD_DARK = { gear: true, flaps: 0, nav: false, beacon: false, strobe: false, landing: false, taxi: false, logo: false, wing: false, cabin: false, recognition: false, panel: false };
const PARKED_LIGHTS = { gear: true, flaps: 0, nav: true, beacon: false, strobe: false, landing: false, taxi: false };
const ENGINE_RECHECK_MS = 5000;
const ENGINE_MAX_STOPS = 6;
// Code F aircraft (wingspan 65-80 m) need a stand of that size: spot radius at least this, or a
// heavy stand with no other stand closer than CODE_F_SPACING_M (sceneries often give every wide-body
// stand the same small radius - iniBuilds OMDB: 32 m everywhere, the A380 gates are just 90 m apart).
const CODE_F = new Set(['A388', 'B748', 'A124', 'A225']);
const CODE_F_MIN_RADIUS_M = 38;
const CODE_F_HALF_SPAN = 40;
const CODE_F_SPACING_M = 2 * CODE_F_HALF_SPAN + WINGTIP_GAP;
// the same for wide-bodies on heavy gates with a radius under 26 m
const HEAVY_SPACING_M = 2 * HALF_SPAN.heavy + WINGTIP_GAP;
// Learned terminals: an airline seen parked at least LEARN_MIN times at the airport parks only
// within LEARN_AREA_M of a stand where it was seen (gates only; ramps are shared).
const LEARN_MIN = 5;
const LEARN_AREA_M = 350;
// The same for the airline codes of the scenery: an airline coded at some stands parks at those or
// at stands without codes within this distance of them.
const CODE_AREA_M = 350;
// filters that may be relaxed when nothing passes (see violation())
const RELAX_MAX = RULE_LEVEL.bundled;

function hash(s) {
    let h = 2166136261;
    for (let i = 0; i < s.length; i++) h = Math.imul(h ^ s.charCodeAt(i), 16777619);
    return h >>> 0;
}

/**
 * Distance from parking node `idx` to the nearest neighbouring parking spot of the airport, metres.
 * Spots that are alternatives of this one are not neighbours: the same spot twice, and the halves of a
 * MARS stand (two small spots inside a big one) - the overlap check keeps those from being used together.
 */
function nearestParkingM(g, idx) {
    const a = g.nodes[idx];
    const ra = a.radius ?? 0;
    let best = Infinity;
    for (let i = g.parkingBase; i < g.nodes.length; i++) {
        const b = g.nodes[i];
        if (i === idx || !Number.isFinite(b.x)) continue;
        const d = Math.hypot(a.x - b.x, a.y - b.y);
        if (d <= 5 || d < 0.75 * Math.max(ra, b.radius ?? 0)) continue;
        if (d < best) best = d;
    }
    return best;
}

export class Statics {
    constructor(cfg, sim, models, fleet) {
        this.cfg = cfg;
        this.sim = sim;
        this.models = models;
        this.fleet = fleet;
        this.icao = null;
        this.spots = new Map(); // key -> spot state
        this.byObject = new Map(); // objectId -> key
        this.reserved = new Map(); // key -> { icao, idx, label }
    }

    get opts() {
        return { enabled: true, density: 0.7, max: 80, ga: true, cargo: true, flipHeading: false, coldDark: true, learnGates: true, ...(this.cfg.static ?? {}) };
    }

    /** Spot class for a parking, or null if no static aircraft should go there. */
    /** g, i: the taxi graph and the node index (for the distance to the neighbours). */
    classFor(n, g = null, i = -1) {
        const o = this.opts;
        const r = n.radius ?? 0;
        let cls = null;
        switch (n.type) {
            case PT.GATE_HEAVY: case PT.GATE_EXTRA: cls = 'heavy'; break;
            case PT.GATE_MEDIUM: cls = 'narrow'; break;
            case PT.GATE_SMALL: cls = 'regional'; break;
            case PT.RAMP_CARGO: cls = o.cargo ? (r >= 28 ? 'cargoHeavy' : 'cargo') : null; break;
            case PT.RAMP_GA_LARGE: cls = o.ga ? (r >= 12 ? 'bizjet' : 'ga') : null; break;
            case PT.RAMP_GA: case PT.RAMP_GA_SMALL: case PT.RAMP_GA_MEDIUM: case PT.RAMP_GA_EXTRA: cls = o.ga ? 'ga' : null; break;
            default: cls = null;
        }
        // sceneries do not always size gates consistently: do not put a widebody on a small spot -
        // unless the neighbours are far enough for a widebody's wings (the radius is just too small then)
        if (cls === 'heavy' && r > 0 && r < 26 && !(g && nearestParkingM(g, i) >= HEAVY_SPACING_M)) cls = 'narrow';
        if (cls === 'narrow' && r > 0 && r < 15) cls = 'regional';
        if (cls === 'regional' && r > 0 && r < 10) cls = o.ga ? 'ga' : null;
        return cls;
    }

    /**
     * Once a second.
     * home: priority airport (or null); user: player position; flights: live Flight objects;
     * paused: injection paused.
     */
    tick(home, user, flights, paused) {
        const o = this.opts;
        const ap = home?.source === 'msfs' && home.graph ? home : null;
        if (!o.enabled || !ap || paused || !this.sim.connected) {
            if (this.spots.size) this.clear(!o.enabled ? 'disabled' : paused ? 'paused' : 'left the airport');
            this.icao = null;
            return;
        }
        this.keepEnginesOff();
        const sig = `${o.ga}|${o.cargo}|${o.flipHeading}|${o.coldDark}|${o.learnGates}|${JSON.stringify(o.gateRules?.[ap.icao] ?? null)}`;
        if (this.icao !== ap.icao || this.sig !== sig) {
            if (this.spots.size) this.clear(this.icao !== ap.icao ? 'airport changed' : 'settings changed');
            this.icao = ap.icao;
            this.sig = sig;
            this.build(ap);
        }
        this.airlines = this.airlinesAt(ap, flights);
        this.ap = ap;
        this.mixCache = null; // recomputed lazily for this tick
        this.indexCodes(ap); // the scenery's codes arrive some time after the parkings

        const now = Date.now();
        const live = [];
        for (const f of flights) {
            const st = f.last;
            if (st?.onGround && st.gs < 25) live.push({ lat: st.lat, lon: st.lon, gs: st.gs, cs: f.label, shown: f.objectId !== undefined });
            // the newest received positions are ahead of the displayed one (buffer delay): a static
            // aircraft leaves its spot before the arriving one gets there, not when it is in the way
            const act = f.active();
            for (let i = Math.max(0, act.length - 3); i < act.length; i++) {
                const p = act[i];
                if (p.onGround && (p.gs ?? 0) < 25) live.push({ lat: p.lat, lon: p.lon, gs: p.gs ?? 0, cs: f.label, shown: f.objectId !== undefined });
            }
        }

        // which spots may hold a static aircraft right now
        const eligible = [];
        for (const sp of this.spots.values()) {
            sp.occupant = null;
            if (this.reserved.has(sp.key)) {
                sp.occupant = { kind: 'reserved' };
                this.removeStatic(sp, 'released by user');
                continue;
            }
            if (user && distanceM(user.lat, user.lon, sp.lat, sp.lon) < sp.radius + 20) {
                sp.occupant = { kind: 'user' };
                this.removeStatic(sp, 'player aircraft there');
                continue;
            }
            const half = HALF_SPAN[sp.cls];
            const occ = live.find(l => distanceM(l.lat, l.lon, sp.lat, sp.lon) < half + LIVE_HALF_SPAN + (l.gs < 1 ? WINGTIP_GAP : 15));
            if (occ) {
                sp.occupant = { kind: 'live', cs: occ.cs };
                if (sp.objectId !== undefined || sp.creating) {
                    this.removeStatic(sp, `live traffic ${occ.cs}`);
                    sp.cooldownUntil = now + COOLDOWN_MS;
                }
                continue;
            }
            if (sp.cooldownUntil && now < sp.cooldownUntil) continue;
            eligible.push(sp);
        }

        // fill up to the target count, in a stable per-airport order
        const target = Math.min(o.max, Math.round(o.density * this.spots.size));
        let have = [...this.spots.values()].filter(sp => sp.objectId !== undefined || sp.creating).length;
        let created = 0;
        for (const sp of eligible) {
            if (sp.objectId !== undefined || sp.creating) continue;
            if (have >= target || created >= MAX_CREATES_PER_TICK) break;
            if (!this.readyFor(sp.cls)) continue;
            const clash = this.clashWith(sp);
            if (clash) {
                sp.blockedBy = clash.label;
                continue;
            }
            sp.blockedBy = null;
            if (this.create(sp)) {
                have++;
                created++;
            }
        }
        // too many (density lowered): remove the last ones
        if (have > target) {
            const extra = [...this.spots.values()].filter(sp => sp.objectId !== undefined).slice(target);
            for (const sp of extra) this.removeStatic(sp, 'over limit');
        }
    }

    build(ap) {
        const g = ap.graph;
        this.fleet?.bindAirport(ap);
        this.rules = gateRulesFor(this.cfg, ap.icao);
        this.codeIndex = null;
        const list = [];
        for (let i = g.parkingBase; i < g.nodes.length; i++) {
            const n = g.nodes[i];
            if (!Number.isFinite(n.x)) continue;
            const cls = this.classFor(n, g, i);
            if (!cls) continue;
            const [lat, lon] = ap.frame.toLatLon(n.x, n.y);
            const key = `${ap.icao}#${i}`;
            const zone = zoneOf(this.rules, lat, lon, n.label);
            list.push({ key, icao: ap.icao, idx: i, lat, lon, x: n.x, y: n.y, heading: n.heading, radius: n.radius ?? 20, label: n.label, type: n.type, cls, zone, order: hash(key) });
        }
        list.sort((a, b) => CLASS_ORDER[a.cls] - CLASS_ORDER[b.cls] || a.order - b.order);
        for (const sp of list) sp.codeF = sp.radius >= CODE_F_MIN_RADIUS_M || ((sp.cls === 'heavy' || sp.cls === 'cargoHeavy') && nearestParkingM(g, sp.idx) >= CODE_F_SPACING_M);
        this.builtAt = Date.now();
        for (const sp of list) this.spots.set(sp.key, sp);
        // neighbours close enough that their aircraft could touch (for the overlap check)
        let overlapping = 0;
        for (const a of list) {
            a.near = list.filter(b => b !== a && distanceM(a.lat, a.lon, b.lat, b.lon) < HALF_SPAN.heavy * 2 + WINGTIP_GAP);
            if (a.near.some(b => distanceM(a.lat, a.lon, b.lat, b.lon) < HALF_SPAN[a.cls] + HALF_SPAN[b.cls] + WINGTIP_GAP)) overlapping++;
        }
        this.overlapping = overlapping;
        const byCls = {};
        for (const sp of list) byCls[sp.cls] = (byCls[sp.cls] ?? 0) + 1;
        this.requestJetways(ap.icao);
        log.info(`Parked aircraft: ${list.length} usable spots at ${ap.icao}`);
        diag.write('statics', { ev: 'spots', icao: ap.icao, spots: list.length, byClass: byCls, parkings: g.nodes.length - g.parkingBase, overlappingSpots: this.overlapping });
        if (this.rules) {
            const byZone = {};
            for (const sp of list) byZone[sp.zone?.name ?? '-'] = (byZone[sp.zone?.name ?? '-'] ?? 0) + 1;
            const codeF = list.filter(sp => sp.codeF).length;
            log.info(`Terminal rules for ${ap.icao} (${this.rules.source}): ${Object.entries(byZone).map(([z, n]) => `${z} ${n}`).join(', ')}`);
            diag.write('statics', { ev: 'zones', icao: ap.icao, source: this.rules.source, byZone, codeFSpots: codeF,
                spots: list.map(sp => ({ idx: sp.idx, label: sp.label, cls: sp.cls, r: Math.round(sp.radius), zone: sp.zone?.name ?? null })) });
        }
    }

    /**
     * Airlines seen around the airport (weighted by count), for realistic liveries. Uses the
     * latest received position, so it works right after the first data arrives (no need to
     * wait for the display buffer).
     */
    airlinesAt(ap, flights) {
        const out = [];
        for (const f of flights) {
            const a = f.airline;
            if (!a) continue;
            const act = f.active();
            const p = act[act.length - 1];
            if (p && distanceM(ap.lat, ap.lon, p.lat, p.lon) < 60000) out.push(a);
        }
        return out;
    }

    /** A neighbouring spot whose aircraft would overlap with one placed at `sp`, or null. */
    clashWith(sp) {
        for (const o of sp.near ?? []) {
            if (o.objectId === undefined && !o.creating) continue;
            const half = CODE_F.has(o.model?.type) ? CODE_F_HALF_SPAN : HALF_SPAN[o.cls];
            if (distanceM(sp.lat, sp.lon, o.lat, o.lon) < HALF_SPAN[sp.cls] + half + WINGTIP_GAP) return o;
        }
        return null;
    }

    /** Airline-livery classes wait until enough airlines are known (or a minute passed). */
    readyFor(cls) {
        if (cls === 'ga' || cls === 'bizjet' || cls === 'cargo' || cls === 'cargoHeavy') return true;
        if (this.getMix().fromFile > 0) return true; // statistics file: known right away
        return this.airlines.length >= MIN_AIRLINE_SAMPLES || Date.now() - (this.builtAt ?? 0) > MAX_AIRLINE_WAIT_MS;
    }

    getMix() {
        this.mixCache ??= this.fleet ? this.fleet.mix(this.icao) : { entries: [], fromFile: 0, learned: 0 };
        return this.mixCache;
    }

    /** Airlines standing on nearby gates (placed statics + learned from live traffic): terminal areas. */
    neighbourAirlines(sp) {
        const out = new Map();
        for (const o of this.spots.values()) {
            if (o === sp || (o.objectId === undefined && !o.creating)) continue;
            const d = distanceM(sp.lat, sp.lon, o.lat, o.lon);
            const a = o.model?.airline;
            if (d <= NEIGHBOUR_M && a) out.set(a, (out.get(a) ?? 0) + 1 - d / NEIGHBOUR_M);
        }
        for (const st of this.fleet?.stands(this.icao) ?? []) {
            const d = distanceM(sp.lat, sp.lon, st.lat, st.lon);
            if (d < STAND_SAME_M || d > NEIGHBOUR_M) continue; // the spot itself: learnedAt()
            for (const [a, n] of st.airlines) out.set(a, (out.get(a) ?? 0) + (1 - d / NEIGHBOUR_M) * Math.min(n, 3));
        }
        return out;
    }

    /** Airlines really seen parked at this spot (learned), as Map airline -> n, or null. */
    learnedAt(sp) {
        for (const st of this.fleet?.stands(this.icao) ?? []) if (distanceM(sp.lat, sp.lon, st.lat, st.lon) < STAND_SAME_M) return st.airlines;
        return null;
    }

    /**
     * Airline codes of the scenery's parking spots (ICAO; IATA codes converted), on the spots
     * (sp.codes), plus where each coded airline has stands (this.codeIndex: airline -> [spot]).
     */
    indexCodes(ap) {
        const g = ap.graph;
        let n = 0;
        for (const sp of this.spots.values()) if (g.nodes[sp.idx]?.codes?.length) n++;
        if (this.codeIndex && this.codeIndex.n === n) return;
        const iata = iataToIcao();
        const byAirline = new Map();
        for (const sp of this.spots.values()) {
            const raw = g.nodes[sp.idx]?.codes;
            sp.codes = raw?.length ? [...new Set(raw.map(c => (c.length === 2 ? iata.get(c) ?? c : c)))] : null;
            for (const a of sp.codes ?? []) {
                if (!byAirline.has(a)) byAirline.set(a, []);
                byAirline.get(a).push(sp);
            }
        }
        this.codeIndex = { n, byAirline };
        if (n) diag.write('statics', { ev: 'scenery-codes', icao: ap.icao, spots: n, airlines: [...byAirline.keys()] });
    }

    /** Whether an aircraft type fits the spot by size (code F types only on code F stands). */
    fitsSize(sp, type) {
        return !CODE_F.has(type) || !!sp.codeF;
    }

    /**
     * How badly an airline + type breaks the terminal filters of a spot: { v, why }, v = the
     * strongest rule broken (0 none, RULE_LEVEL.*, Infinity for the size). `livery` (optional):
     * its parking codes count as the airline for the scenery's codes (United Express by SkyWest
     * at a stand coded UAL).
     */
    violation(sp, airline, type, livery = null) {
        if (!this.fitsSize(sp, type)) return { v: Infinity, why: 'size' };
        let v = 0;
        let why = null;
        const broke = (level, reason) => {
            if (level > v) {
                v = level;
                why = reason;
            }
        };
        const z = sp.zone;
        const rules = this.rules;
        // the scenery's codes are newer than the bundled rules (airlines move between terminals):
        // for an airline coded in the scenery, only the user's rules still apply
        const scenery = airline && this.codeIndex?.byAirline.has(airline);
        if (rules && z && !(scenery && rules.level < RULE_LEVEL.scenery)) {
            const homes = airline ? rules.homes.get(airline) : null;
            if (homes && !z.shared && !homes.has(z.name)) broke(rules.level, `${airline} parks at ${[...homes].join('/')}`);
            if (z.strict && !z.airlines.has(airline)) broke(rules.level, `${z.name} only for its airlines`);
            if (z.types && !z.types.has(type)) broke(rules.level, `${type} not at ${z.name}`);
            if (z.excludeTypes?.has(type)) broke(rules.level, `${type} not at ${z.name}`);
        }
        if (GATE_CLASSES.has(sp.cls)) {
            if (sp.codes) {
                if (!this.brandFits(sp, airline, livery)) broke(RULE_LEVEL.scenery, `scenery codes ${sp.codes.join(',')}`);
            } else {
                const coded = airline ? this.codeIndex?.byAirline.get(airline) : null;
                if (coded && !coded.some(o => distanceM(sp.lat, sp.lon, o.lat, o.lon) < CODE_AREA_M)) broke(RULE_LEVEL.scenery, `scenery codes ${airline} elsewhere`);
            }
            const area = this.opts.learnGates && airline ? this.fleet?.airlineAreas(this.icao).get(airline) : null;
            if (area && area.n >= LEARN_MIN && !area.pts.some(p => distanceM(sp.lat, sp.lon, p.lat, p.lon) < LEARN_AREA_M)) broke(RULE_LEVEL.learned, `${airline} seen parked elsewhere`);
        }
        return { v, why };
    }

    /** Whether the airline, or the brand of the livery (its parking codes), is one of the spot's scenery codes. */
    brandFits(sp, airline, livery) {
        return !sp.codes || sp.codes.includes(airline) || !!livery?.parking?.some(c => sp.codes.includes(c));
    }

    /**
     * Airlines that really fly here (statistics, learned, live traffic around), for the fallback
     * pick at gates: without it a stand coded for a whole alliance got any of those airlines' liveries
     * of the right size (Finnair ATRs and a Lufthansa A220 at Chicago). Livery brands count too.
     * Not applied when nothing is known about the airport.
     */
    flyHere() {
        const mix = this.getMix();
        const local = mix.byAirline; // airline -> Map type -> w, at this airport
        const known = new Set([...(mix.airlines?.keys() ?? []), ...this.airlines]);
        // with statistics for the airport, only airlines in them count (an overflight is not a gate user),
        // and only with the types they fly here: Korean Air's A220s are domestic, not at Frankfurt
        const stats = !!local?.size;
        return (airline, livery, type = null) => {
            const codes = [airline, ...(livery?.parking ?? [])];
            if (stats) {
                return codes.some(c => {
                    const types = local.get(c);
                    return types && (!type || this.models.flies(c, type, types) !== 'no');
                });
            }
            if (!known.size) return true;
            return codes.some(c => known.has(c));
        };
    }

    /** Weight of an aircraft class on a spot: the spot class's list, regional jets less on big narrow-body stands. */
    acceptWeight(sp, type) {
        const cls = this.models.classOfType(type);
        const w = ACCEPTS[sp.cls]?.[cls];
        if (!w) return 0;
        // small regional aircraft (CRJ, ERJ, turboprops) look lost on a big stand: never there
        if (SMALL_REGIONAL.has(type) && sp.cls === 'narrow' && sp.radius >= BIG_STAND_M) return 0;
        if (sp.cls === 'narrow' && cls === 'regional') return w * (sp.radius >= 18 ? 0.5 : 1);
        if (sp.cls === 'heavy' && cls === 'narrow') return w * (sp.codeF ? 0.3 : 1);
        return w;
    }

    /** Each type's (and class's, as 'class:regional') share of the airport's passenger traffic, from the fleet statistics. */
    typeShares() {
        const mix = this.getMix();
        if (this.typeSharesFor === mix) return this.typeSharesCache;
        const out = new Map();
        let total = 0;
        for (const e of mix.entries) {
            if (CARGO_ONLY.has(e.airline)) continue;
            out.set(e.type, (out.get(e.type) ?? 0) + e.w);
            const c = `class:${this.models.classOfType(e.type)}`;
            out.set(c, (out.get(c) ?? 0) + e.w);
            total += e.w;
        }
        for (const [k, w] of out) out.set(k, w / (total || 1));
        this.typeSharesFor = mix;
        this.typeSharesCache = out;
        return out;
    }

    /**
     * Divisor (>= 1) for a type or class that already stands on more gates than its share of the
     * airport's traffic allows (1.5 x the share of the gates being filled, at least 2 per type, 3
     * per class): otherwise a rare type (A220 at Frankfurt) stands on a row of gates.
     * `placed`: Map type / 'class:x' -> n of gate aircraft, from placedByType().
     */
    typeOverflow(type, shares, placed) {
        if (!shares.size) return 1;
        const gates = [...this.spots.values()].filter(s => GATE_CLASSES.has(s.cls)).length * this.opts.density;
        const over = (key, min) => {
            const cap = Math.max(min, Math.ceil(1.5 * (shares.get(key) ?? 0) * gates));
            const n = placed.get(key) ?? 0;
            return n < cap ? 1 : 1 + 10 * (n - cap + 1);
        };
        const cls = this.models.classOfType(type);
        return over(type, 2) * (cls === 'regional' ? over('class:regional', 3) : 1);
    }

    /** Placed (or being placed) gate aircraft per type and per class ('class:regional'), as Map. */
    placedByType() {
        const out = new Map();
        for (const sp of this.spots.values()) {
            const t = sp.model?.type;
            if ((sp.objectId === undefined && !sp.creating) || !t || !GATE_CLASSES.has(sp.cls)) continue;
            out.set(t, (out.get(t) ?? 0) + 1);
            const c = `class:${this.models.classOfType(t)}`;
            out.set(c, (out.get(c) ?? 0) + 1);
        }
        return out;
    }

    /**
     * Airline + type for a spot: real pairs from the fleet statistics that fit the spot,
     * preferring the scenery's airline codes of the gate, airlines really seen at that gate,
     * and airlines of the neighbouring gates (so terminals group naturally).
     */
    chooseModel(sp, seed) {
        const cargoSpot = sp.cls === 'cargo' || sp.cls === 'cargoHeavy';
        const codes = sp.codes ?? null;
        const learned = this.learnedAt(sp);
        const neighbours = this.neighbourAirlines(sp);
        const shares = this.airlineShares();
        const placed = this.placedByAirline();
        const typeShares = this.typeShares();
        const placedTypes = this.placedByType();
        let cands = [];
        for (const e of this.getMix().entries) {
            // passenger gates never take cargo airlines; on freighter ramps any airline with a
            // freighter livery (Cathay Pacific Cargo, Qantas Freight...) - liveryFor() checks that
            if (!cargoSpot && CARGO_ONLY.has(e.airline)) continue;
            const cw = this.acceptWeight(sp, e.type);
            if (!cw) continue;
            let w = e.w * cw;
            if (w <= 0) continue;
            // a regional operator flies for several brands (SkyWest: United Express, Delta Connection...):
            // at a coded stand, only a livery of a brand the stand is for
            const liv = this.models.liveryFor(e.airline, e.type, seed, cargoSpot, codes ? m => this.brandFits(sp, e.airline, m) : null);
            if (!liv) continue;
            const viol = this.violation(sp, e.airline, liv.type, liv);
            if (viol.v > RELAX_MAX) continue;
            const coded = codes && this.brandFits(sp, e.airline, liv);
            if (coded) w *= 20;
            if (sp.zone?.airlines.has(e.airline)) w *= 3;
            if (learned?.has(e.airline)) w *= 10;
            const nb = neighbours.get(e.airline);
            if (nb) w *= 1 + 3 * Math.min(1, nb / 2);
            if (liv.type !== e.type) w *= 0.5; // related type stands in for the real one
            if (!GATE_CLASSES.has(sp.cls)) w /= 1 + 4 * this.titleCount(liv.title); // one livery on every ramp looks wrong
            else {
                w /= this.shareOverflow(e.airline, shares, placed); // a stand code shared by a whole terminal must not fill it with one airline
                w /= this.typeOverflow(liv.type, typeShares, placedTypes);
            }
            const how = coded ? 'gate code' : learned?.has(e.airline) ? 'seen at gate' : sp.zone?.airlines.has(e.airline) ? `terminal ${sp.zone.name}` : nb ? 'neighbours' : 'statistics';
            cands.push({ ...liv, w, v: viol.v, how: viol.v ? `${how}, relaxed: ${viol.why}` : how });
        }
        // only the candidates breaking the weakest filters (none, if possible)
        const best = Math.min(...cands.map(c => c.v));
        cands = cands.filter(c => c.v === best);
        if (!cands.length) return null;
        let r = (hash(seed) / 4294967296) * cands.reduce((a, c) => a + c.w, 0);
        for (const c of cands) {
            r -= c.w;
            if (r <= 0) return c;
        }
        return cands[cands.length - 1];
    }

    /**
     * Types for the fallback pick. GA and business jet ramps take every installed type of the
     * class: AIG has its business jets as Falcons, Gulfstreams, Globals... and only one C56X fleet
     * (NetJets), so the short list alone put that one aircraft on every ramp.
     */
    typesFor(cls) {
        const base = CLASS_TYPES[cls];
        if (cls !== 'bizjet' && cls !== 'ga') return base;
        return [...new Set([...base, ...this.models.typesOfClass(cls)])];
    }

    /** Each airline's share (0..1) of the airport's fleet statistics (passenger entries only). */
    airlineShares() {
        const mix = this.getMix();
        if (this.sharesFor === mix) return this.sharesCache;
        const out = new Map();
        let total = 0;
        for (const e of mix.entries) {
            if (CARGO_ONLY.has(e.airline)) continue;
            out.set(e.airline, (out.get(e.airline) ?? 0) + e.w);
            total += e.w;
        }
        for (const [a, w] of out) out.set(a, w / (total || 1));
        this.sharesFor = mix;
        this.sharesCache = out;
        return out;
    }

    /** Placed (or being placed) gate aircraft per airline, and their total, as Map airline -> n (+ key '' = total). */
    placedByAirline() {
        const out = new Map();
        let total = 0;
        for (const sp of this.spots.values()) {
            const a = sp.model?.airline;
            if ((sp.objectId === undefined && !sp.creating) || !a || !GATE_CLASSES.has(sp.cls)) continue;
            out.set(a, (out.get(a) ?? 0) + 1);
            total++;
        }
        out.set('', total);
        return out;
    }

    /**
     * Divisor (>= 1) for an airline that already has more gates than its share of the airport's
     * traffic allows (half the share of all gates, at least 2: only part of the gates is filled,
     * and the statistics count flights, not aircraft on the ground): United is coded at every Heathrow T2 stand
     * but flies a handful of flights a day, not eleven gates' worth.
     */
    shareOverflow(airline, shares, placed) {
        const n = placed.get(airline) ?? 0;
        if (!shares.size) return 1;
        const spotsTotal = [...this.spots.values()].filter(s => GATE_CLASSES.has(s.cls)).length;
        const cap = Math.max(2, Math.ceil(0.5 * (shares.get(airline) ?? 0) * spotsTotal));
        return n < cap ? 1 : 1 + 10 * (n - cap + 1);
    }

    /** How many placed (or being placed) aircraft use this livery. */
    titleCount(title) {
        let n = 0;
        for (const sp of this.spots.values()) if ((sp.objectId !== undefined || sp.creating) && sp.model?.title === title) n++;
        return n;
    }

    /**
     * Where the aircraft goes: at gates moved forward (nose direction) so that a smaller aircraft
     * than the spot was made for stands at the jetway, not in the middle of the stand.
     * { lat, lon, forward (m) }
     */
    placeFor(sp, model, heading) {
        const len = LENGTH_M[model.type] ?? CLASS_LENGTH_M[this.models.classOfType(model.type)] ?? CLASS_LENGTH_M[sp.cls];
        const gate = GATE_CLASSES.has(sp.cls) && this.ap?.frame && Number.isFinite(sp.x);
        const h = (heading * Math.PI) / 180;
        let forward = 0;
        let by = 'none';
        if (gate) {
            const jet = this.jetwayAlong(sp, h);
            if (jet !== null) {
                forward = Math.min(JETWAY_MAX_FORWARD_M, Math.max(0, jet - JETWAY_NOSE_M - len / 2));
                by = 'jetway';
            } else {
                forward = Math.max(0, sp.radius - len / 2 - NOSE_GAP_M);
                by = 'radius';
            }
        }
        if (!forward) return { lat: sp.lat, lon: sp.lon, forward: 0, by };
        const [lat, lon] = this.ap.frame.toLatLon(sp.x + Math.sin(h) * forward, sp.y + Math.cos(h) * forward);
        return { lat, lon, forward: Math.round(forward * 10) / 10, by };
    }

    /** Distance (m) of the stand's jetway rotunda ahead of the spot centre along heading `h` (rad), or null. */
    jetwayAlong(sp, h) {
        const list = this.jetways?.icao === sp.icao ? this.jetways.byParking.get(sp.idx - this.ap.graph.parkingBase) : null;
        let best = null;
        for (const j of list ?? []) {
            const [x, y] = this.ap.frame.toXY(j.lat, j.lon);
            const dx = x - sp.x;
            const dy = y - sp.y;
            const along = dx * Math.sin(h) + dy * Math.cos(h);
            const cross = dx * Math.cos(h) - dy * Math.sin(h);
            if (along <= 0 || Math.abs(cross) > JETWAY_MAX_CROSS_M) continue;
            if (best === null || along < best) best = along; // several jetways: the front one
        }
        return best;
    }

    /** Jetway positions of the airport from the sim (async); spots already placed are moved when they arrive. */
    requestJetways(icao) {
        const h = this.sim.h;
        if (!h?.requestJetwayData) return;
        if (this.jetHandle !== h) {
            this.jetHandle = h;
            h.on('jetwayData', r => this.onJetways(r));
        }
        this.jetways = { icao, byParking: new Map() };
        try {
            h.requestJetwayData(icao);
        } catch (e) {
            diag.write('statics', { ev: 'jetways-error', icao, message: e.message });
        }
    }

    onJetways(r) {
        let n = 0;
        for (const j of r.jetways ?? []) {
            if (j.airportIcao?.replace(/\0[\s\S]*$/, '').trim() !== this.jetways?.icao) continue;
            const list = this.jetways.byParking.get(j.parkingIndex) ?? [];
            list.push({ lat: j.latLngAlt.latitude, lon: j.latLngAlt.longitude });
            this.jetways.byParking.set(j.parkingIndex, list);
            n++;
        }
        if (!n) return;
        diag.write('statics', { ev: 'jetways', icao: this.jetways.icao, received: n, parkings: this.jetways.byParking.size });
        // aircraft placed before the data came: to the new position
        for (const sp of this.spots.values()) {
            if (!sp.model || (sp.objectId === undefined && !sp.creating)) continue;
            const heading = this.opts.flipHeading ? (sp.heading + 180) % 360 : sp.heading;
            const p = this.placeFor(sp, sp.model, heading);
            if (p.forward === sp.place?.forward) continue;
            sp.place = p;
            if (sp.placed) sp.placed = 1; // keep setting the position for a while (no second takeOver)
            diag.write('statics', { ev: 'moved', key: sp.key, label: sp.label, forwardM: p.forward, by: p.by });
        }
    }

    create(sp) {
        const cargo = sp.cls === 'cargo' || sp.cls === 'cargoHeavy';
        const seed = `${sp.key}:${sp.attempt ?? 0}`;
        // no statistics for this spot type: previous behaviour (airlines seen around, class types)
        const airlines = cargo ? CARGO_AIRLINES : sp.cls === 'ga' || sp.cls === 'bizjet' ? [] : this.airlines.filter(a => !CARGO_ONLY.has(a));
        const types = this.typesFor(sp.cls).filter(t => this.fitsSize(sp, t));
        const here = GATE_CLASSES.has(sp.cls) ? this.flyHere() : () => true;
        // gates: an airline only with types it flies here, and no more of a type than the traffic justifies
        const gate = GATE_CLASSES.has(sp.cls);
        const typeShares = gate ? this.typeShares() : null;
        const placedTypes = gate ? this.placedByType() : null;
        const room = t => !gate || this.typeOverflow(t, typeShares, placedTypes) === 1;
        const strict = (a, t, m) => here(a, m, t) && room(t) && this.violation(sp, a, t, m).v === 0;
        const relaxed = (a, t, m) => here(a, m, t) && room(t) && this.violation(sp, a, t, m).v <= RELAX_MAX;
        const localTypes = gate ? a => this.getMix().byAirline?.get(a) : null;
        // The statistics often have a single airline with a fitting livery for a ramp (one freighter
        // of the airlines flying here), and that one livery would go to every ramp: other seeds and
        // the class fallback until a livery that is not standing everywhere yet (least used otherwise).
        // Gates keep the plain choice: a hub really is full of identical home-carrier aircraft.
        const ramp = !GATE_CLASSES.has(sp.cls);
        let model = null;
        const consider = m => {
            if (m && (!model || this.titleCount(m.title) < this.titleCount(model.title))) model = m;
            return model && (!ramp || this.titleCount(model.title) < SAME_TITLE_MAX);
        };
        for (let i = 0; i < (ramp ? DIVERSITY_TRIES : 1); i++) {
            const s = i ? `${seed}:d${i}` : seed;
            if (sp.cls !== 'ga' && consider(this.chooseModel(sp, s))) break;
            if (consider(this.models.pickStatic(types, airlines, s, cargo, strict, localTypes))) break;
            if (consider(this.models.pickStatic(types, airlines, s, cargo, relaxed, localTypes))) break;
        }
        // only a handful of liveries for this kind of ramp: rather an empty ramp than a row of clones
        if (!model || (ramp && this.titleCount(model.title) >= SAME_TITLE_HARD_MAX)) return false;
        sp.model = model;
        sp.creating = true;
        sp.placed = 0;
        const heading = this.opts.flipHeading ? (sp.heading + 180) % 360 : sp.heading;
        sp.place = this.placeFor(sp, model, heading);
        this.sim.create(`static:${sp.key}`, model.title, '', { lat: sp.place.lat, lon: sp.place.lon, alt: 0, heading, onGround: true, gs: 0 });
        diag.write('statics', { ev: 'create', key: sp.key, label: sp.label, cls: sp.cls, type: sp.type, radius: sp.radius, zone: sp.zone?.name ?? null, codes: sp.codes ?? null, heading, forwardM: sp.place.forward, by: sp.place.by, model });
        return true;
    }

    onCreated(key, objectId) {
        const sp = this.spots.get(key);
        if (!sp || !sp.creating) {
            this.sim.remove(objectId);
            return;
        }
        sp.creating = false;
        sp.objectId = objectId;
        sp.engineStops = 0;
        sp.engineStopAt = 0;
        this.byObject.set(objectId, key);
    }

    onFailed(key, title) {
        const sp = this.spots.get(key);
        if (!sp) return;
        sp.creating = false;
        sp.attempt = (sp.attempt ?? 0) + 1;
        this.models.block(title);
    }

    onLost(key) {
        const sp = this.spots.get(key);
        if (!sp) return;
        this.byObject.delete(sp.objectId);
        delete sp.objectId;
        sp.creating = false;
        sp.cooldownUntil = Date.now() + 60000;
    }

    /** Every frame: park new objects exactly on their spot, frozen, engines off. */
    frame() {
        for (const sp of this.spots.values()) {
            if (sp.objectId === undefined || sp.placed >= PLACE_FRAMES) continue;
            const ground = this.sim.groundFt(sp.objectId);
            if (ground === null) continue;
            if (!sp.placed) {
                this.sim.takeOver(sp.objectId, { engines: false });
                this.sim.setSystems(sp.objectId, this.opts.coldDark ? COLD_DARK : PARKED_LIGHTS);
            }
            const heading = this.opts.flipHeading ? (sp.heading + 180) % 360 : sp.heading;
            const at = sp.place ?? sp;
            // resting pitch of the model (most rest slightly nose-down): level, the nose wheel would float
            this.sim.setPosition(sp.objectId, at.lat, at.lon, ground, this.models.staticPitch(sp.model?.title), 0, heading);
            sp.placed++;
        }
    }

    /** Once a second: parked aircraft whose engines run (the AI started them) are shut down again. */
    keepEnginesOff() {
        const now = Date.now();
        for (const sp of this.spots.values()) {
            if (sp.objectId === undefined || !sp.placed) continue;
            if (!this.sim.objectInfo(sp.objectId)?.engRunning) continue;
            if ((sp.engineStops ?? 0) >= ENGINE_MAX_STOPS || now - (sp.engineStopAt ?? 0) < ENGINE_RECHECK_MS) continue;
            sp.engineStops = (sp.engineStops ?? 0) + 1;
            sp.engineStopAt = now;
            this.sim.stopEngines(sp.objectId);
            diag.write('statics', { ev: 'engines-off', key: sp.key, label: sp.label, attempt: sp.engineStops, giveUp: sp.engineStops >= ENGINE_MAX_STOPS });
        }
    }

    removeStatic(sp, why) {
        if (sp.objectId !== undefined) {
            diag.write('statics', { ev: 'remove', key: sp.key, label: sp.label, why });
            this.byObject.delete(sp.objectId);
            this.sim.remove(sp.objectId);
            delete sp.objectId;
        }
        sp.creating = false;
    }

    clear(why) {
        for (const sp of this.spots.values()) this.removeStatic(sp, why);
        this.spots.clear();
        diag.write('statics', { ev: 'clear', why });
    }

    // ---------------------------------------------------------------- released spots

    reserve(icao, idx, on, label) {
        const key = `${icao}#${idx}`;
        if (on) {
            this.reserved.set(key, { icao, idx, label: label ?? key });
            log.info(`Parking ${label ?? key} at ${icao} released: no traffic will be placed there`);
        } else {
            this.reserved.delete(key);
            log.info(`Parking ${label ?? key} at ${icao} available again`);
        }
        diag.write('statics', { ev: on ? 'reserve' : 'unreserve', key, label });
        return key;
    }

    /** Released spot at a position (for hiding live aircraft standing there), or null. */
    reservedAt(lat, lon, airportsByIcao) {
        for (const r of this.reserved.values()) {
            const ap = airportsByIcao.get(r.icao);
            const n = ap?.graph?.nodes[r.idx];
            if (!n) continue;
            const [plat, plon] = ap.frame.toLatLon(n.x, n.y);
            if (distanceM(lat, lon, plat, plon) < (n.radius ?? 20) + 10) return r;
        }
        return null;
    }

    /** For the UI. */
    toJSON() {
        const statics = [];
        const occupancy = {};
        for (const sp of this.spots.values()) {
            if (sp.objectId !== undefined) {
                statics.push({ key: sp.key, idx: sp.idx, lat: sp.lat, lon: sp.lon, hdg: Math.round(this.opts.flipHeading ? (sp.heading + 180) % 360 : sp.heading), label: sp.label, zone: sp.zone?.name ?? null, title: sp.model?.title, type: sp.model?.type, airline: sp.model?.airline });
                occupancy[sp.idx] = { status: 'static', who: `${sp.model?.type ?? ''} ${sp.model?.airline ?? ''}`.trim() };
            } else if (sp.occupant) {
                occupancy[sp.idx] = { status: sp.occupant.kind, who: sp.occupant.cs ?? null };
            }
        }
        for (const r of this.reserved.values()) if (r.icao === this.icao) occupancy[r.idx] = { status: 'reserved' };
        return { icao: this.icao, statics, occupancy, reserved: [...this.reserved.entries()].map(([key, r]) => ({ key, ...r })) };
    }
}
