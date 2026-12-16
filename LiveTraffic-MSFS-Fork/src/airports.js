// Loads airports around the user: runways + taxi network from MSFS (SimConnect facility
// data, matches the installed scenery), with OurAirports runways as a fallback (dry runs,
// before the sim has delivered, or airports the sim does not know).
import fs from 'node:fs';
import path from 'node:path';
import readline from 'node:readline';
import { FacilityListType, FacilityDataType } from 'node-simconnect';
import { ROOT } from './config.js';
import { log } from './log.js';
import { diag } from './diag.js';
import { Airport, Runway, TaxiGraph } from './airport.js';
import { distanceM, LocalFrame, FT_PER_M, M_PER_NM } from './geo.js';
import { USER_AGENT } from './sources/source.js';

const DEF_FAC = 50;
// Airline codes of parking spots (MSFS 2024). Kept in a separate definition and request so a
// sim that does not support it cannot break the airport loading.
const DEF_FAC_CODES = 51;
const REQ_LIST = 60;
const LIST_EVERY_MS = 30000;
const MAX_PARALLEL = 2;
const LOAD_TIMEOUT_MS = 30000;
const OURAIRPORTS_URL = 'https://davidmegginson.github.io/ourairports-data/runways.csv';
const DESIG = ['', 'L', 'R', 'C', 'W', 'A', 'B'];
const COMPASS = { 37: 'N', 38: 'NE', 39: 'E', 40: 'SE', 41: 'S', 42: 'SW', 43: 'W', 44: 'NW' };

function rwyIdent(num, des) {
    const n = COMPASS[num] ?? String(num).padStart(2, '0');
    return n + (DESIG[des] ?? '');
}

// ------------------------------------------------------------------ OurAirports fallback

function splitCsv(line) {
    const out = [];
    let cur = '';
    let q = false;
    for (let i = 0; i < line.length; i++) {
        const c = line[i];
        if (q) {
            if (c === '"' && line[i + 1] === '"') {
                cur += '"';
                i++;
            } else if (c === '"') q = false;
            else cur += c;
        } else if (c === '"') q = true;
        else if (c === ',') {
            out.push(cur);
            cur = '';
        } else cur += c;
    }
    out.push(cur);
    return out;
}

async function loadOurAirports() {
    const dir = path.join(ROOT, 'cache');
    const file = path.join(dir, 'ourairports-runways.csv');
    fs.mkdirSync(dir, { recursive: true });
    const stale = !fs.existsSync(file) || Date.now() - fs.statSync(file).mtimeMs > 30 * 86400000;
    if (stale) {
        try {
            const res = await fetch(OURAIRPORTS_URL, { headers: { 'User-Agent': USER_AGENT }, signal: AbortSignal.timeout(60000) });
            if (!res.ok) throw new Error(`HTTP ${res.status}`);
            fs.writeFileSync(file, Buffer.from(await res.arrayBuffer()));
            log.info('OurAirports runway data downloaded');
        } catch (e) {
            log.warn(`OurAirports download failed: ${e.message}`);
            if (!fs.existsSync(file)) return new Map();
        }
    }
    const byIcao = new Map();
    const rl = readline.createInterface({ input: fs.createReadStream(file), crlfDelay: Infinity });
    let cols = null;
    for await (const line of rl) {
        const f = splitCsv(line);
        if (!cols) {
            cols = Object.fromEntries(f.map((n, i) => [n, i]));
            continue;
        }
        const g = n => f[cols[n]];
        const lat1 = parseFloat(g('le_latitude_deg'));
        const lon1 = parseFloat(g('le_longitude_deg'));
        const lat2 = parseFloat(g('he_latitude_deg'));
        const lon2 = parseFloat(g('he_longitude_deg'));
        if (![lat1, lon1, lat2, lon2].every(Number.isFinite) || g('closed') === '1') continue;
        if (/WAT/i.test(g('surface'))) continue;
        const icao = g('airport_ident');
        const elev = parseFloat(g('le_elevation_ft')) || parseFloat(g('he_elevation_ft')) || 0;
        const rw = {
            icao, ident1: g('le_ident'), ident2: g('he_ident'), lat1, lon1, lat2, lon2,
            widthM: (parseFloat(g('width_ft')) || 100) / FT_PER_M, elevFt: elev,
            disp1: (parseFloat(g('le_displaced_threshold_ft')) || 0) / FT_PER_M,
            disp2: (parseFloat(g('he_displaced_threshold_ft')) || 0) / FT_PER_M,
            source: 'ourairports',
        };
        if (!byIcao.has(icao)) byIcao.set(icao, []);
        byIcao.get(icao).push(rw);
    }
    const airports = new Map();
    for (const [icao, rws] of byIcao) {
        const lat = rws.reduce((s, r) => s + (r.lat1 + r.lat2) / 2, 0) / rws.length;
        const lon = rws.reduce((s, r) => s + (r.lon1 + r.lon2) / 2, 0) / rws.length;
        const a = new Airport({ icao, lat, lon, elevFt: rws[0].elevFt, source: 'ourairports' });
        a.runways = rws.map(r => new Runway(r)).filter(r => r.length > 100);
        if (a.runways.length) airports.set(icao, a);
    }
    log.info(`OurAirports: ${airports.size} airports with runways`);
    return airports;
}

