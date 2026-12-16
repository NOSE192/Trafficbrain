// Diagnostic logging. Every run gets its own folder logs/<date_time>/ with:
//   main.log          human-readable log (all levels, including debug)
//   session.json      versions, config (secrets masked), sim info, model summary
//   positions.jsonl   every position received: accepted or rejected (+ reason)
//   sim.jsonl         SimConnect traffic: create/assign/take-over/remove, exceptions,
//                     object info from the sim, user position, QNH, config changes
//   flights.jsonl     once per second, the displayed state of every injected aircraft
//   procedures.jsonl  every take-off / landing that was shaped onto a runway
//   airports.jsonl    airports loaded from the sim (counts, taxi network axis check)
//   anomalies.jsonl   anything suspicious: jumps, speed mismatches, ground clamps, frame stalls
//   marks.jsonl       user marks (Enter in the console / window) with a full snapshot at that moment
// All .jsonl lines carry "ts" (local ISO time) and "T" (display time, unix s).
import fs from 'node:fs';
import path from 'node:path';
import os from 'node:os';
import { ROOT } from './config.js';

const KEEP_SESSIONS = 10;
const streams = {};
let dir = null;
let session = {};
let enabled = true;

function stamp(d = new Date()) {
    const p = n => String(n).padStart(2, '0');
    return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())}_${p(d.getHours())}-${p(d.getMinutes())}-${p(d.getSeconds())}`;
}

function localIso(d = new Date()) {
    return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().replace('Z', '');
}

function mask(cfg) {
    return JSON.parse(JSON.stringify(cfg, (k, v) => (/secret|password|token/i.test(k) && v ? '***' : v)));
}

function pruneOldSessions(base) {
    const all = fs.readdirSync(base, { withFileTypes: true }).filter(e => e.isDirectory()).map(e => e.name).sort();
    for (const old of all.slice(0, Math.max(0, all.length - KEEP_SESSIONS))) {
        fs.rmSync(path.join(base, old), { recursive: true, force: true });
    }
}

export const diag = {
    get dir() {
        return dir;
    },

    get sessionInfo() {
        return session;
    },

    init(cfg, mode) {
        enabled = cfg.diagnostics !== false;
        const base = path.join(ROOT, 'logs');
        fs.mkdirSync(base, { recursive: true });
        pruneOldSessions(base);
        dir = path.join(base, stamp() + (mode === 'dry' ? '_dry' : ''));
        fs.mkdirSync(dir, { recursive: true });
        session = {
            app: 'LiveTraffic MSFS',
            version: JSON.parse(fs.readFileSync(path.join(ROOT, 'package.json'), 'utf8')).version,
            mode,
            started: localIso(),
            clockNote: 'ts = local PC time; data timestamps are taken relative to the PC clock',
            node: process.version,
            os: `${os.type()} ${os.release()} ${os.arch()}`,
            timezoneOffsetMin: -new Date().getTimezoneOffset(),
            config: mask(cfg),
        };
        this.saveSession();
        return dir;
    },

    /** Merge info into session.json. */
    session(info) {
        Object.assign(session, info);
        this.saveSession();
    },

    saveSession() {
        if (dir) fs.writeFileSync(path.join(dir, 'session.json'), JSON.stringify(session, null, 2));
    },

    write(name, obj) {
        if (!dir || (!enabled && name !== 'marks')) return;
        let s = streams[name];
        if (!s) s = streams[name] = fs.createWriteStream(path.join(dir, `${name}.jsonl`), { flags: 'a' });
        s.write(JSON.stringify({ ts: localIso(), ...obj }, round) + '\n');
    },

    close() {
        for (const s of Object.values(streams)) s.end();
    },
};

/** JSON replacer: trims float noise to keep files small but precise enough. */
function round(k, v) {
    if (typeof v !== 'number' || Number.isInteger(v)) return v;
    if (k === 'lat' || k === 'lon') return Math.round(v * 1e6) / 1e6;
    if (k === 'T' || k === 't') return Math.round(v * 1000) / 1000;
    return Math.round(v * 100) / 100;
}
