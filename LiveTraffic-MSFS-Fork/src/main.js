// LiveTraffic MSFS - shows live ADS-B traffic in Microsoft Flight Simulator 2020/2024.
//
//   node src/main.js                      normal operation (needs MSFS running)
//   node src/main.js --dry [LAT LON]      no sim: fetch + interpolate around LAT/LON and log states
//   --window=browser|app|none             which window to open (default: ask in the console)
//
// Press Enter in the console (or "Метка" in the window) to put a mark with a full snapshot into the log;
// "w" + Enter reopens the window.
import readline from 'node:readline';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { loadConfig, uiLang, ROOT } from './config.js';
import { initLog, log } from './log.js';
import { diag } from './diag.js';
import { Flight, systemsFor, smoothAttitude, smoothPosition } from './flight.js';
import { ModelMatcher, loadDoc8643, markerClass } from './models.js';
import { ReadsbSource } from './sources/readsb.js';
import { OpenSkySource } from './sources/opensky.js';
import { TrafficBrainSource } from './sources/trafficbrain.js';
import { loadAircraftDb } from './aircraftdb.js';
import { Sim } from './sim.js';
import { AirportManager } from './airports.js';
import { Procedures } from './procedures.js';
import { perfFor } from './perf.js';
import { Qnh } from './metar.js';
import { startWeb, openWindow, openUrl, candidatePorts } from './web.js';
import { adoptAutostart } from './autostart.js';
import { Statics } from './statics.js';
import { Vehicles } from './vehicles.js';
import { Fleet } from './fleet.js';
import { GroundSeparation, flightTime } from './separation.js';
import { RegAirlines } from './regions.js';
import { HexInfo, AirlineTypes } from './learned.js';
import { distanceM, angleDiff, vecHeading, LocalFrame, M_PER_NM, MS_PER_KT } from './geo.js';
import { nowSec } from './clock.js';

const args = process.argv.slice(2);
const dry = args.includes('--dry');
const nums = args.filter(a => !a.startsWith('--')).map(Number);
const dryCenter = dry ? { lat: nums[0] ?? 50.033, lon: nums[1] ?? 8.57 } : null;

// ---------------------------------------------------------------- window choice

const WINDOW_MODES = ['browser', 'app', 'none'];
const WINDOW_LAST = path.join(ROOT, 'cache', 'window.txt');
const WINDOW_ASK_SEC = 10;

/** browser | app | none - from --window=, --no-window, config ui.window, or the start menu ("ask"). */
async function windowMode() {
    const arg = args.find(a => a.startsWith('--window='))?.split('=')[1];
    if (WINDOW_MODES.includes(arg)) return arg;
    if (args.includes('--no-window') || cfg.ui?.openWindow === false) return 'none';
    const mode = cfg.ui?.window ?? 'ask';
    if (WINDOW_MODES.includes(mode)) return mode;
    let last = 'app';
    try {
        const s = fs.readFileSync(WINDOW_LAST, 'utf8').trim();
        if (WINDOW_MODES.includes(s)) last = s;
    } catch {}
    if (!process.stdin.isTTY) return last;
    const chosen = await askWindow(last);
    try {
        fs.mkdirSync(path.dirname(WINDOW_LAST), { recursive: true });
        fs.writeFileSync(WINDOW_LAST, chosen);
    } catch {}
    return chosen;
}

/** The running copy of the program: { url, root, version } (root/version null for versions before 3.6), or null. */
async function findRunning(cfgPort) {
    for (const port of candidatePorts(cfgPort)) {
        const url = `http://127.0.0.1:${port}/`;
        const ok = await fetch(`${url}api/state`, { signal: AbortSignal.timeout(1000) }).then(r => r.ok, () => false);
        if (!ok) continue;
        const info = await fetch(`${url}api/instance`, { signal: AbortSignal.timeout(1000) }).then(r => (r.ok ? r.json() : null), () => null);
        return { url, root: info?.root ?? null, version: info?.version ?? null };
    }
    return null;
}

/** Second start: show the window of the running copy (it opens it itself, an old one gets one from us). */
async function showRunning(r) {
    const ru = uiLang(cfg) === 'ru';
    const arg = args.find(a => a.startsWith('--window='))?.split('=')[1];
    const mode = arg === 'browser' || arg === 'app' ? arg : undefined;
    const same = r.root && path.resolve(r.root).toLowerCase() === path.resolve(ROOT).toLowerCase();
    if (r.root) {
        await fetch(`${r.url}api/window`, { method: 'POST', body: JSON.stringify({ mode }), signal: AbortSignal.timeout(3000) }).catch(() => {});
    } else {
        // a version without /api/window: open a window to it from here
        const exe = path.join(ROOT, 'LiveTraffic MSFS.exe');
        if (mode !== 'browser' && fs.existsSync(exe)) spawn(exe, ['--window', r.url], { detached: true, stdio: 'ignore' }).unref();
        else openUrl(r.url);
    }
    if (same) {
        console.log(ru ? 'LiveTraffic MSFS уже запущен - открываю его окно.' : 'LiveTraffic MSFS is already running - opening its window.');
    } else {
        const where = r.root ? `${r.root}${r.version ? ` (${r.version})` : ''}` : (ru ? 'старая версия' : 'an older version');
        console.log(ru
            ? `Уже работает другая копия LiveTraffic MSFS: ${where} - открываю её окно.
Чтобы запустить эту версию, закройте ту (Ctrl+C в её консоли). Если её запускает симулятор, включите
"Запускать вместе с симулятором" заново в настройках этой версии.`
            : `Another copy of LiveTraffic MSFS is running: ${where} - opening its window.
To run this version, close that one (Ctrl+C in its console). If the simulator starts it, turn
"Start with the simulator" on again in the settings of this version.`);
    }
    await new Promise(res => setTimeout(res, same ? 1500 : 6000));
}

/** Start menu: one key press 1-3; Enter or the timeout take the last choice. */
function askWindow(last) {
    const ru = uiLang(cfg) === 'ru';
    const labels = ru ? { browser: 'Браузер (вкладка)', app: 'Отдельное приложение', none: 'Без окна (только консоль)' }
        : { browser: 'Browser (tab)', app: 'Separate app window', none: 'No window (console only)' };
    const def = String(WINDOW_MODES.indexOf(last) + 1);
    console.log(ru ? '\nLiveTraffic MSFS - какое окно открыть?' : '\nLiveTraffic MSFS - which window to open?');
    WINDOW_MODES.forEach((m, i) => console.log(`  [${i + 1}] ${labels[m]}${m === last ? (ru ? '   <- прошлый выбор' : '   <- last choice') : ''}`));
    return new Promise(resolve => {
        let left = WINDOW_ASK_SEC;
        const prompt = () => process.stdout.write(ru ? `\r  Нажмите 1-3 (Enter или через ${left} с - ${def}): `
            : `\r  Press 1-3 (Enter or in ${left} s - ${def}): `);
        const done = key => {
            clearInterval(timer);
            process.stdin.off('data', onKey);
            process.stdin.setRawMode(false);
            process.stdin.pause();
            const mode = WINDOW_MODES[Number(key) - 1];
            process.stdout.write(`${key}\n  -> ${labels[mode]}\n\n`);
            resolve(mode);
        };
        const onKey = k => {
            if (k === '\u0003') process.exit(0); // Ctrl+C
            if (k === '\r' || k === '\n') return done(def);
            if (['1', '2', '3'].includes(k)) done(k);
        };
        const timer = setInterval(() => {
            if (--left <= 0) return done(def);
            prompt();
        }, 1000);
        prompt();
        process.stdin.setRawMode(true);
        process.stdin.setEncoding('utf8');
        process.stdin.resume();
        process.stdin.on('data', onKey);
    });
}

