// SimConnect layer: connection, user position, creating/removing AI objects,
// and pushing positions every frame to objects that have been taken over from the AI.
import { EventEmitter } from 'node:events';
import {
    open, Protocol, SimConnectDataType, SimConnectPeriod, SimConnectConstants,
    RawBuffer, InitPosition, EventFlag, SimObjectType,
} from 'node-simconnect';
import { log } from './log.js';
import { diag } from './diag.js';

const DEF = { USER: 1, POS: 2, OBJINFO: 3, GEAR: 4, VEL: 5, GEARPOS: 6, DIAG: 7, N1_1: 8, N1_2: 9, N1_3: 10, N1_4: 11, ATCID: 12 };
const TAIL_MAX = 12; // what AICreateNonATCAircraft takes as the tail number
// A frozen AI aircraft keeps its engines at idle (the sim does not fly it), so sound plugins reading
// TURB ENG N1 (tebs Traffic Audio) hear an idling aircraft on the take-off roll. N1 is written directly.
const N1_EVERY_MS = 1000;
const N1_MIN_STEP = 1.5;
const REQ = { USER: 1, LIVERIES: 2 };
const SUNRISE_OPEN_TIMEOUT_MS = 8000;
const USER_EVERY_FRAMES = 5; // the player's data every 6th frame
const EV = {
    FRAME: 1, OBJ_REMOVED: 2, SIM_START: 3, SIM_STOP: 4,
    FREEZE_LATLON: 10, FREEZE_ALT: 11, FREEZE_ATT: 12, ENGINE_START: 13, ENGINE_STOP: 14,
    GEAR: 20, FLAPS: 21, LANDING: 22, STROBE: 23, BEACON: 24, NAV: 25, TAXI: 26,
    LOGO: 27, WING: 28, CABIN: 29, RECOGNITION: 30, PANEL: 31, GEAR_DOWN: 32, GEAR_UP: 33, SPOILERS: 34,
};
const CLIENT_EVENTS = {
    [EV.FREEZE_LATLON]: 'FREEZE_LATITUDE_LONGITUDE_SET',
    [EV.FREEZE_ALT]: 'FREEZE_ALTITUDE_SET',
    [EV.FREEZE_ATT]: 'FREEZE_ATTITUDE_SET',
    [EV.ENGINE_START]: 'ENGINE_AUTO_START',
    [EV.ENGINE_STOP]: 'ENGINE_AUTO_SHUTDOWN',
    [EV.GEAR]: 'GEAR_SET',
    [EV.GEAR_DOWN]: 'GEAR_DOWN',
    [EV.GEAR_UP]: 'GEAR_UP',
    [EV.FLAPS]: 'FLAPS_SET',
    [EV.SPOILERS]: 'SPOILERS_SET',
    [EV.LANDING]: 'LANDING_LIGHTS_SET',
    [EV.STROBE]: 'STROBES_SET',
    [EV.BEACON]: 'BEACON_LIGHTS_SET',
    [EV.NAV]: 'NAV_LIGHTS_SET',
    [EV.TAXI]: 'TAXI_LIGHTS_SET',
    [EV.LOGO]: 'LOGO_LIGHTS_SET',
    [EV.WING]: 'WING_LIGHTS_SET',
    [EV.CABIN]: 'CABIN_LIGHTS_SET',
    [EV.RECOGNITION]: 'RECOGNITION_LIGHTS_SET',
    [EV.PANEL]: 'PANEL_LIGHTS_SET',
};
const SYSTEM_EVENTS = [
    ['gear', EV.GEAR, v => (v ? 1 : 0)],
    ['flaps', EV.FLAPS, v => Math.round(v * 16383)],
    ['spoilers', EV.SPOILERS, v => Math.round((v ?? 0) * 16383)],
    ['landing', EV.LANDING, v => (v ? 1 : 0)],
    ['strobe', EV.STROBE, v => (v ? 1 : 0)],
    ['beacon', EV.BEACON, v => (v ? 1 : 0)],
    ['nav', EV.NAV, v => (v ? 1 : 0)],
    ['taxi', EV.TAXI, v => (v ? 1 : 0)],
    // only sent when set (parked aircraft: cold & dark); live traffic keeps the model's default
    ['logo', EV.LOGO, v => (v ? 1 : 0)],
    ['wing', EV.WING, v => (v ? 1 : 0)],
    ['cabin', EV.CABIN, v => (v ? 1 : 0)],
    ['recognition', EV.RECOGNITION, v => (v ? 1 : 0)],
    ['panel', EV.PANEL, v => (v ? 1 : 0)],
];
const OPTIONAL_SYSTEMS = new Set(['spoilers', 'logo', 'wing', 'cabin', 'recognition', 'panel']);
const PRIORITY_HIGHEST = 1;
// GEAR_SET is sent once and the sim sometimes ignores it (gear stays up: belly on the runway, sparks
// and a huge cloud of smoke). The gear handle position reported by the sim is checked, and while it
// does not match the command is repeated - as the settable variable and as GEAR_SET/GEAR_DOWN/GEAR_UP.
// (GEAR TOTAL PCT EXTENDED is not usable for this: it stays ~0.01 for AI aircraft whatever the gear does.)
const GEAR_VERIFY_MS = 4000;
const GEAR_MAX_TRIES = 6;
const GEAR_STATE_LOG_MS = 12000; // log the reported gear state this long after a command (diagnostics)
// An airliner's gear takes ~10 s to extend. Not moving at all GEAR_STATE_LOG_MS after the command: its
// position is set directly and the handle cycled; still not down GEAR_STUCK_MS after the command:
// 'gearStuck' (main.js creates the aircraft again - a new object extends its gear at once).
const GEAR_STUCK_MS = 25000;
// The sim keeps the speed an aircraft was created with while it is frozen (we move it, not the sim).
// Created at 240-300 kt far out, aircraft of all model sets never lowered their gear later (the sim
// still saw them above the gear speed); created at 230 kt or less they did. So the airspeed given at
// creation is capped and the body velocity follows the displayed ground speed.
const CREATE_MAX_AIRSPEED_KT = 200;
const VELOCITY_EVERY_MS = 1000;
const FT_PER_S_PER_KT = 1.68781;
const MAX_TRACKED_SENDS = 2000;

