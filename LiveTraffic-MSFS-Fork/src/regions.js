// Which airlines fly aircraft of which registration prefix, learned from the live traffic
// (every aircraft with a known airline and registration counts once). Used to give an aircraft
// without a usable airline livery the livery of an airline of its own country: "JA307J" -> JAL,
// ANA, ...; "B-326D" -> Chinese airlines. Kept in cache/regprefix.json.
import fs from 'node:fs';
import path from 'node:path';
import { ROOT } from './config.js';
import { log } from './log.js';

const FILE = path.join(ROOT, 'cache', 'regprefix.json');
const MAX_PREFIX = 3; // "B32", "JA3", "N12" ... down to "B", "J", "N"
const MIN_SAMPLES = 5; // a prefix is trusted once this many aircraft were seen with it
const SAVE_EVERY_MS = 5 * 60 * 1000;

export const normReg = r => r?.toUpperCase().replace(/[^A-Z0-9]/g, '') || null;

export class RegAirlines {
    constructor() {
        this.prefixes = new Map(); // prefix -> Map airline -> n
        this.seen = new Set(); // hex counted this session
        this.dirty = false;
        this.lastSave = Date.now();
        try {
            const j = JSON.parse(fs.readFileSync(FILE, 'utf8'));
            for (const [p, m] of Object.entries(j)) this.prefixes.set(p, new Map(Object.entries(m)));
            log.info(`Registration prefixes: ${this.prefixes.size} learned`);
        } catch {
            // nothing learned yet
        }
    }

    observe(flights) {
        for (const f of flights) {
            const reg = normReg(f.reg);
            const airline = f.airline;
            if (!reg || !airline || reg.length < 3 || this.seen.has(f.hex)) continue;
            this.seen.add(f.hex);
            for (let n = 1; n <= MAX_PREFIX && n < reg.length; n++) {
                const p = reg.slice(0, n);
                const m = this.prefixes.get(p) ?? new Map();
                m.set(airline, (m.get(airline) ?? 0) + 1);
                this.prefixes.set(p, m);
            }
            this.dirty = true;
        }
        if (Date.now() - this.lastSave > SAVE_EVERY_MS) this.save();
    }

    save() {
        this.lastSave = Date.now();
        if (!this.dirty) return;
        try {
            fs.mkdirSync(path.dirname(FILE), { recursive: true });
            const out = {};
            for (const [p, m] of this.prefixes) out[p] = Object.fromEntries(m);
            fs.writeFileSync(FILE, JSON.stringify(out));
            this.dirty = false;
        } catch (e) {
            log.warn(`Could not save registration prefixes: ${e.message}`);
        }
    }

    /** Airlines flying aircraft registered like `reg`, as Map airline -> n (longest trusted prefix), or null. */
    airlinesFor(reg) {
        const r = normReg(reg);
        if (!r) return null;
        for (let n = Math.min(MAX_PREFIX, r.length - 1); n >= 1; n--) {
            const m = this.prefixes.get(r.slice(0, n));
            if (m && [...m.values()].reduce((a, b) => a + b, 0) >= MIN_SAMPLES) return m;
        }
        return null;
    }
}