// ------------------------------------------------------------------ manager

export class AirportManager {
    constructor(cfg) {
        this.cfg = cfg;
        this.loaded = new Map(); // icao -> Airport (MSFS data)
        this.fallback = new Map(); // icao -> Airport (OurAirports)
        this.failed = new Set();
        this.inRange = new Map(); // icao -> {icao, region, lat, lon} from the sim
        this.queue = [];
        this.pending = new Map(); // requestId -> load state
        this.nextReq = 5000;
        this.lastList = 0;
        this.sim = null;
        this.nearbyCache = { at: 0, center: null, list: [] };
    }

    async init() {
        try {
            this.fallback = await loadOurAirports();
        } catch (e) {
            log.warn(`OurAirports: ${e.message}`);
        }
    }

    attach(sim) {
        this.sim = sim;
        sim.on('connected', () => this.onConnected());
        sim.on('disconnected', () => {
            this.pending.clear();
            this.queue = [];
            this.inRange.clear();
        });
    }

    onConnected() {
        const h = this.sim.h;
        const add = f => h.addToFacilityDefinition(DEF_FAC, f);
        [
            'OPEN AIRPORT', 'LATITUDE', 'LONGITUDE', 'ALTITUDE',
            'OPEN RUNWAY', 'LATITUDE', 'LONGITUDE', 'ALTITUDE', 'HEADING', 'LENGTH', 'WIDTH',
            'PRIMARY_NUMBER', 'PRIMARY_DESIGNATOR', 'SECONDARY_NUMBER', 'SECONDARY_DESIGNATOR',
            'OPEN PRIMARY_THRESHOLD', 'LENGTH', 'CLOSE PRIMARY_THRESHOLD',
            'OPEN SECONDARY_THRESHOLD', 'LENGTH', 'CLOSE SECONDARY_THRESHOLD',
            'CLOSE RUNWAY',
            'OPEN TAXI_POINT', 'TYPE', 'BIAS_X', 'BIAS_Z', 'CLOSE TAXI_POINT',
            'OPEN TAXI_PARKING', 'TYPE', 'NAME', 'NUMBER', 'HEADING', 'RADIUS', 'BIAS_X', 'BIAS_Z', 'CLOSE TAXI_PARKING',
            'OPEN TAXI_PATH', 'TYPE', 'WIDTH', 'RUNWAY_NUMBER', 'RUNWAY_DESIGNATOR', 'START', 'END', 'CLOSE TAXI_PATH',
            'CLOSE AIRPORT',
        ].forEach(add);
        try {
            // the child is AIRLINE with NAME (string8), delivered as FacilityDataType.TAXI_PARKING_AIRLINE;
            // "TAXI_PARKING_AIRLINE" / "CODE" are rejected by the sim (DATA_ERROR) and no codes arrive
            ['OPEN AIRPORT', 'LATITUDE', 'OPEN TAXI_PARKING', 'N_AIRLINES', 'OPEN AIRLINE', 'NAME',
                'CLOSE AIRLINE', 'CLOSE TAXI_PARKING', 'CLOSE AIRPORT'].forEach(f => h.addToFacilityDefinition(DEF_FAC_CODES, f));
            this.codesDefined = true;
        } catch (e) {
            this.codesDefined = false;
            log.warn(`Parking airline codes not available: ${e.message}`);
        }
        this.codesUnsupported = false;
        h.on('airportList', l => this.onAirportList(l));
        h.on('facilityData', d => this.onFacilityData(d));
        h.on('facilityDataEnd', d => this.onFacilityEnd(d.userRequestId));
        this.lastList = 0;
    }

