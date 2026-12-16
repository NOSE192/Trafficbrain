// Terminal zones of airports: which airlines park where (for parked aircraft).
//
// Rules come from resources/gate-rules.json (bundled) and static.gateRules in config.json (an
// airport there replaces the bundled entry; null switches the bundled one off):
//   { "EGLL": { "zones": [ { "name": "T5", "airlines": ["BAW", "IBE"], "strict": true,
//                            "polygon": [[lat, lon], ...] }, ... ] } }
// A zone is found for a spot by stand number ("stands": ["401-470", "480"]) or label
// ("labelPattern": "^Gate B"), else by area ("polygon", or "circle": [lat, lon, radiusM]);
// the first matching zone wins. Meaning:
//   - an airline listed in some zones parks only in those zones (spots outside every zone are free);
//   - "strict": only the listed airlines park in the zone;
//   - "shared": anyone may park there (remote stands next to a terminal);
//   - "types" / "excludeTypes": aircraft types allowed / not allowed in the zone.
import fs from 'node:fs';
import path from 'node:path';
import { ROOT } from './config.js';
import { log } from './log.js';
import { distanceM } from './geo.js';

const BUNDLED = path.join(ROOT, 'resources', 'gate-rules.json');

// how strong a rule is (see Statics.violation): rules of the user beat everything but the size
export const RULE_LEVEL = { learned: 1, bundled: 2, scenery: 3, user: 4 };

let bundled;
function loadBundled() {
    if (bundled === undefined) {
        try {
            bundled = JSON.parse(fs.readFileSync(BUNDLED, 'utf8').replace(/^﻿/, ''));
        } catch (e) {
            bundled = {};
            if (e.code !== 'ENOENT') log.warn(`Gate rules not usable (${BUNDLED}): ${e.message}`);
        }
    }
    return bundled;
}

const upperSet = list => (Array.isArray(list) && list.length ? new Set(list.map(s => String(s).toUpperCase())) : null);

function parseStands(list) {
    if (!Array.isArray(list)) return null;
    const out = [];
    for (const s of list) {
        const m = String(s).match(/^\s*(\d+)\s*(?:-\s*(\d+))?\s*$/);
        if (m) out.push([Number(m[1]), Number(m[2] ?? m[1])]);
    }
    return out.length ? out : null;
}

function insidePolygon(lat, lon, poly) {
    let inside = false;
    for (let i = 0, j = poly.length - 1; i < poly.length; j = i++) {
        const [ai, oi] = poly[i];
        const [aj, oj] = poly[j];
        if (oi > lon !== oj > lon && lat < ((aj - ai) * (lon - oi)) / (oj - oi) + ai) inside = !inside;
    }
    return inside;
}

/**
 * Rules for an airport, or null: { level, source, zones: [...], homes: Map airline -> Set zone name }.
 */
export function gateRulesFor(cfg, icao) {
    const user = cfg.static?.gateRules ?? {};
    let raw;
    let level;
    if (Object.prototype.hasOwnProperty.call(user, icao)) {
        raw = user[icao];
        level = RULE_LEVEL.user;
    } else {
        raw = loadBundled()[icao];
        level = RULE_LEVEL.bundled;
    }
    if (!raw || !Array.isArray(raw.zones) || !raw.zones.length) return null;
    const zones = raw.zones.map((z, i) => ({
        name: String(z.name ?? `zone ${i + 1}`),
        airlines: upperSet(z.airlines) ?? new Set(),
        strict: z.strict === true,
        shared: z.shared === true,
        types: upperSet(z.types),
        excludeTypes: upperSet(z.excludeTypes),
        stands: parseStands(z.stands),
        labelPattern: z.labelPattern ? new RegExp(z.labelPattern, 'i') : null,
        polygon: Array.isArray(z.polygon) && z.polygon.length >= 3 ? z.polygon : null,
        circle: Array.isArray(z.circle) && z.circle.length === 3 ? z.circle : null,
    }));
    const homes = new Map();
    for (const z of zones) {
        if (z.shared) continue;
        for (const a of z.airlines) {
            if (!homes.has(a)) homes.set(a, new Set());
            homes.get(a).add(z.name);
        }
    }
    return { level, source: level === RULE_LEVEL.user ? 'config' : 'bundled', zones, homes };
}

/** Zone of a parking spot: by stand number / label first, then by area. */
export function zoneOf(rules, lat, lon, label) {
    if (!rules) return null;
    const num = Number(String(label ?? '').match(/(\d+)\D*$/)?.[1] ?? NaN);
    for (const z of rules.zones) {
        if (z.labelPattern?.test(label ?? '')) return z;
        if (z.stands && Number.isFinite(num) && z.stands.some(([a, b]) => num >= a && num <= b)) return z;
    }
    for (const z of rules.zones) {
        if (z.polygon && insidePolygon(lat, lon, z.polygon)) return z;
        if (z.circle && distanceM(lat, lon, z.circle[0], z.circle[1]) <= z.circle[2]) return z;
    }
    return null;
}
