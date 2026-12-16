// Optional OpenSky aircraft database (CSV) for hex -> registration/type lookups.
// Only needed for the OpenSky source, which does not report type or registration.
import fs from 'node:fs';
import readline from 'node:readline';
import { log } from './log.js';

/** Splits one CSV line where fields may be quoted with single quotes. */
function splitCsv(line) {
    const out = [];
    let cur = '';
    let q = false;
    for (let i = 0; i < line.length; i++) {
        const c = line[i];
        if (q) {
            if (c === "'" && line[i + 1] === "'") {
                cur += "'";
                i++;
            } else if (c === "'") q = false;
            else cur += c;
        } else if (c === "'") q = true;
        else if (c === ',') {
            out.push(cur);
            cur = '';
        } else cur += c;
    }
    out.push(cur);
    return out;
}

export async function loadAircraftDb(file) {
    if (!file) return null;
    if (!fs.existsSync(file)) {
        log.warn(`Aircraft database not found: ${file}`);
        return null;
    }
    const map = new Map();
    const rl = readline.createInterface({ input: fs.createReadStream(file), crlfDelay: Infinity });
    let cols = null;
    for await (const line of rl) {
        const f = splitCsv(line);
        if (!cols) {
            cols = Object.fromEntries(f.map((n, i) => [n, i]));
            continue;
        }
        const type = f[cols.typecode]?.trim();
        const reg = f[cols.registration]?.trim();
        if (!type && !reg) continue;
        map.set(f[cols.icao24].toLowerCase(), { type: type || null, reg: reg || null });
    }
    log.info(`Aircraft database: ${map.size} entries`);
    return map;
}