const cfg = loadConfig();
const portArg = args.find(a => a.startsWith('--port='));
if (portArg) cfg.ui = { ...cfg.ui, port: Number(portArg.split('=')[1]) };
// One copy only: the simulator may start the program (EXE.xml) while it is already running - two copies
// would inject every aircraft twice. A running copy answers on the UI port; it is asked to show its
// window, so starting the program again always gives a window (before, it just quit: no window at all
// when the simulator had started the program in the background, or an older copy from another folder).
if (cfg.ui?.enabled !== false) {
    const running = await findRunning(cfg.ui?.port ?? 42901);
    if (running) {
        await showRunning(running);
        process.exit(0);
    }
}
if (cfg.ui?.enabled !== false) cfg.ui = { ...cfg.ui, window: await windowMode() };
const defaults = JSON.parse(fs.readFileSync(path.join(ROOT, 'config.default.json'), 'utf8'));
initLog(diag.init(cfg, dry ? 'dry' : 'live'), cfg.debug);

const VERSION = JSON.parse(fs.readFileSync(path.join(ROOT, 'package.json'), 'utf8')).version;
const flights = new Map(); // hex -> Flight
const MAX_CREATES_PER_TICK = 4;
const CREATE_RETRY_MS = 30000;
const SOURCE_DEAD_MS = 3 * 60 * 1000; // a source failing this long...
const SOURCE_SUSPEND_MS = 10 * 60 * 1000; // ...is switched off this long (if another one works)
const startedAt = Date.now();
let sources = [];
let sim = null;
let models = null;
let marks = 0;
let paused = false;
let statics = null; // parked aircraft + released spots (live mode only)
// ground vehicles (classified in dry mode too; shown only with the sim)
const vehicles = new Vehicles(cfg, { connected: false, create() {}, remove() {}, groundAltFt: () => null });
let fleet = null; // airline/type statistics per airport
let regAirlines = null; // registration prefix -> airlines (for substitute liveries)
const hexInfo = new HexInfo(); // hex -> type/registration learned from earlier reports
const airlineTypes = new AirlineTypes(); // airline -> types it flies (for substitute liveries)
// A standing aircraft that has not reported for this long gives way to live traffic that comes
// to its place (it has most likely left, or parked with the transponder off long ago).
const YIELD_DATA_AGE_S = 45;
const YIELD_WAIT_S = 15; // ...when another aircraft has waited behind it this long
// liveries.liveUpdate (Settings: "update type and livery on the fly") off - for weaker PCs:
// no re-matching once the type arrives, rare retries for aircraft without a model, rare learning
const liveUpdate = () => cfg.liveries?.liveUpdate !== false;

/**
 * The tail number (ATC ID) given to the sim: TCAS of add-on aircraft and the labels show it, and liveries
 * with a painted-on registration print it. An airline flight gets its callsign ("BAW247"), everything else
 * its registration; tailNumber: "registration" in config.json gives the registration always.
 */
function tailFor(f) {
    const cs = f.callsign?.trim();
    if (cfg.tailNumber !== 'registration' && cs && f.airline) return cs;
    return f.reg ?? cs ?? '';
}
const NO_MODEL_RETRY_OFF_MS = 5 * 60 * 1000;
const LEARN_EVERY_OFF_S = 30;

const doc8643 = loadDoc8643();
const airports = new AirportManager(cfg);
const qnh = new Qnh();
const procedures = new Procedures(airports, f => perfFor(doc8643.get(f.type?.toUpperCase()), f.category), cfg);
const separation = new GroundSeparation(cfg, type => doc8643.get(type), airports);

// Traffic control from the window: hidden aircraft stay tracked (map, list) but are not in the
// sim until shown again; deleted ones are dropped and their data ignored for this session.
const userHidden = new Set(); // hex
const userDeleted = new Map(); // hex -> { cs, type, reg, at }

// ---------------------------------------------------------------- sources

async function makeSources() {
    const list = [];
    // TrafficBrain offline AI traffic (priority over ADS-B sources)
    if (cfg.sources.trafficbrain?.enabled) list.push(new TrafficBrainSource(cfg.sources.trafficbrain));
    // ADS-B sources (adsb.fi, adsb.lol, OpenSky)
    for (const id of ['adsbfi', 'adsblol']) if (cfg.sources[id]?.enabled) list.push(new ReadsbSource(id, cfg.sources[id]));
    if (cfg.sources.opensky?.enabled) list.push(new OpenSkySource(cfg.sources.opensky, await loadAircraftDb(cfg.aircraftDbCsv)));
    if (!list.length) throw new Error('No traffic source enabled in config');
    return list;
}

// read from cfg on every use: the window changes cfg.ignoreCallsigns without a restart
const isIgnored = cs => !!cs && (cfg.ignoreCallsigns ?? []).some(s => String(s).trim().toUpperCase() === cs.trim().toUpperCase());
const displayTime = () => nowSec() - cfg.bufferDelaySec;
const center = () => (dry ? dryCenter : sim?.user ?? null);

function ingest(records) {
    let added = 0;
    const now = nowSec();
    const T = displayTime();
    for (const r of records) {
        hexInfo.apply(r, liveUpdate()); // fills in type/registration this source does not report
        let minT = T + 1;
        let result;
        const vehicle = vehicles.classify(r);
        if (isIgnored(r.callsign)) {
            result = 'ignored callsign';
            // the aircraft may already be in the sim from before the callsign was added
            const f = flights.get(r.hex);
            if (f) {
                if (f.objectId !== undefined) removeFlight(f, 'ignored callsign');
                if (!f.creating) flights.delete(r.hex);
            }
        } else if (userDeleted.has(r.hex)) result = 'deleted by user';
        else if (vehicle) {
            // recognised late (an earlier source did not report the category): no longer an aircraft
            const f = flights.get(r.hex);
            if (f) {
                if (f.objectId !== undefined) removeFlight(f, `ground vehicle (${vehicle})`);
                if (!f.creating) flights.delete(r.hex);
            }
            if (vehicles.shows(vehicle)) {
                vehicles.add(r, vehicle);
                result = `ground vehicle (${vehicle})`;
            } else result = `ground vehicle (${vehicle}) - not shown`;
        } else if (r.altBaroFt !== null && r.altBaroFt > cfg.maxAltitudeFt) result = 'above maxAltitudeFt';
        else {
            let f = flights.get(r.hex);
            if (!f) flights.set(r.hex, (f = new Flight(r.hex)));
            minT = flightTime(f, T) + 1;
            if (f.add(r, minT)) added++;
            result = f.lastResult;
        }
        diag.write('positions', {
            hex: r.hex, src: r.source, kind: r.kind ?? null, t: r.t, age: now - r.t, T: minT - 1,
            lat: r.lat, lon: r.lon, alt: r.altBaroFt, geom: r.altGeomFt, gnd: r.onGround,
            gs: r.gsKt, trk: r.track, vs: r.vsFpm, cs: r.callsign, type: r.type, reg: r.reg, cat: r.category,
            result,
        });
    }
    return added;
}

function pollSources(c) {
    for (const s of sources) {
        s.poll(c, cfg.fetchRadiusNm).then(res => {
            if (!res) return;
            if (res.recs) {
                const recs = res.recs;
                const added = ingest(recs);
                log.debug(`${s.name}: ${recs.length} aircraft, ${added} new positions`);
                diag.write('sim', { ev: 'fetch', src: s.name, count: recs.length, added, center: { lat: c.lat, lon: c.lon } });
                if (s.recovered) {
                    s.recovered = false;
                    log.info(`${s.name}: working again`);
                    diag.write('anomalies', { kind: 'source-recovered', src: s.name, count: recs.length });
                }
                return;
            }
            diag.write('anomalies', {
                kind: 'source-error', src: s.name, error: res.error, errors: s.errors, nextInSec: s.interval / 1000,
                failingSec: Math.round((Date.now() - s.failingSince) / 1000), center: { lat: c.lat, lon: c.lon },
            });
            suspendIfDead(s);
        });
    }
}

/**
 * A source failing for SOURCE_DEAD_MS while another one works is switched off for
 * SOURCE_SUSPEND_MS: no point hammering a server that blocks us. When all sources fail they
 * keep retrying with the normal back-off, so the traffic comes back as soon as one recovers.
 */