/**
 * Events: 'connected', 'disconnected', 'user' (pos), 'frame' (dtSec),
 * 'created' (key, objectId), 'createFailed' (key, reason), 'objectLost' (key)
 */
export class Sim extends EventEmitter {
    constructor(cfg) {
        super();
        this.cfg = cfg;
        this.h = null;
        this.connected = false;
        this.user = null;
        this.nextReq = 10000;
        this.pendingCreate = new Map(); // requestId -> key
        this.objects = new Map(); // objectId -> { key, info, sys }
        this.sends = new Map(); // sendId -> { kind, key, objectId }
        this.diagReqs = new Map(); // requestId -> reason, for the one-off DEF.DIAG requests
        this.badDataReqs = new Set(); // requestIds whose data could not be read, logged once each
        this.lastFrame = 0;
        this.buf = new RawBuffer(64);
    }

    async connectLoop() {
        for (;;) {
            if (!this.connected) {
                try {
                    await this.connect();
                } catch (e) {
                    const why = e?.message || e?.code || String(e) || 'no SimConnect endpoint';
                    if (why !== this.lastConnectError) {
                        this.lastConnectError = why;
                        diag.write('sim', { ev: 'connect-failed', why, code: e?.code ?? null });
                    }
                    log.info(`Waiting for MSFS (${why}) - retry in 10 s`);
                }
            }
            await new Promise(r => setTimeout(r, 10000));
        }
    }

    /**
     * MSFS 2024 is spoken to in its own protocol (SunRise): only it lists the simulator's own aircraft and
     * creates them with a livery (_EX1). MSFS 2020 knows only KittyHawk; when SunRise fails and KittyHawk
     * works, KittyHawk is used from then on. simConnectProtocol: "kittyhawk" in config.json forces it.
     */
    async openSim() {
        if (this.cfg.simConnectProtocol !== 'kittyhawk' && !this.noSunRise) {
            let timer;
            const attempt = open('LiveTraffic MSFS', Protocol.SunRise);
            try {
                const r = await Promise.race([attempt, new Promise((_, rej) => { timer = setTimeout(() => rej(new Error('no answer to the SunRise protocol')), SUNRISE_OPEN_TIMEOUT_MS); })]);
                clearTimeout(timer);
                if (r.recvOpen.applicationVersionMajor >= 12) return { ...r, protocol: Protocol.SunRise };
                r.handle.close();
                this.noSunRise = true;
            } catch (e) {
                clearTimeout(timer);
                attempt.then(r => r.handle.close(), () => {}); // answered after the timeout
                const r = await open('LiveTraffic MSFS', Protocol.KittyHawk); // throws when no sim is running
                this.noSunRise = true;
                diag.write('sim', { ev: 'protocol', protocol: 'KittyHawk', why: `SunRise failed: ${e?.message ?? e}` });
                return { ...r, protocol: Protocol.KittyHawk };
            }
        }
        return { ...(await open('LiveTraffic MSFS', Protocol.KittyHawk)), protocol: Protocol.KittyHawk };
    }

