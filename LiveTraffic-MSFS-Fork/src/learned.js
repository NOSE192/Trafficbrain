// What the live traffic teaches about aircraft and airlines, kept across sessions:
//   - HexInfo: hex -> type + registration. Some reports carry neither (OpenSky, MLAT, a source
//     that does not know the airframe), while another source reported them for the same hex
//     earlier. Kept in cache/hexinfo.json.
//   - AirlineTypes: which types each airline really flies (every aircraft with airline + type
//     counts once). Used so that a substitute livery is never one an airline does not fly
//     (no British Airways A320 at Hong Kong). Kept in cache/airlinetypes.json.
import fs from 'node:fs';
import path from 'node:path';
import { ROOT } from './config.js';
import { log } from './log.js';

const HEX_FILE = path.join(ROOT, 'cache', 'hexinfo.json');
const TYPES_FILE = path.join(ROOT, 'cache', 'airlinetypes.json');
const SAVE_EVERY_MS = 5 * 60 * 1000;

function readJson(file) {
    try {
        return JSON.parse(fs.readFileSync(file, 'utf8'));
    } catch {
        return null;
    }
}

function writeJson(file, obj, what) {
    try {
        fs.mkdirSync(path.dirname(file), { recursive: true });
        fs.writeFileSync(file, JSON.stringify(obj));
        return true;
    } catch (e) {
        log.warn(`Could not save ${what}: ${e.message}`);
        return false;
    }
}

export class HexInfo {
    constructor() {
        this.map = new Map(); // hex -> { t: type, r: reg }
        this.dirty = false;
        this.lastSave = Date.now();
        const j = readJson(HEX_FILE);
        if (j) for (const [hex, v] of Object.entries(j)) this.map.set(hex, v);
        if (this.map.size) log.info(`Aircraft info: ${this.map.size} airframes learned`);
    }

    /**
     * Learns type/registration from a source record (unless `learn` is false) and fills in what
     * the record lacks.
     */
    apply(r, learn = true) {
        if (!r.hex) return;
        const cur = this.map.get(r.hex);
        if (learn && (r.type || r.reg)) {
            const t = r.type ?? cur?.t ?? null;
            const reg = r.reg ?? cur?.r ?? null;
            if (!cur || cur.t !== t || cur.r !== reg) {
                this.map.set(r.hex, { t, r: reg });
                this.dirty = true;
            }
        }
        if (cur) {
            if (!r.type && cur.t) r.type = cur.t;
            if (!r.reg && cur.r) r.reg = cur.r;
        }
        if (this.dirty && Date.now() - this.lastSave > SAVE_EVERY_MS) this.save();
    }

    save() {
        this.lastSave = Date.now();
        if (this.dirty && writeJson(HEX_FILE, Object.fromEntries(this.map), 'aircraft info')) this.dirty = false;
    }
}

export class AirlineTypes {
    constructor() {
        this.map = new Map(); // airline -> Map type -> n
        this.seen = new Set(); // hex counted this session
        this.dirty = false;
        this.lastSave = Date.now();
        const j = readJson(TYPES_FILE);
        if (j) for (const [a, m] of Object.entries(j)) this.map.set(a, new Map(Object.entries(m)));
        else this.bootstrap();
        if (this.map.size) log.info(`Airline fleets: ${this.map.size} airlines learned`);
    }

    /** First start: what the airport statistics (cache/fleet, fleet.js) already learned. */
    bootstrap() {
        const dir = path.join(ROOT, 'cache', 'fleet');
        let files = [];
        try {
            files = fs.readdirSync(dir).filter(f => f.endsWith('.json'));
        } catch {
            return;
        }
        for (const file of files) {
            for (const [k, n] of Object.entries(readJson(path.join(dir, file))?.mix ?? {})) {
                const [airline, type] = k.split('|');
                if (!airline || !type || !(n > 0)) continue;
                const m = this.map.get(airline) ?? new Map();
                m.set(type, (m.get(type) ?? 0) + n);
                this.map.set(airline, m);
                this.dirty = true;
            }
        }
    }

    observe(flights) {
        for (const f of flights) {
            const airline = f.airline;
            const type = f.type?.toUpperCase();
            if (!airline || !type || this.seen.has(f.hex)) continue;
            this.seen.add(f.hex);
            const m = this.map.get(airline) ?? new Map();
            m.set(type, (m.get(type) ?? 0) + 1);
            this.map.set(airline, m);
            this.dirty = true;
        }
        if (Date.now() - this.lastSave > SAVE_EVERY_MS) this.save();
    }

    /** Types seen with `airline` as Map type -> n, or null if the airline was never seen. */
    typesOf(airline) {
        return this.map.get(airline) ?? null;
    }

    save() {
        this.lastSave = Date.now();
        if (!this.dirty) return;
        const out = {};
        for (const [a, m] of this.map) out[a] = Object.fromEntries(m);
        if (writeJson(TYPES_FILE, out, 'airline fleets')) this.dirty = false;
    }
}
