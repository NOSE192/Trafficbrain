// Which airlines park which aircraft types at an airport, and at which gates.
//
// Sources, combined:
//   1. a statistics file: resources/fleet-static.json (a compact copy of FSLTL's static.json),
//      or another one given in static.fleetFile:
//        { "ICAO": [ { "airline": "DAL", "model": "B763", "pie": 0.053 }, ... ], ... }
//   2. what the live traffic shows: every aircraft on the ground at the airport or arriving /
//      departing there counts once per session; kept per airport in cache/fleet/<ICAO>.json.
//      Retired types and defunct airlines simply never show up here.
//   3. stands: which airlines are really seen standing at which parking spot (also saved, by the
//      position of the spot, so that it survives a different scenery of the airport).
import fs from 'node:fs';
import path from 'node:path';
import { ROOT } from './config.js';
import { log } from './log.js';
import { diag } from './diag.js';
import { distanceM } from './geo.js';

const DIR = path.join(ROOT, 'cache', 'fleet');
// copy of FSLTL's static.json shipped with the program (used when static.fleetFile is empty)
const BUNDLED = path.join(ROOT, 'resources', 'fleet-static.json');
const SAVE_EVERY_MS = 5 * 60 * 1000;
const LEARNED_FULL_WEIGHT = 80; // with this many learned aircraft, live data weighs as much as the file
const PARKED_LEARN_S = 60; // a live aircraft standing this long at a spot "belongs" there
const STAND_MATCH_M = 10; // a learned stand this close to a parking spot is that spot

export class Fleet {
    constructor(cfg) {
        this.cfg = cfg;
        this.file = null; // Map icao -> [{airline, type, w}]
        this.fileLoadedFrom = null;
        // icao -> { mix: Map "AAA|TYPE" -> n, stands: [{lat, lon, airlines: Map airline -> n}],
        //           legacyGates: Map idx -> Map airline -> n (old files, by parking index), dirty }
        this.airports = new Map();
        this.seen = new Set(); // "icao|hex" counted this session
        this.parked = new Map(); // hex -> { icao, idx, since }
        this.mixCache = new Map(); // icao -> { file, version, mix }
        this.lastSave = Date.now();
        this.loadFile(); // now rather than on the first use inside a tick (parsing takes a moment)
    }

    /** Statistics file: static.fleetFile, else the bundled one. Reloaded when the path changes. */
    loadFile() {
        const p = this.cfg.static?.fleetFile?.trim() || (fs.existsSync(BUNDLED) ? BUNDLED : '');
        if (!p) {
            this.file = null;
            this.fileLoadedFrom = null;
            return;
        }
        if (p === this.fileLoadedFrom) return;
        this.fileLoadedFrom = p;
        try {
            const json = JSON.parse(fs.readFileSync(p, 'utf8').replace(/^﻿/, ''));
            const map = new Map();
            for (const [icao, list] of Object.entries(json)) {
                if (!Array.isArray(list)) continue;
                const rows = [];
                for (const e of list) {
                    const airline = String(e.airline ?? '').toUpperCase();
                    const type = String(e.model ?? e.type ?? '').toUpperCase();
                    const w = Number(e.pie ?? e.weight ?? e.share ?? 0);
                    if (airline && type && w > 0) rows.push({ airline, type, w });
                }
                if (rows.length) map.set(icao.toUpperCase(), rows);
            }
            this.file = map;
            log.info(`Fleet statistics: ${map.size} airports from ${p}`);
            diag.write('statics', { ev: 'fleet-file', path: p, airports: map.size });
        } catch (e) {
            this.file = null;
            log.warn(`Fleet statistics file not usable (${p}): ${e.message}`);
            diag.write('anomalies', { kind: 'fleet-file-error', path: p, message: e.message });
        }
    }