function suspendIfDead(s) {
    if (Date.now() - s.failingSince < SOURCE_DEAD_MS) return;
    const working = sources.filter(o => o !== s && !o.errors && Date.now() - o.lastOkAt < SOURCE_DEAD_MS);
    if (!working.length) return;
    s.suspend(SOURCE_SUSPEND_MS);
    log.warn(`${s.name}: failing for ${Math.round((Date.now() - s.failingSince) / 60000)} min (${s.lastError}) - switched off for ${SOURCE_SUSPEND_MS / 60000} min, using ${working.map(o => o.name).join(', ')}`);
    diag.write('anomalies', { kind: 'source-suspended', src: s.name, error: s.lastError, failingSec: Math.round((Date.now() - s.failingSince) / 1000), forSec: SOURCE_SUSPEND_MS / 1000, using: working.map(o => o.name) });
}

/** Interpolation environment for one flight. */
function envFor(f, groundFt) {
    const c = center();
    return {
        qnh: qnh.get(c),
        groundFt,
        ground: cfg.taxiSnap > 0 ? { airports, k: cfg.taxiSnap } : null,
    };
}

/** Ground elevation for dry runs: nearest airport elevation (+ gear), else a Frankfurt-like default. */
function dryGround(lat, lon) {
    const a = airports.nearby(lat, lon, 10000)[0];
    return a ? a.elevFt + 8 : 364;
}

// Take-off/landing recomputation is time-sliced: all flights used to come due in the same second
// (every 3 s), which froze the traffic for ~180 ms (seen as jerks, 20 stalls a minute). Now each
// manage() tick spends at most PROC_BUDGET_MS on it; flights left over are served next tick
// (oldest first through the starvation guard), their displayed time is ~60 s in the future anyway.
const PROC_BUDGET_MS = 12;
const PROC_STARVE_MS = 8000;
let procSpentMs = 0;
let procDeferred = 0;

function runProcedures(f, T) {
    if (cfg.procedures === false) return;
    f.procSeen ??= Date.now();
    if (procSpentMs >= PROC_BUDGET_MS && Date.now() - (f.procAt ?? f.procSeen) < PROC_STARVE_MS) {
        procDeferred++;
        return;
    }
    const t0 = performance.now();
    try {
        procedures.update(f, T, qnh.get(center()));
    } catch (e) {
        diag.write('anomalies', { kind: 'procedure-error', hex: f.hex, cs: f.label, message: e.message, stack: e.stack });
    }
    procSpentMs += performance.now() - t0;
}

// ---------------------------------------------------------------- per-frame checks (live and dry)

/**
 * Detects visible glitches: movement between two frames that the displayed speed does
 * not explain, displayed speed far above reported speed, big ground clamps, invalid numbers.
 */
function checkFrame(f, st, vis) {
    const now = performance.now();
    if (![st.lat, st.lon, st.alt, st.heading, st.pitch, vis.bank, vis.pitch].every(Number.isFinite)) {
        anomaly(f, 'invalid-number', { st });
        return;
    }
    if (f.prevFrame) {
        const dt = (now - f.prevFrame.at) / 1000;
        const moved = distanceM(f.prevFrame.lat, f.prevFrame.lon, st.lat, st.lon);
        // +25 m: gliding back onto the track after a smoothed discontinuity is not a jump
        const explained = Math.max(st.gs, f.prevFrame.gs) * MS_PER_KT * dt * 1.5 + 25;
        if (moved > explained && dt < 1) anomaly(f, 'jump', { moved, explained, dt, seg: st.seg, from: f.prevFrame, to: { lat: st.lat, lon: st.lon } });
        const dAlt = Math.abs(st.alt - f.prevFrame.alt);
        if (dAlt > 50 + (Math.abs(st.vs) / 60) * dt * 2 && dt < 1) anomaly(f, 'alt-jump', { dAlt, dt, vs: st.vs, from: f.prevFrame.alt, to: st.alt, seg: st.seg });
        if (Math.abs(vis.pitch - f.prevFrame.pitch) > 1 && dt < 0.2) anomaly(f, 'pitch-jump', { from: f.prevFrame.pitch, to: vis.pitch, target: st.pitch, phase: st.phase, seg: st.seg });
    }
    const reported = Math.max(0, ...f.pos.map(p => p.gs ?? 0));
    if (reported > 0 && st.gs > reported * 1.6 + 40) anomaly(f, 'speed', { displayed: st.gs, reported, seg: st.seg });
    if (!st.onGround && st.altRaw !== null && st.agl !== null && st.alt - st.altRaw > 300) {
        anomaly(f, 'below-ground', { altRaw: st.altRaw, clampedTo: st.alt, phase: st.phase, note: 'altitude far below ground: QNH or terrain mismatch?' });
    }
    if (st.onGround && vis.pitch > 1 && !['takeoff roll', 'roll-out', 'final'].includes(st.phase)) anomaly(f, 'nose-up-on-ground', { pitch: vis.pitch, gs: st.gs, phase: st.phase, seg: st.seg });
    if (st.snap && st.snap.dev > 25) anomaly(f, 'far-from-taxiway', { snap: st.snap, gs: st.gs });
    // turning while (almost) standing still
    if (st.onGround && st.gs < 1.5 && f.prevFrame?.hdg !== undefined) {
        f.spinAcc = (f.spinAcc ?? 0) + Math.abs(((vis.heading - f.prevFrame.hdg + 540) % 360) - 180);
        if (f.spinAcc > 45) {
            anomaly(f, 'spin-on-ground', { turnedDeg: f.spinAcc, heading: vis.heading, target: st.heading, gs: st.gs, snap: st.snap, seg: st.seg });
            f.spinAcc = 0;
        }
    } else f.spinAcc = 0;
    f.prevFrame = { at: now, lat: st.lat, lon: st.lon, alt: st.alt, gs: st.gs, pitch: vis.pitch, hdg: vis.heading };
}

/** Rate-limited anomaly log: first 5 per flight and kind, then every 200th. */
function anomaly(f, kind, data) {
    f.anomalies ??= {};
    const n = (f.anomalies[kind] = (f.anomalies[kind] ?? 0) + 1);
    if (n <= 5 || n % 200 === 0) diag.write('anomalies', { kind, hex: f.hex, cs: f.label, type: f.type, count: n, T: displayTime(), ...data });
}

function snapshot(f, st) {
    const info = sim && f.objectId !== undefined ? sim.objectInfo(f.objectId) : null;
    const now = nowSec();
    const T = flightTime(f, displayTime());
    return {
        hex: f.hex, cs: f.label, type: f.type, reg: f.reg, airline: f.airline,
        model: f.model?.title ?? null, how: f.model?.how ?? null, objectId: f.objectId ?? null,
        T, dataAge: now - f.lastT, nextIn: st?.seg.t1 ? st.seg.t1 - T : null, sep: separation.info(f) ?? undefined,
        pts: f.pos.length, active: f.active().length, rejected: f.rejected, dist: f.dist ?? null,
        st: st && {
            lat: st.lat, lon: st.lon, alt: st.alt, altRaw: st.altRaw, agl: st.agl, gnd: st.onGround,
            trk: st.heading, hdg: f.vis?.heading, pitch: f.vis?.pitch, pitchTarget: st.pitch, bank: f.vis?.bank,
            gs: st.gs, vs: st.vs, turn: st.turnRate, seg: st.seg, phase: st.phase, pushback: st.pushback || undefined, snap: st.snap,
        },
        events: f.events.length ? f.events : undefined,
        sys: f.sys ?? null,
        sim: info && {
            planeAlt: info.planeAlt, groundAlt: info.groundAlt, simOnGround: info.simOnGround,
            gearOffset: info.gearOffset ?? null, cg: info.cg, takenOver: info.takenOver,
        },
    };
}

function saveMark(note) {
    marks++;
    const T = displayTime();
    const list = [...flights.values()].filter(f => (dry ? f.last : f.objectId !== undefined));
    diag.write('marks', {
        mark: marks, note: note.trim() || null, T, user: center(), qnh: qnh.value,
        flights: list.map(f => ({ ...snapshot(f, f.last), positions: f.pos.map(p => ({ ...p, route: undefined, routeFrom: undefined, snap: p.snap ? { ...p.snap } : undefined })) })),
    });
    for (const name of ['positions', 'sim', 'flights', 'anomalies', 'procedures']) diag.write(name, { ev: 'MARK', mark: marks, note: note.trim() || null });
    log.info(`Mark #${marks} saved (${list.length} aircraft) - describe what you saw when you send the log`);
    return marks;
}