    /** Called about once a second with the user position. */
    tick(center) {
        if (!center) return;
        const now = Date.now();
        if (this.sim?.connected && now - this.lastList > LIST_EVERY_MS) {
            this.lastList = now;
            try {
                this.sim.h.requestFacilitiesListEx1(FacilityListType.AIRPORT, REQ_LIST);
            } catch (e) {
                log.warn(`Airport list request failed: ${e.message}`);
            }
        }
        // queue airports within range that are not loaded yet (closest first)
        const maxM = (this.cfg.displayRadiusNm + 5) * M_PER_NM;
        const cands = [...this.inRange.values()]
            .map(a => ({ ...a, dist: distanceM(center.lat, center.lon, a.lat, a.lon) }))
            .filter(a => a.dist <= maxM && !this.loaded.has(a.icao) && !this.failed.has(a.icao) && !this.isPending(a.icao) && !this.queue.some(q => q.icao === a.icao))
            .sort((a, b) => a.dist - b.dist);
        this.queue.push(...cands);
        this.queue.sort((a, b) => a.dist - b.dist);
        for (const [req, st] of this.pending) {
            if (now - st.started > LOAD_TIMEOUT_MS) {
                this.pending.delete(req);
                if (st.kind === 'codes') {
                    this.codesUnsupported = true;
                    diag.write('airports', { ev: 'codes-timeout', icao: st.icao, note: 'parking airline codes not delivered - probably not supported by this sim' });
                    continue;
                }
                this.failed.add(st.icao);
                diag.write('airports', { ev: 'timeout', icao: st.icao });
            }
        }
        while (this.sim?.connected && this.pending.size < MAX_PARALLEL && this.queue.length) this.request(this.queue.shift());
    }

    isPending(icao) {
        for (const st of this.pending.values()) if (st.icao === icao) return true;
        return false;
    }

    request(a) {
        const req = this.nextReq++;
        this.pending.set(req, {
            icao: a.icao, started: Date.now(), airport: null, runways: [], points: [], parkings: [], paths: [], lastRunway: null,
        });
        this.sim.h.requestFacilityData(DEF_FAC, req, a.icao, a.region || undefined);
    }

    onAirportList(l) {
        if (l.requestID !== REQ_LIST) return;
        for (const a of l.airports ?? []) {
            if (a.icao) this.inRange.set(a.icao, { icao: a.icao.trim(), region: a.region?.trim(), lat: a.latitude, lon: a.longitude });
        }
    }

    onFacilityData(d) {
        const st = this.pending.get(d.userRequestId);
        if (!st) return;
        const b = d.data;
        if (st.kind === 'codes') {
            try {
                if (d.type === FacilityDataType.TAXI_PARKING) {
                    st.parkings.set(d.uniqueRequestId, { idx: d.itemIndex, n: b.readInt32(), codes: [] });
                } else if (d.type === FacilityDataType.TAXI_PARKING_AIRLINE) {
                    const code = b.readString8().replace(/[^A-Z0-9]/gi, '').toUpperCase();
                    const pk = st.parkings.get(d.parentUniqueRequestId);
                    if (pk && code.length >= 2 && code.length <= 4) pk.codes.push(code);
                    else st.bad++;
                }
            } catch (e) {
                st.bad++;
            }
            return;
        }
        switch (d.type) {
            case FacilityDataType.AIRPORT:
                st.airport = { lat: b.readFloat64(), lon: b.readFloat64(), alt: b.readFloat64() };
                break;
            case FacilityDataType.RUNWAY: {
                const r = {
                    lat: b.readFloat64(), lon: b.readFloat64(), alt: b.readFloat64(),
                    heading: b.readFloat32(), length: b.readFloat32(), width: b.readFloat32(),
                    pNum: b.readInt32(), pDes: b.readInt32(), sNum: b.readInt32(), sDes: b.readInt32(),
                    unique: d.uniqueRequestId, thr: [],
                };
                st.runways.push(r);
                break;
            }
            case FacilityDataType.PAVEMENT: {
                const r = st.runways.find(x => x.unique === d.parentUniqueRequestId);
                if (r) r.thr.push(b.readFloat32());
                break;
            }
            case FacilityDataType.TAXI_POINT:
                st.points[d.itemIndex] = { type: b.readInt32(), bx: b.readFloat32(), bz: b.readFloat32() };
                break;
            case FacilityDataType.TAXI_PARKING:
                st.parkings[d.itemIndex] = {
                    type: b.readInt32(), name: b.readInt32(), number: b.readInt32(),
                    heading: b.readFloat32(), radius: b.readFloat32(), bx: b.readFloat32(), bz: b.readFloat32(),
                };
                break;
            case FacilityDataType.TAXI_PATH:
                st.paths[d.itemIndex] = {
                    type: b.readInt32(), width: b.readFloat32(), rNum: b.readInt32(), rDes: b.readInt32(),
                    start: b.readInt32(), end: b.readInt32(),
                };
                break;
        }
    }