    async connect() {
        const { recvOpen, handle, protocol } = await this.openSim();
        this.h = handle;
        this.protocol = protocol;
        this.connected = true;
        log.info(`Connected to ${recvOpen.applicationName} ${recvOpen.applicationVersionMajor}.${recvOpen.applicationVersionMinor}`);
        const simInfo = {
            name: recvOpen.applicationName,
            version: `${recvOpen.applicationVersionMajor}.${recvOpen.applicationVersionMinor}.${recvOpen.applicationBuildMajor}.${recvOpen.applicationBuildMinor}`,
            simConnect: `${recvOpen.simConnectVersionMajor}.${recvOpen.simConnectVersionMinor}.${recvOpen.simConnectBuildMajor}.${recvOpen.simConnectBuildMinor}`,
            protocol: protocol === Protocol.SunRise ? 'SunRise' : 'KittyHawk',
        };
        diag.session({ sim: simInfo });
        diag.write('sim', { ev: 'connected', ...simInfo });

        const add = (def, name, unit, type = SimConnectDataType.FLOAT64) => handle.addToDataDefinition(def, name, unit, type);
        add(DEF.USER, 'PLANE LATITUDE', 'degrees');
        add(DEF.USER, 'PLANE LONGITUDE', 'degrees');
        add(DEF.USER, 'PLANE ALTITUDE', 'feet');
        add(DEF.USER, 'SEA LEVEL PRESSURE', 'millibars');
        add(DEF.USER, 'GROUND ALTITUDE', 'feet');
        add(DEF.USER, 'PLANE HEADING DEGREES TRUE', 'degrees');
        add(DEF.USER, 'SIM ON GROUND', 'bool');
        add(DEF.USER, 'GROUND VELOCITY', 'knots');
        add(DEF.USER, 'WING SPAN', 'feet');

        add(DEF.POS, 'PLANE LATITUDE', 'degrees');
        add(DEF.POS, 'PLANE LONGITUDE', 'degrees');
        add(DEF.POS, 'PLANE ALTITUDE', 'feet');
        add(DEF.POS, 'PLANE PITCH DEGREES', 'degrees');
        add(DEF.POS, 'PLANE BANK DEGREES', 'degrees');
        add(DEF.POS, 'PLANE HEADING DEGREES TRUE', 'degrees');

        add(DEF.OBJINFO, 'PLANE ALTITUDE', 'feet');
        add(DEF.OBJINFO, 'GROUND ALTITUDE', 'feet');
        add(DEF.OBJINFO, 'STATIC CG TO GROUND', 'feet');
        add(DEF.OBJINFO, 'SIM ON GROUND', 'bool');
        add(DEF.OBJINFO, 'GENERAL ENG COMBUSTION:1', 'bool');
        add(DEF.OBJINFO, 'GEAR TOTAL PCT EXTENDED', 'percent over 100');
        add(DEF.OBJINFO, 'GEAR HANDLE POSITION', 'bool');
        add(DEF.OBJINFO, 'GEAR CENTER POSITION', 'percent over 100');
        add(DEF.OBJINFO, 'GEAR LEFT POSITION', 'percent over 100');
        add(DEF.GEAR, 'GEAR HANDLE POSITION', 'bool');
        add(DEF.VEL, 'VELOCITY BODY X', 'feet per second');
        add(DEF.VEL, 'VELOCITY BODY Y', 'feet per second');
        add(DEF.VEL, 'VELOCITY BODY Z', 'feet per second');
        // one definition per engine count: a variable a model does not have must not break the write
        for (let n = 1; n <= 4; n++) for (let e = 1; e <= n; e++) add(DEF[`N1_${n}`], `TURB ENG N1:${e}`, 'percent');
        add(DEF.GEARPOS, 'GEAR CENTER POSITION', 'percent over 100');
        add(DEF.GEARPOS, 'GEAR LEFT POSITION', 'percent over 100');
        add(DEF.GEARPOS, 'GEAR RIGHT POSITION', 'percent over 100');
        // the tail number given at creation, changed later (the callsign often comes after the aircraft)
        add(DEF.ATCID, 'ATC ID', null, SimConnectDataType.STRING32);
        // diagnostics only, requested once with a gear problem (own definition: a variable a model does
        // not know cannot break the ground data of OBJINFO)
        add(DEF.DIAG, 'AIRSPEED INDICATED', 'knots');
        add(DEF.DIAG, 'AIRSPEED TRUE', 'knots');
        add(DEF.DIAG, 'HYDRAULIC PRESSURE:1', 'pound per square inch');
        add(DEF.DIAG, 'GENERAL ENG COMBUSTION:1', 'bool');

        for (const [id, name] of Object.entries(CLIENT_EVENTS)) handle.mapClientEventToSimEvent(Number(id), name);
        handle.subscribeToSystemEvent(EV.FRAME, 'Frame');
        handle.subscribeToSystemEvent(EV.OBJ_REMOVED, 'ObjectRemoved');

        // ~10 per second: traffic on the ground keeps its distance from the player (separation.js)
        handle.requestDataOnSimObject(REQ.USER, DEF.USER, SimConnectConstants.OBJECT_ID_USER, SimConnectPeriod.VISUAL_FRAME, 0, 0, USER_EVERY_FRAMES);

        // node-simconnect drops a message from its buffer only after the handler returns: a throw here
        // would replay the same message on every chunk and stall all SimConnect traffic
        handle.on('simObjectData', d => {
            try {
                this.onData(d);
            } catch (e) {
                if (!this.badDataReqs.has(d.requestID)) {
                    this.badDataReqs.add(d.requestID);
                    log.warn(`Bad SimConnect data (request ${d.requestID}, object ${d.objectID}): ${e.message}`);
                }
            }
        });
        if (protocol >= Protocol.SunRise) {
            // the simulator's own aircraft and liveries, for models.js (default models as traffic)
            const list = [];
            handle.on('enumerateSimobjectAndLiveryList', d => {
                if (d.requestID !== REQ.LIVERIES) return;
                for (const x of d.simobjectLiveries) list.push({ title: x.aircraftTitle, livery: x.liveryName });
                if (d.entryNumber + 1 >= d.outOf) {
                    diag.write('sim', { ev: 'sim-liveries', count: list.length, titles: new Set(list.map(x => x.title)).size });
                    this.emit('liveries', list.slice());
                }
            });
            try {
                handle.enumerateSimObjectsAndLiveries(REQ.LIVERIES, SimObjectType.AIRCRAFT);
            } catch (e) {
                log.warn(`Cannot list the simulator's aircraft: ${e.message}`);
            }
        }
        handle.on('assignedObjectID', d => this.onAssigned(d));
        handle.on('eventFrame', () => this.onFrame());
        handle.on('eventAddRemove', e => this.onRemoved(e));
        handle.on('exception', e => this.onException(e));
        handle.on('quit', () => this.onClose('simulator quit'));
        handle.on('close', () => this.onClose('connection closed'));
        handle.on('error', e => log.warn(`SimConnect error: ${e.message}`));
        this.emit('connected');
    }