function setupMarks() {
    if (!process.stdin.isTTY) return;
    const rl = readline.createInterface({ input: process.stdin });
    rl.on('line', note => {
        // "w" ("ц" on the Russian layout) reopens the window, anything else is a mark
        if (/^\s*[wWцЦ]\s*$/.test(note)) openWindow(cfg.ui?.window === 'browser' ? 'browser' : 'app');
        else saveMark(note);
    });
}

// ---------------------------------------------------------------- normal mode

function runSim() {
    sim = new Sim(cfg);
    sim.exTitles = models.exTitles;
    // MSFS 2024 lists its own aircraft: usable as traffic models after the installed traffic packages
    sim.on('liveries', list => {
        try {
            fs.mkdirSync(path.join(ROOT, 'cache'), { recursive: true });
            fs.writeFileSync(path.join(ROOT, 'cache', 'msfs-liveries.json'), JSON.stringify(list, null, 1));
        } catch {
            // only for reference
        }
        const n = models.addSimLiveries(list);
        for (const f of flights.values()) if (!f.model) delete f.noModelSig; // match again at once
        diag.write('sim', { ev: 'sim-models', liveries: n, types: [...new Set([...models.exTitles.values()].map(e => e.type))] });
    });
    airports.attach(sim);
    fleet = new Fleet(cfg);
    statics = new Statics(cfg, sim, models, fleet);
    regAirlines = new RegAirlines();
    models.setContext({
        regAirlines: reg => regAirlines.airlinesFor(reg),
        // airlines at the player's airport (statistics), else those flying around right now
        localAirlines: () => {
            const local = homeAirport ? fleet.mix(homeAirport.icao).airlines : null;
            if (local?.size) return local;
            const out = new Map();
            for (const f of flights.values()) if (f.airline) out.set(f.airline, (out.get(f.airline) ?? 0) + 1);
            return out;
        },
        airlineTypes: a => airlineTypes.typesOf(a),
        // precomputed per airline in fleet.mix() (cached): this is called for every candidate airline
        localTypes: a => (homeAirport ? fleet.mix(homeAirport.icao).byAirline.get(a) ?? null : null),
    });
    let createsThisTick = 0;
    let learnTicks = 0;
    const staticKey = k => (typeof k === 'string' && k.startsWith('static:') ? k.slice(7) : null);
    const vehicleKey = k => (typeof k === 'string' && k.startsWith('veh:') ? k.slice(4) : null);
    vehicles.sim = sim;

    sim.on('created', (hex, objectId) => {
        if (staticKey(hex)) return statics.onCreated(staticKey(hex), objectId);
        if (vehicleKey(hex)) return vehicles.onCreated(vehicleKey(hex), objectId);
        const f = flights.get(hex);
        if (!f || paused || userHidden.has(hex) || vehicles.kinds.has(hex)) {
            sim.remove(objectId);
            if (f) f.creating = false;
            if (f && vehicles.kinds.has(hex)) flights.delete(hex); // turned out to be a ground vehicle meanwhile
            return;
        }
        f.objectId = objectId;
        f.creating = false;
        f.vis = {};
        f.sys = null;
        f.prevFrame = null;
        f.createdAt = Date.now();
        log.info(`+ ${f.label.padEnd(8)} ${String(f.type ?? '?').padEnd(4)} ${f.model.title} (${f.model.how})`);
    });
    sim.on('createFailed', (hex, title, why) => {
        if (staticKey(hex)) {
            diag.write('anomalies', { kind: 'create-failed', hex, title, why });
            return statics.onFailed(staticKey(hex), title);
        }
        if (vehicleKey(hex)) {
            diag.write('anomalies', { kind: 'create-failed', hex, title, why });
            return vehicles.onFailed(vehicleKey(hex), title, why);
        }
        log.warn(`Could not create "${title}": ${why} - model blocked`);
        diag.write('anomalies', { kind: 'create-failed', hex, title, why });
        models.block(title);
        const f = flights.get(hex);
        if (f) {
            f.creating = false;
            f.model = null;
        }
    });
    // the gear of this object does not come down (sim.js verifyGear): the aircraft is created again at
    // once - a new object lowers it - instead of landing on its belly. At most twice per flight.
    sim.on('gearStuck', hex => {
        const f = flights.get(hex);
        if (!f || f.objectId === undefined || (f.gearRespawns ?? 0) >= 2) return;
        f.gearRespawns = (f.gearRespawns ?? 0) + 1;
        removeFlight(f, 'landing gear did not come down - creating it again');
        delete f.retryAt;
    });
    sim.on('objectLost', hex => {
        if (staticKey(hex)) return statics.onLost(staticKey(hex));
        if (vehicleKey(hex)) return vehicles.onLost(vehicleKey(hex));
        const f = flights.get(hex);
        if (f) {
            delete f.objectId;
            f.creating = false;
            f.retryAt = Date.now() + CREATE_RETRY_MS;
        }
    });
    sim.on('frame', rawDt => {
        const { T0, dt } = advanceFrameClock(rawDt);
        updateFrame(dt, T0);
        statics.frame();
        vehicles.frame(T0, dt);
    });

    setInterval(() => {
        createsThisTick = 0;
        if (!sim.connected || !sim.user) return;
        // this runs between sim frames: while it runs no positions are sent and the traffic
        // stands still, so slow steps are logged
        const t0 = performance.now();
        const ms = {};
        const step = (name, fn) => {
            const t = performance.now();
            fn();
            ms[name] = Math.round(performance.now() - t);
        };
        step('airports', () => airports.tick(sim.user));
        step('sources', () => pollSources(sim.user));
        step('manage', () => manage(() => createsThisTick++ < MAX_CREATES_PER_TICK));
        step('yield', () => yieldStands());
        step('vehicles', () => vehicles.tick(sim.user, displayTime(), paused));
        step('learn', () => {
            // liveries.liveUpdate off: the statistics are updated only every LEARN_EVERY_OFF_S
            if (!liveUpdate() && ++learnTicks % LEARN_EVERY_OFF_S) return;
            if (homeAirport) fleet.observe(homeAirport, [...flights.values()]);
            regAirlines.observe(flights.values());
            airlineTypes.observe(flights.values());
        });
        step('statics', () => {
            updateStaticAirport(sim.user);
            statics.tick(staticAirport, sim.user, [...flights.values()], paused);
        });
        step('log', () => {
            for (const f of flights.values()) if (f.objectId !== undefined) diag.write('flights', snapshot(f, f.last));
        });
        const total = performance.now() - t0;
        if (total > 100) diag.write('anomalies', { kind: 'slow-tick', ms: Math.round(total), steps: ms, procMs: Math.round(procSpentMs), procDeferred, parts: Object.fromEntries(Object.entries(mp).map(([k, v]) => [k, Math.round(v)])), flights: flights.size, note: 'traffic stands still while this runs' });
    }, 1000);

    setInterval(status, cfg.statusIntervalSec * 1000);

    let stopping = false;
    const shutdown = () => {
        if (stopping) process.exit(0);
        stopping = true;
        log.info('Removing injected aircraft...');
        sim.removeAll();
        diag.write('sim', { ev: 'shutdown' });
        fleet?.save();
        regAirlines?.save();
        hexInfo.save();
        airlineTypes.save();
        setTimeout(() => {
            sim.close();
            diag.close();
            process.exit(0);
        }, 500);
    };
    process.on('SIGINT', shutdown);
    process.on('SIGTERM', shutdown);
    process.on('SIGHUP', shutdown); // console window closed

    sim.connectLoop();
}

// ---------------------------------------------------------------- player's airport priority

const HOME_GROUND_M = 5000; // aircraft on the ground within this of the airport belong to it
const HOME_AIR_M = 12 * M_PER_NM; // arrivals/departures within this...
const HOME_AIR_FT = 5000; // ...and below this height above the airport
let homeAirport = null;