    state(icao) {
        let s = this.airports.get(icao);
        if (!s) {
            s = { mix: new Map(), stands: [], legacyGates: new Map(), dirty: false, version: 0, standsVersion: 0 };
            try {
                const j = JSON.parse(fs.readFileSync(path.join(DIR, `${icao}.json`), 'utf8'));
                for (const [k, n] of Object.entries(j.mix ?? {})) s.mix.set(k, n);
                for (const st of j.stands ?? []) {
                    if (Number.isFinite(st.lat) && Number.isFinite(st.lon)) s.stands.push({ lat: st.lat, lon: st.lon, airlines: new Map(Object.entries(st.a ?? {})) });
                }
                // before 0.4: by parking index of the scenery, converted in bindAirport()
                for (const [idx, m] of Object.entries(j.gates ?? {})) s.legacyGates.set(Number(idx), new Map(Object.entries(m)));
            } catch {
                // nothing learned yet for this airport
            }
            this.airports.set(icao, s);
        }
        return s;
    }

    /**
     * Once a second at the priority airport: learn from the live traffic.
     * flights: live Flight objects with .prio (0 on the ground here, 1 arriving/departing).
     */
    observe(ap, flights) {
        const s = this.state(ap.icao);
        this.bindAirport(ap);
        const now = Date.now();
        for (const f of flights) {
            const airline = f.airline;
            const type = f.type?.toUpperCase();
            if (!airline || !type) continue;
            if (f.prio === 0 || f.prio === 1) {
                const key = `${ap.icao}|${f.hex}`;
                if (!this.seen.has(key)) {
                    this.seen.add(key);
                    const k = `${airline}|${type}`;
                    s.mix.set(k, (s.mix.get(k) ?? 0) + 1);
                    s.dirty = true;
                    s.version++;
                }
            }
            // standing at a parking spot for a while: remember the airline for that gate
            const st = f.last;
            if (ap.graph && st?.onGround && st.gs < 1) {
                const [x, y] = ap.frame.toXY(st.lat, st.lon);
                const pk = ap.graph.nearestParking(x, y, 25);
                if (!pk) continue;
                const cur = this.parked.get(f.hex);
                if (!cur || cur.idx !== pk.node || cur.icao !== ap.icao) {
                    this.parked.set(f.hex, { icao: ap.icao, idx: pk.node, since: now, learned: false });
                } else if (!cur.learned && now - cur.since > PARKED_LEARN_S * 1000) {
                    cur.learned = true;
                    const [lat, lon] = ap.frame.toLatLon(pk.x, pk.y);
                    this.addStand(s, lat, lon, airline, 1);
                    diag.write('statics', { ev: 'gate-learned', icao: ap.icao, idx: pk.node, label: pk.label, airline, type, cs: f.label });
                }
            } else {
                this.parked.delete(f.hex);
            }
        }
        if (now - this.lastSave > SAVE_EVERY_MS) this.save();
    }

    save() {
        this.lastSave = Date.now();
        for (const [icao, s] of this.airports) {
            if (!s.dirty) continue;
            try {
                fs.mkdirSync(DIR, { recursive: true });
                const out = { mix: Object.fromEntries(s.mix), stands: s.stands.map(st => ({ lat: st.lat, lon: st.lon, a: Object.fromEntries(st.airlines) })) };
                // not converted yet (airport not loaded this session): keep for later
                if (s.legacyGates.size) out.gates = Object.fromEntries([...s.legacyGates].map(([idx, m]) => [idx, Object.fromEntries(m)]));
                fs.writeFileSync(path.join(DIR, `${icao}.json`), JSON.stringify(out, null, 1));
                s.dirty = false;
            } catch (e) {
                log.warn(`Could not save fleet statistics for ${icao}: ${e.message}`);
            }
        }
    }