    onClose(why) {
        if (!this.connected) return;
        log.warn(`Disconnected: ${why}`);
        diag.write('sim', { ev: 'disconnected', why, objects: this.objects.size });
        this.connected = false;
        this.h = null;
        this.user = null;
        const keys = [...this.objects.values()].map(o => o.key);
        this.objects.clear();
        this.pendingCreate.clear();
        this.sends.clear();
        for (const k of keys) this.emit('objectLost', k);
        this.emit('disconnected');
    }

    track(sendId, info) {
        this.sends.set(sendId, info);
        if (this.sends.size > MAX_TRACKED_SENDS) this.sends.delete(this.sends.keys().next().value);
    }

    onData(d) {
        if (d.requestID === REQ.USER) {
            const b = d.data;
            this.user = {
                lat: b.readFloat64(), lon: b.readFloat64(), alt: b.readFloat64(), qnh: b.readFloat64(), ground: b.readFloat64(),
                heading: b.readFloat64(), onGround: b.readFloat64() > 0.5, gs: b.readFloat64(), spanFt: b.readFloat64(),
            };
            if (!this.userLoggedAt || Date.now() - this.userLoggedAt > 5000) {
                this.userLoggedAt = Date.now();
                diag.write('sim', { ev: 'user', ...this.user });
            }
            this.emit('user', this.user);
            return;
        }
        const obj = this.objects.get(d.objectID);
        if (!obj) return;
        const b = d.data;
        const why = this.diagReqs.get(d.requestID);
        if (why !== undefined) {
            this.diagReqs.delete(d.requestID);
            // the sim leaves out a variable the model does not have, so the answer can be shorter
            const next = () => (b.remaining() >= 8 ? b.readFloat64() : null);
            const ias = next(), tas = next(), hyd = next(), eng = next();
            diag.write('sim', {
                ev: 'gear-diag', key: obj.key, objectId: d.objectID, why, ias: ias === null ? null : Math.round(ias),
                tas: tas === null ? null : Math.round(tas), hydPsi: hyd === null ? null : Math.round(hyd),
                eng1: eng === null ? null : eng > 0.5, sentKt: obj.velKt ?? null,
            });
            return;
        }
        const planeAlt = b.readFloat64();
        const groundAlt = b.readFloat64();
        const cg = b.readFloat64();
        const onGround = b.readFloat64() > 0.5;
        const engRunning = b.readFloat64() > 0.5;
        const gearPct = b.readFloat64();
        const gearHandle = b.readFloat64() > 0.5;
        // the most extended of nose and left main gear (a model without a nose gear reports 0 for it)
        const gearCenter = Math.max(b.readFloat64(), b.readFloat64());
        const i = obj.info;
        // The most accurate ground offset is measured from an object the sim itself placed on the ground.
        if (onGround && !i.takenOver) i.gearOffset = planeAlt - groundAlt;
        if (!i.infoLogged || (!i.takenOver && onGround)) {
            i.infoLogged = true;
            diag.write('sim', { ev: 'objinfo', key: obj.key, objectId: d.objectID, planeAlt, groundAlt, cg, simOnGround: onGround, gearOffset: i.gearOffset ?? null, takenOver: i.takenOver });
        }
        i.groundAlt = groundAlt;
        i.cg = cg;
        i.planeAlt = planeAlt;
        i.simOnGround = onGround;
        i.gearPct = gearPct;
        i.gearHandle = gearHandle;
        i.gearCenter = gearCenter;
        if (i.engRunning !== engRunning) diag.write('sim', { ev: 'engine', key: obj.key, objectId: d.objectID, running: engRunning });
        i.engRunning = engRunning;
    }