/** The airport the player is at (or just above), or null when en route. */
function findHomeAirport(user) {
    if (cfg.priorityAirport === false || !user || !Number.isFinite(user.lat)) return null;
    // en route (more than ~5000 ft above the ground) there is no "own" airport
    if (Number.isFinite(user.alt) && Number.isFinite(user.ground) && user.alt - user.ground > 5000) return null;
    let best = null;
    for (const a of airports.nearby(user.lat, user.lon, 8000)) {
        const d = distanceM(user.lat, user.lon, a.lat, a.lon);
        // prefer the sim's own data for the same airport, then the closer one
        if (!best || d < best.d - 500 || (Math.abs(d - best.d) <= 500 && a.source === 'msfs')) best = { a, d };
    }
    return best?.a ?? null;
}

/**
 * Priority tier: 0 = on the ground at the player's airport, 1 = arriving/departing there,
 * 2 = everything else. Candidates are ordered by tier, then by distance.
 */
function priorityOf(f, home) {
    if (!home) return 2;
    const act = f.active();
    const p = act[act.length - 1];
    const d = distanceM(home.lat, home.lon, p.lat, p.lon);
    const st = f.last;
    const onGround = st ? st.onGround : p.onGround;
    if (onGround && d <= HOME_GROUND_M) return 0;
    const alt = st?.alt ?? (p.alt ?? p.altGeom);
    if (!onGround && d <= HOME_AIR_M && alt !== null && alt !== undefined && alt - home.elevFt <= HOME_AIR_FT) return 1;
    return 2;
}

const KEEP_SHOWN_M = 400; // an aircraft already in the sim counts this much closer...
const KEEP_SHOWN_FRAC = 0.1; // ...or this share of its distance, whichever is more

/**
 * The `max` candidates to show: by tier, then by distance. Near the limit two aircraft at almost
 * the same distance used to swap places with every update, each swap removing one object and
 * creating another; an aircraft already shown (`isShown`) therefore keeps its place until a
 * newcomer is clearly closer. The tier is never crossed.
 */
function pickShown(cands, max, isShown) {
    const rank = f => (isShown(f) ? f.dist - Math.max(KEEP_SHOWN_M, f.dist * KEEP_SHOWN_FRAC) : f.dist);
    const keyed = cands.map(f => ({ f, prio: f.prio, d: rank(f) }));
    keyed.sort((a, b) => a.prio - b.prio || a.d - b.d);
    return new Set(keyed.slice(0, max).map(k => k.f));
}

function updateHome(user) {
    const h = findHomeAirport(user);
    if ((h?.icao ?? null) !== (homeAirport?.icao ?? null)) {
        log.info(h ? `Priority airport: ${h.icao}` : 'Priority airport: none (en route)');
        diag.write('sim', { ev: 'home-airport', icao: h?.icao ?? null, source: h?.source ?? null });
    }
    homeAirport = h;
}

// ---------------------------------------------------------------- parked aircraft airport

// The priority airport switches to the destination only a few km before touchdown - too late
// for the parked aircraft, which are placed two per second. So during the approach they are
// placed at the destination already: an airport with MSFS parking data that is roughly ahead
// of the player, while the player is descending (or already low).
const STATIC_AHEAD_DEG = 60; // destination within this of the player's heading...
const STATIC_KEEP_DEG = 110; // ...and once chosen kept until it falls behind (no flipping)
const STATIC_MAX_AGL_FT = 15000;
const STATIC_LOW_AGL_FT = 4000; // below this no descent is needed (pattern, low level)
const STATIC_DESCENT_FPM = -300;
const STATIC_CLOSE_M = 10000; // this close the direction does not matter (circling, pattern)
let staticAirport = null;
let userVs = null; // { alt, t, fpm } of the player, smoothed

/** Airport whose stands are filled: the priority airport, or the destination during the approach. */
function updateStaticAirport(user) {
    const pick = findStaticAirport(user);
    if ((pick?.icao ?? null) !== (staticAirport?.icao ?? null) && pick && pick !== homeAirport) {
        log.info(`Parked aircraft: approaching ${pick.icao}`);
        diag.write('statics', { ev: 'destination', icao: pick.icao });
    }
    staticAirport = pick;
}

function findStaticAirport(user) {
    const now = Date.now();
    if (Number.isFinite(user?.alt)) {
        if (userVs && now > userVs.t) {
            const fpm = ((user.alt - userVs.alt) / (now - userVs.t)) * 60000;
            userVs = { alt: user.alt, t: now, fpm: userVs.fpm * 0.7 + fpm * 0.3 };
        } else userVs ??= { alt: user.alt, t: now, fpm: 0 };
    }
    if (homeAirport || !user || !Number.isFinite(user.lat)) return homeAirport;
    const o = cfg.static ?? {};
    // airport data is loaded only within the display radius
    const rangeM = Math.min(o.approachNm ?? 40, cfg.displayRadiusNm + 5) * M_PER_NM;
    const agl = Number.isFinite(user.alt) && Number.isFinite(user.ground) ? user.alt - user.ground : null;
    const frame = new LocalFrame(user.lat, user.lon);
    const check = (a, maxDeg) => {
        if (!a?.graph || a.source !== 'msfs') return null;
        const d = distanceM(user.lat, user.lon, a.lat, a.lon);
        if (d > rangeM) return null;
        const off = Math.abs(angleDiff(user.heading, vecHeading(...frame.toXY(a.lat, a.lon))));
        if (d > STATIC_CLOSE_M && off > maxDeg) return null;
        return { a, d, off };
    };
    // destination set by the user: used whenever it is in range
    const dest = String(o.destination ?? '').trim().toUpperCase();
    if (dest) return check(airports.loaded.get(dest), 180)?.a ?? null;
    // the one already chosen stays while it is ahead (level-offs during the approach included)
    if (staticAirport && staticAirport !== homeAirport && check(staticAirport, STATIC_KEEP_DEG)) return staticAirport;
    if (user.onGround || agl === null || agl > STATIC_MAX_AGL_FT) return null;
    // descending towards it; low and close also counts (pattern work) - but not the climb-out
    const descending = (userVs?.fpm ?? 0) < STATIC_DESCENT_FPM;
    const low = agl < STATIC_LOW_AGL_FT;
    if (!descending && !low) return null;
    let best = null;
    for (const a of airports.loaded.values()) {
        const c = check(a, STATIC_AHEAD_DEG);
        if (c && !descending && c.d > STATIC_CLOSE_M) continue;
        // closest, airports straight ahead preferred over ones to the side
        if (c && (!best || c.d * (1 + c.off / 90) < best.d * (1 + best.off / 90))) best = c;
    }
    return best?.a ?? null;
}

/** Once a second: decide which flights are shown, create and remove objects. */
// per-section time of the last manage() pass (ms), reported with slow ticks
const mp = {};
const lap = (k, t) => { mp[k] = (mp[k] ?? 0) + performance.now() - t; };