    onFacilityEnd(req) {
        const st = this.pending.get(req);
        if (!st) return;
        this.pending.delete(req);
        if (st.kind === 'codes') return this.applyCodes(st);
        const t0 = st.started;
        try {
            const ap = this.build(st);
            if (!ap) {
                this.failed.add(st.icao);
                diag.write('airports', { ev: 'empty', icao: st.icao });
                return;
            }
            this.loaded.set(ap.icao, ap);
            if (ap.graph && this.codesDefined && !this.codesUnsupported) this.requestCodes(ap);
            const g = ap.graph;
            log.info(`Airport ${ap.icao}: ${ap.runways.length} runways, ${g?.edges.length ?? 0} taxi paths, ${g ? g.nodes.length - g.parkingBase : 0} parkings`);
            diag.write('airports', {
                ev: 'loaded', icao: ap.icao, ms: Date.now() - t0, runways: ap.runways.map(r => r.name),
                points: st.points.length, parkings: st.parkings.length, paths: st.paths.length,
                usableEdges: g?.edges.length ?? 0, axis: ap.axisMode, axisCheck: ap.axisCheck,
            });
        } catch (e) {
            this.failed.add(st.icao);
            log.warn(`Airport ${st.icao}: ${e.message}`);
            diag.write('airports', { ev: 'error', icao: st.icao, message: e.message, stack: e.stack });
        }
    }

    build(st) {
        if (!st.airport) return null;
        const ap = new Airport({ icao: st.icao, lat: st.airport.lat, lon: st.airport.lon, elevFt: st.airport.alt * FT_PER_M, source: 'msfs' });
        for (const r of st.runways) {
            if (!(r.length > 100)) continue;
            const f = new LocalFrame(r.lat, r.lon);
            const hr = (r.heading * Math.PI) / 180;
            const dx = Math.sin(hr) * r.length / 2;
            const dy = Math.cos(hr) * r.length / 2;
            const [lat1, lon1] = f.toLatLon(-dx, -dy); // primary end: you fly in along HEADING
            const [lat2, lon2] = f.toLatLon(dx, dy);
            ap.runways.push(new Runway({
                icao: st.icao, ident1: rwyIdent(r.pNum, r.pDes), ident2: rwyIdent(r.sNum, r.sDes),
                lat1, lon1, lat2, lon2, widthM: r.width, elevFt: r.alt * FT_PER_M,
                disp1: r.thr[0] ?? 0, disp2: r.thr[1] ?? 0, source: 'msfs',
            }));
        }
        if (!ap.runways.length && !st.paths.length) return null;

        // BIAS_X/BIAS_Z axis convention: verify against the runway centrelines
        const modes = [
            { name: 'x=east,z=north', f: p => [p.bx, p.bz] },
            { name: 'x=north,z=east', f: p => [p.bz, p.bx] },
            { name: 'x=east,z=south', f: p => [p.bx, -p.bz] },
        ];
        const rwyPaths = st.paths.filter(p => p?.type === 2);
        let best = modes[0];
        let bestDev = null;
        const checks = {};
        if (rwyPaths.length && ap.runways.length) {
            for (const m of modes) {
                const devs = [];
                for (const p of rwyPaths.slice(0, 200)) {
                    const a = st.points[p.start];
                    if (!a) continue;
                    const [x, y] = m.f(a);
                    const [lat, lon] = ap.frame.toLatLon(x, y);
                    devs.push(Math.min(...ap.runways.map(r => Math.abs(r.rel(0, lat, lon).cross))));
                }
                devs.sort((u, v) => u - v);
                const med = devs.length ? devs[Math.floor(devs.length / 2)] : Infinity;
                checks[m.name] = Math.round(med * 10) / 10;
                if (bestDev === null || med < bestDev) {
                    bestDev = med;
                    best = m;
                }
            }
        }
        ap.axisMode = best.name;
        ap.axisCheck = checks;
        if (bestDev !== null && bestDev > 30) {
            diag.write('anomalies', { kind: 'airport-axis', icao: st.icao, checks, note: 'runway taxi paths do not line up with runways in any axis convention' });
        }
        const points = st.points.map(p => (p ? { type: p.type, ...xy(best.f(p)) } : { type: 0, x: NaN, y: NaN }));
        const parkings = st.parkings.map(p => (p ? { ...p, ...xy(best.f(p)) } : { x: NaN, y: NaN }));
        const paths = st.paths.filter(Boolean).map(p => ({ ...p, rwy: p.type === 2 ? rwyIdent(p.rNum, p.rDes) : null }));
        if (paths.length) ap.graph = new TaxiGraph(ap.frame, points, parkings, paths);
        return ap;
    }