    /** Sim-side info about an object, for diagnostics. */
    objectInfo(objectId) {
        return this.objects.get(objectId)?.info ?? null;
    }

    /** Altitude (ft MSL) at which the object stands on the ground, or null if not known yet. */
    groundFt(objectId) {
        const i = this.objects.get(objectId)?.info;
        if (!i || i.groundAlt === undefined) return null;
        return i.groundAlt + (i.gearOffset ?? i.cg ?? 0) + (this.cfg.groundOffsetFt ?? 0);
    }

    /** Ground altitude (ft MSL) under the object as reported by the sim (ground vehicles), or null. */
    groundAltFt(objectId) {
        const g = this.objects.get(objectId)?.info.groundAlt;
        return g === undefined ? null : g;
    }

    /** `simObject`: a ground vehicle or other non-aircraft SimObject (AICreateSimulatedObject). */
    create(key, title, tail, st, { simObject = false } = {}) {
        if (!this.connected) return false;
        const req = this.nextReq++;
        const ip = new InitPosition();
        ip.latitude = st.lat;
        ip.longitude = st.lon;
        ip.altitude = st.alt ?? 0;
        ip.pitch = 0;
        ip.bank = 0;
        ip.heading = st.heading ?? 0;
        ip.onGround = !!st.onGround;
        ip.airspeed = Math.round(st.onGround ? 0 : Math.min(st.gs, CREATE_MAX_AIRSPEED_KT));
        const tailNo = (tail ?? '').substring(0, TAIL_MAX);
        // the simulator's own aircraft (models.js exTitles): container + livery, MSFS 2024 only
        const ex = !simObject ? this.exTitles?.get(title) : null;
        if (ex && !(this.protocol >= Protocol.SunRise)) {
            setImmediate(() => this.emit('createFailed', key, title, 'the simulator\'s own aircraft need MSFS 2024'));
            return false;
        }
        const sendId = simObject ? this.h.aICreateSimulatedObject(title, ip, req)
            : ex ? this.h.aICreateNonATCAircraftEx1(ex.container, ex.livery, tailNo, ip, req)
                : this.h.aICreateNonATCAircraft(title, tailNo, ip, req);
        this.pendingCreate.set(req, key);
        this.track(sendId, { kind: 'create', key, title });
        diag.write('sim', {
            ev: 'create', key, title, tail: tailNo, req, sendId,
            init: { lat: ip.latitude, lon: ip.longitude, alt: ip.altitude, hdg: ip.heading, onGround: ip.onGround, kt: ip.airspeed },
        });
        return true;
    }

    onAssigned(d) {
        const key = this.pendingCreate.get(d.requestID);
        if (key === undefined) return;
        this.pendingCreate.delete(d.requestID);
        const objectId = d.objectID;
        this.objects.set(objectId, { key, info: { takenOver: false, createdAt: Date.now() }, sys: {} });
        diag.write('sim', { ev: 'assigned', key, objectId, req: d.requestID });
        // periodic ground info for this object
        this.h.requestDataOnSimObject(this.nextReq++, DEF.OBJINFO, objectId, SimConnectPeriod.SECOND);
        this.emit('created', key, objectId);
    }

    /** Stop the AI flying the object and freeze it so only we move it. */
    takeOver(objectId, { engines = this.cfg.startEngines } = {}) {
        const obj = this.objects.get(objectId);
        if (!obj || obj.info.takenOver) return;
        const h = this.h;
        this.track(h.aIReleaseControl(objectId, this.nextReq++), { kind: 'release', key: obj.key, objectId });
        for (const ev of [EV.FREEZE_LATLON, EV.FREEZE_ALT, EV.FREEZE_ATT]) this.sendEvent(objectId, ev, 1);
        // the AI often creates aircraft on the ground with the engines already running
        this.sendEvent(objectId, engines ? EV.ENGINE_START : EV.ENGINE_STOP, 0);
        obj.info.takenOver = true;
        diag.write('sim', {
            ev: 'takeover', key: obj.key, objectId, msAfterCreate: Date.now() - obj.info.createdAt,
            groundAlt: obj.info.groundAlt ?? null, gearOffset: obj.info.gearOffset ?? null, cg: obj.info.cg ?? null,
        });
    }