function manage(mayCreate) {
    for (const k of Object.keys(mp)) delete mp[k];
    procSpentMs = 0;
    procDeferred = 0;
    const T0 = displayTime();
    const user = sim.user;
    const radiusM = cfg.displayRadiusNm * M_PER_NM;
    const candidates = [];
    let t0 = performance.now();
    updateHome(user);
    lap('home', t0);

    for (const [hex, f] of flights) {
        t0 = performance.now();
        const T = flightTime(f, T0); // own playback time (later while waiting in a queue)
        f.prune(T);
        lap('prune', t0);
        const shown = f.objectId !== undefined;
        if (f.isStale(T) || f.isGhost(T0)) {
            if (shown) removeFlight(f, f.isStale(T) ? 'no data' : 'no data (held in a queue)');
            if (!f.creating) flights.delete(hex);
            continue;
        }
        if (!f.canShow(T)) continue;
        const act = f.active();
        const p = act[act.length - 1];
        f.dist = distanceM(user.lat, user.lon, p.lat, p.lon);
        runProcedures(f, T);
        // forced landing complete: stopped after taxiing off the runway and held there
        if (f.forcedLandingDone(T)) {
            if (shown) removeFlight(f, 'forced landing: stopped after taxi');
            if (!f.creating) flights.delete(hex);
            continue;
        }
        t0 = performance.now();
        if (!shown) f.last = f.stateAt(T, envFor(f, null)) ?? f.last; // for the map
        lap('stateAt', t0);
        t0 = performance.now();
        f.prio = priorityOf(f, homeAirport);
        // standing on a parking spot the user released: hide it
        const released = f.last?.onGround && f.last.gs < 3 ? statics?.reservedAt(f.last.lat, f.last.lon, airports.loaded) : null;
        lap('prio', t0);
        if (released) {
            if (shown) removeFlight(f, `parking ${released.label} released by user`);
            continue;
        }
        if (userHidden.has(hex)) {
            if (shown) removeFlight(f, 'hidden by user');
            continue;
        }
        // gave way to other traffic (yieldStands): back only with new data
        if (f.yieldedAt !== undefined) {
            if (f.lastT <= f.yieldedAt) continue;
            delete f.yieldedAt;
        }
        // model chosen while the type was unknown: match again once a source reports it
        // (liveries.liveUpdate off: the first model stays - less work, no respawns)
        if (liveUpdate() && f.model?.guessed && f.type) {
            const m = models.match(f);
            if (m && m.title !== f.model.title) {
                diag.write('sim', { ev: 'rematch', key: f.hex, cs: f.label, type: f.type, reg: f.reg, from: f.model.title, title: m.title, how: m.how });
                if (shown) removeFlight(f, `model ${m.title} (type ${f.type} now known)`);
                f.model = m;
                if (shown) continue;
            } else if (m) f.model = m;
        }
        const limit = shown ? radiusM * 1.1 : radiusM; // hysteresis at the edge
        if (f.dist <= limit || f.prio < 2) candidates.push(f);
        else if (shown) removeFlight(f, 'out of range');
    }
    if (paused) return;

    t0 = performance.now();
    // the player's airport first (ground, then arrivals/departures), then by distance
    // (also the creation order below: mayCreate() lets only a few through per tick)
    candidates.sort((a, b) => a.prio - b.prio || a.dist - b.dist);
    const wanted = pickShown(candidates, cfg.maxAircraft, f => f.objectId !== undefined);
    for (const f of candidates) {
        const shown = f.objectId !== undefined;
        if (!wanted.has(f)) {
            if (shown) removeFlight(f, 'over limit');
            continue;
        }
        if (shown || f.creating || (f.retryAt && Date.now() < f.retryAt)) continue;
        if (!f.model) {
            // nothing fits (helicopter without a model...): matching is costly, so try again only
            // when the type/airline changes or after a while
            // (liveries.liveUpdate off: only every NO_MODEL_RETRY_OFF_MS, whatever changed)
            const sig = liveUpdate() ? `${f.type}|${f.airline}|${f.category}` : '';
            if (f.noModelSig === sig && Date.now() < f.noModelUntil) continue;
            f.model = models.match(f);
            if (!f.model) {
                f.noModelSig = sig;
                f.noModelUntil = Date.now() + (liveUpdate() ? 30000 : NO_MODEL_RETRY_OFF_MS);
                if (!f.noModelLogged) diag.write('anomalies', { kind: 'no-model', hex: f.hex, cs: f.label, type: f.type, cat: f.category });
                f.noModelLogged = true;
                continue;
            }
            diag.write('sim', { ev: 'match', key: f.hex, cs: f.label, type: f.type, airline: f.airline, reg: f.reg, title: f.model.title, how: f.model.how });
        }
        const st = f.last;
        if (!st || !mayCreate()) continue;
        f.creating = true;
        f.tail = tailFor(f);
        sim.create(f.hex, f.model.title, f.tail, st);
    }
    lap('create', t0);
}

/**
 * Once a second: a shown aircraft standing on the ground without fresh data is removed when
 * live traffic comes to its place - another aircraft's newer received position is on top of
 * it, or another aircraft has been waiting behind it for YIELD_WAIT_S.
 */
function yieldStands() {
    const now = nowSec();
    const perfNow = performance.now() / 1000; // separation's clock (waitSince)
    const all = [...flights.values()];
    for (const o of all) {
        const st = o.last;
        if (o.objectId === undefined || !st?.onGround || st.gs > 1 || now - o.lastT < YIELD_DATA_AGE_S) continue;
        let why = null;
        for (const f of all) {
            if (f === o) continue;
            const s = f.sep;
            if (f.objectId !== undefined && s?.waitKey === o.hex && perfNow - s.waitSince > YIELD_WAIT_S) {
                why = `${f.label} waited behind it ${Math.round(perfNow - s.waitSince)} s`;
                break;
            }
            const act = f.active();
            const p = act[act.length - 1];
            if (!p?.onGround || p.t <= o.lastT) continue;
            const reach = (separation.sizeOf(o).len + separation.sizeOf(f).len) / 4;
            if (distanceM(p.lat, p.lon, st.lat, st.lon) < reach) {
                why = `${f.label} is now at its place`;
                break;
            }
        }
        if (!why) continue;
        o.yieldedAt = o.lastT;
        diag.write('separation', { ev: 'yield', hex: o.hex, cs: o.label, dataAge: Math.round(now - o.lastT), why });
        removeFlight(o, `gave way: ${why}`);
    }
}

function removeFlight(f, why) {
    log.info(`- ${f.label.padEnd(8)} ${why}`);
    diag.write('sim', { ev: 'decision-remove', key: f.hex, cs: f.label, why, dataAge: nowSec() - f.lastT, dist: f.dist ?? null });
    sim.remove(f.objectId);
    delete f.objectId;
}

function removeAll(why) {
    for (const f of flights.values()) if (f.objectId !== undefined) removeFlight(f, why);
}

/**
 * Display time for the per-frame updates. The Frame events reach us with a few ms of jitter, and
 * sampling the interpolated position at those uneven moments turns it into position jitter
 * (10 ms = 10 cm when taxiing, 2.5 m at 250 m/s) - seen as small jerks. So time advances by a
 * smoothed frame step and is only slowly pulled towards the wall clock.
 */
let frameClock = null;
let frameStep = 1 / 60;
function advanceFrameClock(rawDt) {
    const real = displayTime();
    if (frameClock === null || rawDt <= 0 || rawDt >= 0.5 || Math.abs(real - frameClock) > 1) {
        // first frame, pause/loading gap or a clock step: start over
        if (rawDt > 0 && rawDt < 0.5) frameStep = rawDt;
        const dt = frameClock === null ? rawDt : real - frameClock;
        frameClock = real;
        return { T0: real, dt: Math.min(Math.max(dt, 0), 0.5) };
    }
    frameStep += (rawDt - frameStep) * 0.1;
    const before = frameClock;
    frameClock += frameStep;
    frameClock += (real - frameClock) * Math.min(1, 0.5 * rawDt); // lock to the wall clock within ~2 s
    return { T0: frameClock, dt: frameClock - before };
}

/** Every frame: push interpolated positions of all objects we manage. */
function updateFrame(dt, T0 = displayTime()) {
    const shown = [...flights.values()].filter(f => f.objectId !== undefined);
    separation.frame(shown, T0, dt, sim.user, f => envFor(f, sim.groundFt(f.objectId)));
    for (const f of shown) {
        const T = flightTime(f, T0);
        const st = f.stateAt(T, envFor(f, sim.groundFt(f.objectId)));
        if (!st) continue;
        separation.apply(f, st);
        // Aircraft on the ground: wait until the sim reported where the ground is.
        if (st.alt === null) {
            if (Date.now() - f.createdAt > 10000 && !f.groundWaitLogged) {
                f.groundWaitLogged = true;
                diag.write('anomalies', { kind: 'ground-unknown', hex: f.hex, cs: f.label, objectId: f.objectId, note: 'no GROUND ALTITUDE from sim after 10 s' });
            }
            continue;
        }
        sim.takeOver(f.objectId);
        const tail = tailFor(f);
        if (tail !== f.tail) {
            f.tail = tail;
            sim.setTail(f.objectId, tail);
        }
        // on the ground the model rests at its static pitch (most slightly nose-down), not level
        if (st.onGround) st.pitch += models.staticPitch(f.model?.title);
        const raw = smoothPosition(f.vis, st, dt);
        if (raw) anomaly(f, 'jump-smoothed', { ...raw, seg: st.seg, note: 'discontinuity in interpolated track, smoothed out' });
        const vis = smoothAttitude(f.vis, st, dt);
        sim.setPosition(f.objectId, st.lat, st.lon, st.alt, vis.pitch, vis.bank, vis.heading, st.pushback ? 0 : st.onGround ? (cfg.groundRollVelocityKt > 0 && st.gs >= cfg.groundRollVelocityKt ? st.gs : 0) : st.curveGs ?? st.gs);
        f.sys = systemsFor(st, f.sys, { toTouchdown: f.touchdownIn(T) });
        sim.setSystems(f.objectId, f.sys);
        sim.setEngineN1(f.objectId, engineN1(st, f.sys), engineCount(f.model?.title));
        checkFrame(f, st, vis);
        f.last = st;
    }
}