    /**
     * Airline/type mix for the airport as [{airline, type, w}], weights summing to 1:
     * the file and the learned live data, blended by how much has been learned.
     */
    mix(icao) {
        this.loadFile();
        // called many times per second by model matching: rebuilt only when the inputs change
        const c = this.mixCache.get(icao);
        if (c && c.file === this.file && c.version === this.state(icao).version) return c.mix;
        const mix = this.buildMix(icao);
        // airline -> (airline weight, Map type -> w), for model matching
        mix.airlines = new Map();
        mix.byAirline = new Map();
        for (const e of mix.entries) {
            mix.airlines.set(e.airline, (mix.airlines.get(e.airline) ?? 0) + e.w);
            let m = mix.byAirline.get(e.airline);
            if (!m) mix.byAirline.set(e.airline, (m = new Map()));
            m.set(e.type, (m.get(e.type) ?? 0) + e.w);
        }
        this.mixCache.set(icao, { file: this.file, version: this.state(icao).version, mix });
        return mix;
    }

    buildMix(icao) {
        const fromFile = this.file?.get(icao) ?? [];
        const s = this.state(icao);
        const learnedN = [...s.mix.values()].reduce((a, b) => a + b, 0);
        const out = new Map();
        const add = (airline, type, w) => {
            const k = `${airline}|${type}`;
            const e = out.get(k) ?? { airline, type, w: 0 };
            e.w += w;
            out.set(k, e);
        };
        const fileSum = fromFile.reduce((a, e) => a + e.w, 0);
        const liveShare = fromFile.length ? Math.min(0.5, learnedN / LEARNED_FULL_WEIGHT / 2) : 1;
        if (fileSum > 0) for (const e of fromFile) add(e.airline, e.type, (e.w / fileSum) * (1 - liveShare));
        if (learnedN > 0) for (const [k, n] of s.mix) add(...k.split('|'), (n / learnedN) * liveShare);
        return { entries: [...out.values()], fromFile: fromFile.length, learned: learnedN };
    }

    /** Count an airline at a stand (the learned stand within STAND_MATCH_M, else a new one). */
    addStand(s, lat, lon, airline, n) {
        let st = s.stands.find(x => distanceM(lat, lon, x.lat, x.lon) < STAND_MATCH_M);
        if (!st) s.stands.push((st = { lat: Math.round(lat * 1e6) / 1e6, lon: Math.round(lon * 1e6) / 1e6, airlines: new Map() }));
        st.airlines.set(airline, (st.airlines.get(airline) ?? 0) + n);
        s.dirty = true;
        s.standsVersion++;
    }

    /** Old files stored stands by parking index: converted to positions once the airport's parkings are known. */
    bindAirport(ap) {
        const s = this.state(ap.icao);
        if (!s.legacyGates.size || !ap.graph) return;
        const g = ap.graph;
        let n = 0;
        for (const [idx, m] of s.legacyGates) {
            const node = g.nodes[idx];
            if (node?.kind !== 'parking' || !Number.isFinite(node.x)) continue;
            const [lat, lon] = ap.frame.toLatLon(node.x, node.y);
            for (const [a, c] of m) this.addStand(s, lat, lon, a, c);
            n++;
        }
        s.legacyGates.clear();
        s.dirty = true;
        diag.write('statics', { ev: 'stands-converted', icao: ap.icao, stands: n });
    }

    /** Learned stands of an airport: [{lat, lon, airlines: Map airline -> n}]. */
    stands(icao) {
        return this.state(icao).stands;
    }

    /** Where each airline was seen parked: Map airline -> { n, pts: [{lat, lon}] } (cached). */
    airlineAreas(icao) {
        const s = this.state(icao);
        if (s.areas?.version === s.standsVersion) return s.areas.map;
        const map = new Map();
        for (const st of s.stands) {
            for (const [a, c] of st.airlines) {
                const e = map.get(a) ?? { n: 0, pts: [] };
                e.n += c;
                e.pts.push(st);
                map.set(a, e);
            }
        }
        s.areas = { version: s.standsVersion, map };
        return map;
    }
}

/** Distance helper for neighbour weighting (re-exported for statics). */
export { distanceM };