    /** Shuts the engines down (again): parked aircraft whose engines the AI started. */
    stopEngines(objectId) {
        if (this.connected && this.objects.has(objectId)) this.sendEvent(objectId, EV.ENGINE_STOP, 0);
    }

    sendEvent(objectId, ev, value) {
        const sendId = this.h.transmitClientEvent(objectId, ev, value, PRIORITY_HIGHEST, EventFlag.EVENT_FLAG_GROUPID_IS_PRIORITY);
        this.track(sendId, { kind: 'event', ev, objectId });
    }

    remove(objectId) {
        const obj = this.objects.get(objectId);
        if (!obj) return;
        this.objects.delete(objectId);
        diag.write('sim', { ev: 'remove', key: obj.key, objectId });
        if (this.connected) this.track(this.h.aIRemoveObject(objectId, this.nextReq++), { kind: 'remove', objectId });
    }

    removeAll() {
        for (const id of [...this.objects.keys()]) this.remove(id);
    }

    setPosition(objectId, lat, lon, alt, pitch, bank, heading, gsKt = null) {
        const b = this.buf;
        b.clear();
        b.writeFloat64(lat);
        b.writeFloat64(lon);
        b.writeFloat64(alt);
        b.writeFloat64(pitch * this.cfg.pitchSign);
        b.writeFloat64(bank * this.cfg.bankSign);
        b.writeFloat64(heading);
        const sendId = this.h.setDataOnSimObject(DEF.POS, objectId, { buffer: b, arrayCount: 0, tagged: false });
        this.track(sendId, { kind: 'pos', objectId });
        if (gsKt !== null) this.setVelocity(objectId, gsKt);
    }

    /**
     * The frozen object's own speed (see CREATE_MAX_AIRSPEED_KT): about once a second, or on a big change.
     * Airborne only: on the ground a speed makes the sim work the wheels and suspension against the frozen
     * object, and the nose dipped every time it was sent - there it is 0.
     */
    setVelocity(objectId, kt) {
        const obj = this.objects.get(objectId);
        if (!obj?.info.takenOver) return;
        const now = Date.now();
        const v = Math.max(0, Math.round(kt));
        if (v === 0 && obj.velKt === 0) return; // sent once, not again and again
        if (obj.velAt !== undefined && now - obj.velAt < VELOCITY_EVERY_MS && Math.abs(v - obj.velKt) < 15) return;
        obj.velAt = now;
        obj.velKt = v;
        const b = this.buf;
        b.clear();
        b.writeFloat64(0);
        b.writeFloat64(0);
        b.writeFloat64(v * FT_PER_S_PER_KT);
        this.track(this.h.setDataOnSimObject(DEF.VEL, objectId, { buffer: b, arrayCount: 0, tagged: false }), { kind: 'vel', objectId });
    }

    /**
     * N1 (percent) of every engine, for a frozen aircraft whose engines the sim leaves at idle. Sent when it
     * changes by more than N1_MIN_STEP, or once a second while it is not idle (the sim may pull it back).
     */
    setEngineN1(objectId, n1, engines = 2) {
        if (!this.cfg.setEngineN1) return;
        const obj = this.objects.get(objectId);
        if (!obj?.info.takenOver) return;
        const now = Date.now();
        const n = Math.max(1, Math.min(4, engines));
        const v = Math.round(n1 * 10) / 10;
        if (obj.n1 !== undefined && Math.abs(v - obj.n1) < N1_MIN_STEP && (v < 25 || now - obj.n1At < N1_EVERY_MS)) return;
        obj.n1 = v;
        obj.n1At = now;
        const b = this.buf;
        b.clear();
        for (let e = 0; e < n; e++) b.writeFloat64(v);
        const sendId = this.h.setDataOnSimObject(DEF[`N1_${n}`], objectId, { buffer: b, arrayCount: 0, tagged: false });
        this.track(sendId, { kind: 'n1', objectId });
        if (!obj.n1Logged) {
            obj.n1Logged = true;
            diag.write('sim', { ev: 'n1-first', key: obj.key, objectId, n1: v, engines: n });
        }
    }

    /** The ATC ID (tail number) of an object already created: what TCAS and the labels show. */
    setTail(objectId, tail) {
        const obj = this.objects.get(objectId);
        if (!obj) return;
        const tailNo = (tail ?? '').substring(0, TAIL_MAX);
        const b = this.buf;
        b.clear();
        b.writeString32(tailNo);
        this.track(this.h.setDataOnSimObject(DEF.ATCID, objectId, { buffer: b, arrayCount: 0, tagged: false }), { kind: 'tail', objectId });
        diag.write('sim', { ev: 'tail', key: obj.key, objectId, tail: tailNo });
    }