const FOUR_ENGINE_TITLE = /A340|A380|A124|B?747|B74\d|B748|IL-?96|A345|A346|A343|A342/i;
function engineCount(title) {
    return FOUR_ENGINE_TITLE.test(title ?? '') ? 4 : 2;
}

/**
 * Engine N1 (percent) for a frozen aircraft, from what it is doing. The sim leaves its engines at idle, so
 * a sound plugin reading N1 (tebs Traffic Audio) heard no take-off. Typical airliner values, not real data.
 */
function engineN1(st, sys) {
    const gs = st.gs ?? 0;
    if (st.onGround) {
        if (st.pushback || gs < 3) return 22;
        if (sys.arrived === true) { // landing roll: reverse thrust at first, idle when slow
            if (gs > 80) return 55;
            return gs > 40 ? 40 : 24;
        }
        if (gs > 40 || st.phase === 'takeoff roll') return Math.min(93, 70 + (gs - 40) * 0.4);
        return gs > 15 ? 32 : 28;
    }
    const agl = st.agl ?? 99999;
    if (sys.mode === 'arr') return agl < 1500 ? 52 : 45;
    return agl < 1500 ? 92 : agl < 10000 ? 88 : 84;
}

function status() {
    const shown = [...flights.values()].filter(f => f.objectId !== undefined).length;
    const src = sources.map(s => `${s.name}:${s.suspended ? 'off' : s.lastCount}${s.errors ? `! (${s.lastError})` : ''}`).join(' ');
    const line = `${sim?.connected ? 'connected' : 'waiting for sim'}${paused ? ' (paused)' : ''} | tracked ${flights.size} | shown ${shown}${vehicles.shownCount ? ` + ${vehicles.shownCount} vehicles` : ''} | fps ${((sim?.frames ?? 0) / cfg.statusIntervalSec).toFixed(0)} | QNH ${qnh.value?.toFixed(0) ?? '?'} ${qnh.station ?? ''} | ${src}`;
    if (sim) sim.frames = 0;
    log.info(`Status: ${line}`);
    diag.write('sim', { ev: 'status', connected: !!sim?.connected, paused, tracked: flights.size, shown, qnh: qnh.value, airports: airports.summary(), sources: sources.map(s => s.info()) });
}

// ---------------------------------------------------------------- dry-run mode

function runDry() {
    log.info(`Dry run around ${dryCenter.lat}/${dryCenter.lon}, delay ${cfg.bufferDelaySec}s - log folder: ${diag.dir}`);
    setInterval(() => {
        pollSources(dryCenter);
        procSpentMs = 0; // dry run: the procedures time slice is per pass
        const T0 = displayTime();
        updateHome(dryCenter);
        const cands = [];
        for (const f of flights.values()) {
            const T = flightTime(f, T0);
            f.prune(T);
            if (f.canShow(T)) {
                runProcedures(f, T);
                if (f.forcedLandingDone(T)) {
                    log.info(`- ${f.label.padEnd(8)} forced landing: stopped after taxi`);
                    flights.delete(f.hex);
                    continue;
                }
                if (userHidden.has(f.hex)) continue;
                f.prio = priorityOf(f, homeAirport);
                if ((f.dist ?? Infinity) <= cfg.displayRadiusNm * M_PER_NM || f.prio < 2) cands.push(f);
            } else if (f.isStale(T)) flights.delete(f.hex);
        }
        // same selection as in the sim: player's airport first, then distance, up to maxAircraft
        const wanted = pickShown(cands, cfg.maxAircraft, f => f.dryShown);
        for (const f of flights.values()) f.dryShown = wanted.has(f);
    }, 1000);
    let frames = 0;
    let lastFrameAt = performance.now();
    // simulated 30 fps frame loop, same checks as in the sim (with the real frame time)
    setInterval(() => {
        const T0 = displayTime();
        const now = performance.now();
        const dt = Math.min((now - lastFrameAt) / 1000, 0.5);
        lastFrameAt = now;
        const groundOf = f => {
            const act = f.active();
            const p = act[act.length - 1];
            return dryGround(p.lat, p.lon);
        };
        // no player in a dry run: separation between the traffic aircraft only
        separation.frame([...flights.values()].filter(f => f.dryShown && f.last && f.canShow(flightTime(f, T0))), T0, dt, null, f => envFor(f, groundOf(f)));
        for (const f of flights.values()) {
            const T = flightTime(f, T0);
            if (!f.canShow(T)) continue;
            const act = f.active();
            const p = act[act.length - 1];
            f.dist = distanceM(dryCenter.lat, dryCenter.lon, p.lat, p.lon);
            const st = f.stateAt(T, envFor(f, groundOf(f)));
            if (!st) continue;
            separation.apply(f, st);
            f.vis ??= {};
            const raw = smoothPosition(f.vis, st, dt);
            if (raw) anomaly(f, 'jump-smoothed', { ...raw, seg: st.seg, note: 'discontinuity in interpolated track, smoothed out' });
            smoothAttitude(f.vis, st, dt);
            f.sys = systemsFor(st, f.sys, { toTouchdown: f.touchdownIn(T) });
            checkFrame(f, st, f.vis);
            f.last = st;
        }
        frames++;
    }, 33);
    setInterval(() => {
        for (const f of flights.values()) if (f.last) diag.write('flights', snapshot(f, f.last));
    }, 1000);
    setInterval(() => {
        const T0 = displayTime();
        const showable = [...flights.values()].filter(f => f.canShow(flightTime(f, T0)) && f.last);
        const anomalies = {};
        for (const f of flights.values()) for (const [k, n] of Object.entries(f.anomalies ?? {})) anomalies[k] = (anomalies[k] ?? 0) + n;
        log.info(`tracked ${flights.size}, showable ${showable.length}, frames ${frames}, QNH ${qnh.value ?? '?'}, anomalies ${JSON.stringify(anomalies)}`);
    }, 10000);
}

// ---------------------------------------------------------------- UI

function parkingState() {
    const p = statics.toJSON();
    for (const s of p.statics) s.icon = markerClass(doc8643, s.type, null);
    return p;
}