    requestCodes(ap) {
        const req = this.nextReq++;
        this.pending.set(req, { kind: 'codes', icao: ap.icao, started: Date.now(), parkings: new Map(), bad: 0 });
        try {
            this.sim.h.requestFacilityData(DEF_FAC_CODES, req, ap.icao);
        } catch (e) {
            this.pending.delete(req);
            this.codesUnsupported = true;
        }
    }

    /** Store the airline codes on the parking nodes of the taxi graph (node.codes). */
    applyCodes(st) {
        const ap = this.loaded.get(st.icao);
        if (!ap?.graph) return;
        const g = ap.graph;
        let withCodes = 0;
        const all = new Set();
        for (const pk of st.parkings.values()) {
            const node = g.nodes[g.parkingBase + pk.idx];
            if (!node || !pk.codes.length) continue;
            node.codes = pk.codes;
            withCodes++;
            pk.codes.forEach(c => all.add(c));
        }
        log.info(`Airport ${ap.icao}: ${withCodes} parking spots with airline codes${withCodes ? ` (${[...all].slice(0, 12).join(', ')}${all.size > 12 ? '...' : ''})` : ''}`);
        diag.write('airports', { ev: 'codes', icao: ap.icao, parkings: st.parkings.size, withCodes, airlines: [...all], unreadable: st.bad });
    }

    /** All airports with data near a point (MSFS data preferred over OurAirports). */
    nearby(lat, lon, maxM = 8000) {
        const out = [];
        for (const a of this.loaded.values()) if (distanceM(lat, lon, a.lat, a.lon) <= maxM) out.push(a);
        const have = new Set(out.map(a => a.icao));
        for (const a of this.fallbackNear(lat, lon, maxM)) if (!have.has(a.icao)) out.push(a);
        return out;
    }

    fallbackNear(lat, lon, maxM) {
        // coarse cache: recompute the fallback candidate list when the centre moved > 20 km
        const c = this.nearbyCache;
        if (!c.center || distanceM(c.center.lat, c.center.lon, lat, lon) > 20000) {
            c.center = { lat, lon };
            c.list = [...this.fallback.values()].filter(a => distanceM(lat, lon, a.lat, a.lon) < 150000);
        }
        return c.list.filter(a => distanceM(lat, lon, a.lat, a.lon) <= maxM);
    }

    /** The airport whose runway surface contains the point. */
    runwayAt(lat, lon, track) {
        for (const a of this.nearby(lat, lon, 8000)) {
            const r = a.runwayAt(lat, lon, track);
            if (r) return { airport: a, ...r };
        }
        return null;
    }

    /** Airport (MSFS data) with a taxi network around the point. */
    graphAt(lat, lon) {
        let best = null;
        for (const a of this.loaded.values()) {
            if (!a.graph) continue;
            const d = distanceM(lat, lon, a.lat, a.lon);
            if (d < 7000 && (!best || d < best.d)) best = { a, d };
        }
        return best?.a ?? null;
    }

    summary() {
        return [...this.loaded.values()].map(a => ({
            icao: a.icao, runways: a.runways.length, taxiEdges: a.graph?.edges.length ?? 0, source: a.source,
        }));
    }
}

function xy([x, y]) {
    return { x, y };
}