    /** Gear position written directly (the animation follows), for a gear that does not move. */
    setGearPosition(objectId, down) {
        const b = this.buf;
        b.clear();
        for (let k = 0; k < 3; k++) b.writeFloat64(down ? 1 : 0);
        this.track(this.h.setDataOnSimObject(DEF.GEARPOS, objectId, { buffer: b, arrayCount: 0, tagged: false }), { kind: 'gear', objectId });
    }

    /** One-off diagnostics of an object (airspeed the sim thinks it has, gear damage, hydraulics). */
    requestDiag(objectId, why) {
        const req = this.nextReq++;
        this.diagReqs.set(req, why);
        if (this.diagReqs.size > 200) this.diagReqs.delete(this.diagReqs.keys().next().value);
        this.h.requestDataOnSimObject(req, DEF.DIAG, objectId, SimConnectPeriod.ONCE);
    }

    /** Sends only the systems that changed since last time. */
    setSystems(objectId, sys) {
        if (!this.cfg.setSystems) return;
        const obj = this.objects.get(objectId);
        if (!obj) return;
        for (const [name, ev, conv] of SYSTEM_EVENTS) {
            if (OPTIONAL_SYSTEMS.has(name) && sys[name] === undefined) continue;
            const v = conv(sys[name]);
            if (obj.sys[name] !== v) {
                obj.sys[name] = v;
                this.sendEvent(objectId, ev, v);
                if (name === 'gear') {
                    obj.gearSentAt = obj.gearCmdAt = Date.now();
                    obj.gearTries = 0;
                    obj.gearStateLogged = false;
                    obj.gearCycleAt = undefined;
                    obj.gearStuckSent = false;
                    obj.gearDiagDone = false;
                }
                diag.write('sim', { ev: 'system', key: obj.key, objectId, name, value: v });
            }
        }
        this.verifyGear(objectId, obj, sys.gear);
    }

    /**
     * Repeats the gear command while the sim does not show the gear in the wanted state. Two failures
     * were seen: the gear handle ignores the command, or the handle is right but the gear does not move
     * (belly on the runway). The centre gear position is a reliable indicator (1 down, 0 up). In the
     * second case the handle is cycled: up, and down again 1.5 s later, which starts the animation.
     */
    verifyGear(objectId, obj, want) {
        const i = obj.info;
        if (i.gearHandle === undefined || !i.takenOver || obj.gearSentAt === undefined) return;
        const now = Date.now();
        if (obj.gearCycleAt !== undefined) {
            if (now >= obj.gearCycleAt) {
                obj.gearCycleAt = undefined;
                this.setGearHandle(objectId, want);
                this.sendEvent(objectId, want ? EV.GEAR_DOWN : EV.GEAR_UP, 0);
                if (want) this.setGearPosition(objectId, true);
            }
            return;
        }
        const since = now - obj.gearSentAt;
        const centerOk = want ? i.gearCenter > 0.9 : i.gearCenter < 0.1;
        if (!obj.gearStateLogged && since >= GEAR_STATE_LOG_MS) {
            obj.gearStateLogged = true;
            diag.write('sim', { ev: 'gear-state', key: obj.key, objectId, want: want ? 'down' : 'up', handle: i.gearHandle, center: Math.round(i.gearCenter * 100) / 100, total: Math.round(i.gearPct * 100) / 100, tries: obj.gearTries ?? 0 });
            if (!centerOk && want && !obj.gearDiagDone) {
                obj.gearDiagDone = true;
                this.requestDiag(objectId, 'gear not down');
            }
        }
        // retracted gear that stays visible (fixed-gear types report 1 always) is no reason to cycle anything
        if (i.gearHandle === !!want && !want) return;
        if (i.gearHandle === !!want && centerOk) {
            if (obj.gearTries > 0) diag.write('sim', { ev: 'gear-ok', key: obj.key, objectId, want: want ? 'down' : 'up', tries: obj.gearTries, sec: Math.round((now - obj.gearCmdAt) / 1000) });
            obj.gearTries = 0;
            return;
        }
        // still not down long after the command: a new object (main.js) - better than a belly landing
        if (want && !obj.gearStuckSent && now - (obj.gearCmdAt ?? now) >= GEAR_STUCK_MS) {
            obj.gearStuckSent = true;
            diag.write('sim', { ev: 'gear-stuck', key: obj.key, objectId, handle: i.gearHandle, center: Math.round(i.gearCenter * 100) / 100, tries: obj.gearTries ?? 0 });
            this.emit('gearStuck', obj.key, objectId);
            return;
        }
        // the gear needs time to move: handle wrong -> retry after GEAR_VERIFY_MS, handle right -> after GEAR_STATE_LOG_MS
        const wait = i.gearHandle === !!want ? GEAR_STATE_LOG_MS : GEAR_VERIFY_MS;
        if (since < wait || (obj.gearTries ?? 0) >= GEAR_MAX_TRIES) return;
        // moving (part way down): give it time
        if (i.gearHandle === !!want && want && i.gearCenter > 0.05 && since < 2 * GEAR_STATE_LOG_MS) return;
        obj.gearTries = (obj.gearTries ?? 0) + 1;
        obj.gearSentAt = now;
        obj.gearStateLogged = false;
        let via;
        if (i.gearHandle === !!want) {
            // handle right, gear not there: the speed the sim sees again, the position written directly,
            // and the handle cycled
            via = 'position+cycle';
            if (obj.velKt !== undefined) {
                obj.velAt = undefined;
                this.setVelocity(objectId, obj.velKt);
            }
            this.setGearPosition(objectId, want);
            this.setGearHandle(objectId, !want);
            this.sendEvent(objectId, want ? EV.GEAR_UP : EV.GEAR_DOWN, 0);
            obj.gearCycleAt = now + 1500;
        } else {
            // 1: GEAR_SET again, 2: the variable itself, 3: GEAR_DOWN/GEAR_UP, then the same in turn
            via = ['GEAR_SET', 'variable', 'GEAR_DOWN/UP'][(obj.gearTries - 1) % 3];
            if (via === 'GEAR_SET') this.sendEvent(objectId, EV.GEAR, want ? 1 : 0);
            else if (via === 'variable') this.setGearHandle(objectId, want);
            else this.sendEvent(objectId, want ? EV.GEAR_DOWN : EV.GEAR_UP, 0);
        }
        diag.write('sim', { ev: 'gear-retry', key: obj.key, objectId, want: want ? 'down' : 'up', handle: i.gearHandle, center: Math.round(i.gearCenter * 100) / 100, try: obj.gearTries, via });
    }