function uiState() {
    const T0 = displayTime();
    const list = [];
    for (const f of flights.values()) {
        const st = f.last;
        if (!st || !f.canShow(flightTime(f, T0))) continue;
        list.push({
            hex: f.hex, cs: f.label, type: f.type, reg: f.reg, model: f.model?.title ?? null, how: f.model?.how ?? null,
            icon: markerClass(doc8643, f.type, f.category),
            shown: dry ? !!f.dryShown : f.objectId !== undefined, prio: f.prio ?? 2, hidden: userHidden.has(f.hex),
            lat: st.lat, lon: st.lon, alt: Math.round(st.alt ?? 0), agl: st.agl === null ? null : Math.round(st.agl),
            gs: Math.round(st.gs), vs: Math.round(st.vs), hdg: Math.round(f.vis?.heading ?? st.heading ?? 0),
            phase: st.phase, gnd: st.onGround, dist: f.dist ?? null, dataAge: Math.round(nowSec() - f.lastT),
            snap: st.snap, sep: separation.info(f), events: f.events.map(e => ({ kind: e.kind, runway: e.runway, forced: !!e.forced, trigger: e.trigger ?? null, taxi: e.taxi ?? null })),
        });
    }
    return {
        app: { version: VERSION, mode: dry ? 'dry' : 'live', paused, uptime: Math.round((Date.now() - startedAt) / 1000), logDir: diag.dir },
        sim: { connected: dry ? null : !!sim?.connected, info: diag.sessionInfo?.sim ?? null },
        user: center(),
        models: modelsInfo(),
        runwayProtect: separation.runway.info(),
        qnh: { value: qnh.value, station: qnh.station },
        sources: sources.map(s => s.info()),
        counts: { tracked: flights.size, visible: list.length, shown: list.filter(x => x.shown).length },
        home: homeAirport ? { icao: homeAirport.icao, lat: homeAirport.lat, lon: homeAirport.lon } : null,
        buffering: bufferingInfo(),
        parking: statics ? parkingState() : null,
        displayRadiusNm: cfg.displayRadiusNm,
        airports: (center() ? airports.nearby(center().lat, center().lon, (cfg.displayRadiusNm + 5) * M_PER_NM) : [...airports.loaded.values()])
            .map(a => ({ icao: a.icao, source: a.source, lat: a.lat, lon: a.lon, runways: a.runways.length, taxi: a.graph?.edges.length ?? 0 })),
        flights: list,
        control: {
            hidden: [...userHidden].map(hex => {
                const f = flights.get(hex);
                return { hex, cs: f?.label ?? hex.toUpperCase(), type: f?.type ?? null, tracked: !!f };
            }),
            deleted: [...userDeleted].map(([hex, d]) => ({ hex, ...d })),
        },
    };
}

/** Hide / show / delete / restore one aircraft from the window. */
function flightAction({ hex, action }) {
    hex = String(hex ?? '').toLowerCase();
    if (!/^[0-9a-f~]{6,7}$/.test(hex)) return { error: 'bad hex' };
    const f = flights.get(hex);
    const label = f?.label ?? userDeleted.get(hex)?.cs ?? hex.toUpperCase();
    const inSim = () => !dry && f && f.objectId !== undefined;
    switch (action) {
        case 'hide':
            userHidden.add(hex);
            if (inSim()) removeFlight(f, 'hidden by user');
            if (f) f.dryShown = false;
            break;
        case 'show':
            userHidden.delete(hex);
            break;
        case 'delete':
            userDeleted.set(hex, { cs: label, type: f?.type ?? null, reg: f?.reg ?? null, at: Date.now() });
            userHidden.delete(hex);
            if (inSim()) removeFlight(f, 'deleted by user');
            // while it is still being created the 'created' handler removes it (flight unknown)
            flights.delete(hex);
            break;
        case 'restore':
            userDeleted.delete(hex);
            break;
        default:
            return { error: 'unknown action' };
    }
    log.info(`User: ${action} ${label}`);
    diag.write('sim', { ev: 'user-action', action, key: hex, cs: label });
    return { ok: true, hex, action, cs: label };
}

/**
 * Aircraft that have data but are not displayable yet because the display runs
 * bufferDelaySec behind real time: how many, and when the first/last become visible.
 */
function bufferingInfo() {
    const T = displayTime();
    let waiting = 0;
    let next = Infinity;
    let last = 0;
    for (const f of flights.values()) {
        const act = f.active();
        if (!act.length || act[0].t <= T) continue;
        waiting++;
        next = Math.min(next, act[0].t - T);
        last = Math.max(last, act[0].t - T);
    }
    const uptime = (Date.now() - startedAt) / 1000;
    return {
        waiting,
        nextInSec: waiting ? Math.ceil(next) : null,
        lastInSec: waiting ? Math.ceil(last) : null,
        delaySec: cfg.bufferDelaySec,
        // no data received yet at all (first seconds / sources down)
        noData: flights.size === 0,
        fetchRadiusNm: cfg.fetchRadiusNm,
        startup: uptime < cfg.bufferDelaySec + 5,
    };
}

/**
 * Models again after the Community folder or the model sets changed in the window. Aircraft in
 * the sim keep their model; the others are matched again.
 */
function reloadModels() {
    if (!models) return { error: 'no models in dry run' };
    const ok = models.load();
    let replaced = 0;
    for (const f of flights.values()) {
        if (f.objectId !== undefined) {
            // shown: created again when its model is gone (its set switched off) or when its own
            // airline's livery is there now instead of a stand-in
            const cur = f.model ? models.byTitle.get(f.model.title.toLowerCase()) : null;
            const m = models.match(f);
            const ownNow = m && f.airline && models.byTitle.get(m.title.toLowerCase())?.airline === f.airline && cur?.airline !== f.airline;
            if (m && m.title !== f.model?.title && (!cur || ownNow)) {
                removeFlight(f, `model ${m.title} (models reloaded)`);
                f.model = m;
                replaced++;
            }
            continue;
        }
        f.model = null;
        delete f.noModelSig;
    }
    if (replaced) log.info(`Models reloaded: ${replaced} aircraft get another model`);
    diag.session({ models: models.summary() });
    diag.write('sim', { ev: 'models-reloaded', ok, community: models.community, error: models.error, packages: models.packages });
    return { ok, ...modelsInfo() };
}

function modelsInfo() {
    if (!models) return null;
    return { community: models.community, auto: !!models.communityAuto, error: models.error, packages: models.packages };
}

function airportGeometry(icao) {
    const a = airports.loaded.get(icao) ?? airports.fallback.get(icao);
    return a ? a.toJSON() : null;
}

// ---------------------------------------------------------------- start

process.on('uncaughtException', e => {
    log.error('Uncaught exception:', e);
    diag.write('anomalies', { kind: 'crash', message: e.message, stack: e.stack });
});
process.on('unhandledRejection', e => {
    log.error('Unhandled rejection:', e);
    diag.write('anomalies', { kind: 'crash', message: String(e?.message ?? e), stack: e?.stack ?? null });
});

try {
    log.info(`LiveTraffic MSFS ${VERSION} starting - diagnostic log: ${diag.dir}`);
    sources = await makeSources();
    log.info(`Sources: ${sources.map(s => s.name).join(', ')}`);
    diag.session({ sources: sources.map(s => s.name) });
    await airports.init();
    setupMarks();
    if (cfg.ui?.enabled !== false) {
        startWeb({
            cfg, defaults, version: VERSION, state: uiState, airportGeometry, mark: saveMark, reloadModels,
            removeAll: () => {
                if (!dry) removeAll('removed from the window');
            },
            flightAction,
            reserveParking: ({ icao, idx, reserved, label }) => {
                if (!statics) return { error: 'parking needs MSFS' };
                return { key: statics.reserve(String(icao), Number(idx), !!reserved, label) };
            },
            reserveMine: () => {
                const u = sim?.user;
                const ap = homeAirport?.graph ? homeAirport : null;
                if (!statics || !u || !ap) return { error: 'no parking data here' };
                const [x, y] = ap.frame.toXY(u.lat, u.lon);
                const pk = ap.graph.nearestParking(x, y, 80);
                if (!pk) return { error: 'no parking spot within 80 m of your aircraft' };
                statics.reserve(ap.icao, pk.node, true, pk.label);
                return { icao: ap.icao, idx: pk.node, label: pk.label };
            },
            setPaused: p => {
                paused = p;
                log.info(p ? 'Injection paused - all aircraft removed' : 'Injection resumed');
                if (p && !dry) removeAll('paused');
            },
        });
    }
    if (dry) runDry();
    else {
        try {
            const moved = adoptAutostart(VERSION);
            if (moved.length) log.info(`Start with the simulator: now starts this copy (${moved.join(', ')}) - it pointed to an older one`);
        } catch (e) {
            log.warn(`Start with the simulator: ${e.message}`);
        }
        models = new ModelMatcher(cfg);
        models.load(); // without models the program still runs: the window asks for the Community folder
        diag.session({ models: models.summary() });
        log.info('Press Enter at any moment to save a snapshot mark into the log. Ctrl+C to quit.');
        runSim();
    }
} catch (e) {
    log.error(e.message);
    diag.write('anomalies', { kind: 'fatal', message: e.message, stack: e.stack });
    process.exitCode = 1;
}