    setGearHandle(objectId, down) {
        const b = this.buf;
        b.clear();
        b.writeFloat64(down ? 1 : 0);
        const sendId = this.h.setDataOnSimObject(DEF.GEAR, objectId, { buffer: b, arrayCount: 0, tagged: false });
        this.track(sendId, { kind: 'gear', objectId });
    }

    onFrame() {
        const now = performance.now();
        const dt = this.lastFrame ? (now - this.lastFrame) / 1000 : 0;
        if (dt * 1000 < this.cfg.minFrameIntervalMs) return;
        this.lastFrame = now;
        this.frames = (this.frames ?? 0) + 1;
        if (dt > 0.5) diag.write('anomalies', { kind: 'frame-gap', sec: dt, note: 'no Frame event from the sim (pause, loading, menu?)' });
        this.emit('frame', Math.min(dt, 0.5));
    }

    onRemoved(e) {
        if (e.clientEventId !== EV.OBJ_REMOVED) return;
        if (e.type !== undefined && e.type !== SimObjectType.AIRCRAFT && e.type !== SimObjectType.HELICOPTER && e.type !== SimObjectType.GROUND) return;
        const obj = this.objects.get(e.data);
        if (!obj) return;
        this.objects.delete(e.data);
        log.warn(`Object ${e.data} (${obj.key}) was removed by the sim`);
        diag.write('sim', { ev: 'removed-by-sim', key: obj.key, objectId: e.data, ageMs: Date.now() - obj.info.createdAt });
        this.emit('objectLost', obj.key);
    }

    onException(e) {
        const ctx = this.sends.get(e.sendId);
        // per-frame sends can fail every frame - log the first ones per object only
        const k = `${ctx?.kind}:${ctx?.objectId ?? ctx?.key}:${e.exceptionName}`;
        this.excCount ??= new Map();
        const n = (this.excCount.get(k) ?? 0) + 1;
        this.excCount.set(k, n);
        if (n <= 20 || n % 1000 === 0) {
            diag.write('sim', { ev: 'exception', name: e.exceptionName, code: e.exception, sendId: e.sendId, index: e.index, ctx: ctx ?? null, count: n });
        }
        if (ctx?.kind === 'create') {
            for (const [req, key] of this.pendingCreate) if (key === ctx.key) this.pendingCreate.delete(req);
            this.emit('createFailed', ctx.key, ctx.title, e.exceptionName);
            return;
        }
        if (ctx?.kind === 'pos' || ctx?.kind === 'event' || ctx?.kind === 'gear' || ctx?.kind === 'vel' || ctx?.kind === 'n1') {
            log.debug(`SimConnect exception ${e.exceptionName} on ${ctx.kind} for object ${ctx.objectId}`);
            return;
        }
        log.warn(`SimConnect exception ${e.exceptionName} (sendId ${e.sendId}${ctx ? `, ${ctx.kind}` : ''})`);
    }

    close() {
        try {
            this.h?.close();
        } catch {
            // already closed
        }
    }
}
