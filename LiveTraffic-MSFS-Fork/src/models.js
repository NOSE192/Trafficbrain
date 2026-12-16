// Model matching, similar in spirit to LiveTraffic's CSL matching:
//   1. exact type + airline livery
//   2. FSLTL's own rule for airline + type (FSLTL_Rules.vmr, e.g. CPA A320 -> Cathay A21N)
//   3. related type (resources/related.txt) + airline livery
//   4. no livery of the airline (or no airline): an airline of the same registration country
//      (learned, see regions.js), else an airline flying at the player's airport - preferring
//      airlines really seen flying that type, then that size class (learned.js); never an
//      airline seen only with other classes (no British Airways A320 at Hong Kong)
//   5. exact type / related type, any airline's livery
//   6. type unknown (some sources do not report it): the airline's own fleet as seen in the
//      live traffic (fitting the ADS-B size category), else its livery on a type of the class
//   7. a type from the same ICAO class (Doc8643 class + wake category), again 1.-5.
// A model chosen without the type is marked `guessed`: main.js matches again once it is known.
// Blank (plain white / placeholder) liveries are never used unless liveries.allowBlank is set;
// a type that only has blank liveries is replaced via 5./6., or the aircraft is not shown.
import fs from 'node:fs';
import path from 'node:path';
import { ROOT } from './config.js';
import { log } from './log.js';
import { normReg } from './regions.js';
import { typeFromTitle, airlineFromLivery, flatName } from './msfsmodels.js';

// Liveries that do not exist in reality (fictional / virtual airlines) or are no longer flown.
const NOT_REAL = /fictional|historic|\bvirtual\b|_VA\b| VA\b|ZZZZ/i;
// Blank (plain white / default / placeholder) liveries by name. FSLTL names them *_ZZZZ, *_ZZZ,
// *_WHT_White-STUB, "...-STUB" (airline name, but the model's shared base texture - renders
// white), "Generic ..." (Asobo stand-ins). Airline code ZZZZ/ZZZ means "no airline".
const BLANK_TITLE = /_ZZZZ?(?![A-Z0-9])|-STUB(?![A-Z0-9])|_WHT_|\bgeneric\b|\bblank\b|\bplain\b|\bdefault\b/i;
// FS Traffic: JFL ("Just Flight") is its white house livery, one per type.
const BLANK_AIRLINE = new Set(['ZZZZ', 'ZZZ', 'WHT', 'JFL']);

/** atc_parking_codes of a livery as a list of airline codes ("AALX,SKW,AAL"). */
function parkingCodes(s) {
    return String(s ?? '').split(/[,\s]+/).map(x => x.trim().toUpperCase()).filter(x => /^[A-Z0-9]{2,4}$/.test(x));
}

// where the airline's name ends in an AIG title ("Lufthansa Airbus A220-300")
const MAKER = /\b(?:Airbus|Boeing|Embraer|Bombardier|ATR|De Havilland|Dash|Canadair|McDonnell|Douglas|Fokker|BAe|Avro|Sukhoi|Comac|Saab|Dornier|Cessna|Beech|Antonov|Lockheed|Gulfstream|Dassault|Pilatus|Mitsubishi)\b/i;
const PAINT_GENERIC =/^(airlines?|airways|aviation|aereas|lineas|corporation|company|group|limited|international|express|colou?rs?|livery|special)$/;
/**
 * A livery in another airline's colours (AIG "Lufthansa Airbus A220-300 - AirBaltic", "WestJet ... - Swoop",
 * "Qatar Airways ... - lsf Oman Air"): the title's variant names the aircraft's operator (ui_variation),
 * which is not the airline of the title. "opb X" (brand colours, flown by X) does not count.
 */
function foreignPaint(title, ui) {
    // AIG titles only: "AIGAIM_<airline> <type> - <variant>"
    const variant = /^AIGAIM_/i.test(title ?? '') ? title.match(/ - (.+)$/)?.[1] : null;
    if (!variant || !ui || /\b(opb|operated by)\b/i.test(variant)) return false;
    const flat = s => s.toLowerCase().normalize('NFD').replace(/[^a-z0-9]/g, '');
    const words = s => s.toLowerCase().normalize('NFD').replace(/[^a-z0-9 ]/g, ' ').split(/\s+/).filter(w => w.length >= 4 && !PAINT_GENERIC.test(w));
    // the operator is someone else: nothing of the title's airline in it ("Iberia - Oneworld" has
    // "Iberia ..." as operator, "Lufthansa - AirBaltic" has "AS Air Baltic Corporation")...
    const u = flat(ui);
    const owner = words(title.replace(/^[A-Z0-9]+_/, '').split(' - ')[0].split(MAKER)[0]);
    if (!owner.length || owner.some(w => u.includes(w))) return false;
    // ...and the variant names it
    const v = flat(variant);
    return words(ui).some(w => v.includes(w));
}
// Tail-specific liveries end in a registration ("..._Journey_A6-EOI", "...Condor D-AIAC", "..._N316FR").
// When the airline also has a regular livery for the type they are special schemes: shown only on
// the aircraft with that registration, never picked at random.
const TITLE_REG = /[_ ]([A-Z0-9]{1,2}-[A-Z0-9]{3,5}|N[0-9]{1,5}[A-Z]{0,2})$/;
// Freighter liveries: FSLTL marks them "_Cargo" / "Freight", or the type with an F ("_B744F_", "A306F_");
// AIG by the variant ("747-400ERF", "777-200F", "A330-200P2F") or the conversion ("- BDSF", "- SF", "- PCF").
// They never go to passenger gates, and are not used as stand-ins for another airline's passenger flight.
// Case-sensitive on purpose: "Surf City" or "UNCF" are passenger liveries.
const CARGO_WORD = /cargo|freight/i;
const CARGO_MARK = /(?:^|[_ ])(?=[A-Z0-9]*\d)[A-Z][0-9A-Z]{2,3}F(?=[_ ])|-[0-9A-Z]*\d(?:ER)?F\b|\b(?:BDSF|BCF|PCF|SF)\b/;
const isCargoTitle = t => CARGO_WORD.test(t) || CARGO_MARK.test(t);
// Regional airliners and business jets that Doc8643 alone would call "narrow" (L2J, M).
const REGIONAL = new Set(['E135', 'E145', 'E170', 'E75L', 'E75S', 'E190', 'E195', 'E290', 'E295', 'CRJ1', 'CRJ2', 'CRJ7',
    'CRJ9', 'CRJX', 'BCS1', 'SU95', 'AJ27', 'F70', 'F100', 'RJ70', 'RJ85', 'RJ1H', 'B461', 'B462', 'B463', 'D328', 'J328',
    'AT43', 'AT45', 'AT46', 'AT72', 'AT73', 'AT75', 'AT76', 'DH8A', 'DH8B', 'DH8C', 'DH8D', 'SF34', 'SB20', 'JS41']);
const BIZJET = new Set(['GLF4', 'GLF5', 'GLF6', 'GL5T', 'GL7T', 'GLEX', 'G280', 'CL30', 'CL35', 'CL60', 'FA7X', 'FA8X',
    'F2TH', 'F900', 'C680', 'C68A', 'C700', 'C750', 'C56X', 'H25B', 'E55P', 'PC24', 'LJ35', 'LJ45', 'LJ60', 'LJ75']);

// Traffic model packages, found by folder name in Community (or in `modelFolders`):
//   fsltl     - FSLTL (fsltl-traffic-base)
//   aig       - AIG AI Traffic (AIG AI Manager: aig-aitraffic-oci-*)
//   fstraffic - FS Traffic by Just Flight
// A package counts only if it has SimObjects\Airplanes. Each livery remembers its source; when
// several sources have a fitting livery, `modelPriority` decides (see ModelMatcher.pick()).
export const MODEL_SOURCES = {
    fsltl: { name: 'FSLTL', re: /^fsltl-traffic-base$/i },
    aig: { name: 'AIG', re: /^aig[-_]/i },
    fstraffic: { name: 'FS Traffic', re: /fs-?traffic|justflight.*traffic/i },
    // the simulator's own aircraft, listed by the sim itself (msfsmodels.js) - no package folder
    msfs: { name: 'MSFS', re: /(?!)/ },
};
// default containers made for AI traffic; when a type has such ones, the flyable aircraft are not used
const AI_CONTAINER = /passive|ai|_ai|ai_|traffic/i;

/** Source id of a package folder name, or null. */
export function sourceOf(pkgName) {
    for (const [id, s] of Object.entries(MODEL_SOURCES)) if (s.re.test(pkgName)) return id;
    return null;
}

/** InstalledPackagesPath from the MSFS UserCfg.opt files (Steam and MS Store, 2020 and 2024). */
function installedPackagesPaths() {
    const appdata = process.env.APPDATA ?? '';
    const local = process.env.LOCALAPPDATA ?? '';
    const candidates = [
        path.join(appdata, 'Microsoft Flight Simulator 2024', 'UserCfg.opt'),
        path.join(local, 'Packages', 'Microsoft.Limitless_8wekyb3d8bbwe', 'LocalCache', 'UserCfg.opt'),
        path.join(appdata, 'Microsoft Flight Simulator', 'UserCfg.opt'),
        path.join(local, 'Packages', 'Microsoft.FlightSimulator_8wekyb3d8bbwe', 'LocalCache', 'UserCfg.opt'),
    ];
    const out = [];
    for (const cfg of candidates) {
        try {
            const m = /InstalledPackagesPath\s+"([^"]+)"/.exec(fs.readFileSync(cfg, 'utf8'));
            if (m) out.push(m[1]);
        } catch {
            // not installed in this flavour
        }
    }
    return out;
}

// folders people often install MSFS packages to, checked on every drive when UserCfg.opt does not help
const COMMON_DIRS = ['MSFS2024', 'MSFS 2024', 'MSFS2020', 'MSFS 2020', 'MSFS', 'MSFS Packages', 'MSFSPackages',
    'Microsoft Flight Simulator 2024', 'Microsoft Flight Simulator', 'FS2024', 'FS2020', 'Games\\MSFS2024', 'Games\\MSFS',
    'SteamLibrary\\steamapps\\common\\MicrosoftFlightSimulator2024', 'SteamLibrary\\steamapps\\common\\MicrosoftFlightSimulator'];

/** Does the folder look like a Community folder with traffic models? */
function hasTrafficModels(dir) {
    try {
        return fs.readdirSync(dir).some(n => sourceOf(n) && fs.existsSync(path.join(dir, n, 'SimObjects', 'Airplanes')));
    } catch {
        return false;
    }
}

/**
 * Locate the MSFS Community folder: UserCfg.opt first, then common install folders on all drives.
 * A folder with traffic models wins over one without.
 */
export function findCommunityFolder() {
    const found = [];
    for (const p of installedPackagesPaths()) {
        const c = path.join(p, 'Community');
        if (fs.existsSync(c)) found.push(c);
    }
    for (let d = 67; d <= 90; d++) { // C: .. Z:
        const drive = `${String.fromCharCode(d)}:\\`;
        if (!fs.existsSync(drive)) continue;
        for (const dir of COMMON_DIRS) {
            const c = path.join(drive, dir, 'Community');
            if (fs.existsSync(c) && !found.includes(c)) found.push(c);
        }
    }
    return found.find(hasTrafficModels) ?? found[0] ?? null;
}

/**
 * A folder the user picked: the Community folder itself, the folder above it, or a package inside
 * it. Returns { community, models } (models: traffic models found there) or { error }.
 */
export function checkCommunityFolder(dir) {
    if (!dir || !fs.existsSync(dir) || !fs.statSync(dir).isDirectory()) return { error: 'folder does not exist' };
    let c = path.resolve(dir);
    if (!hasTrafficModels(c) && fs.existsSync(path.join(c, 'Community'))) c = path.join(c, 'Community');
    else if (sourceOf(path.basename(c)) && fs.existsSync(path.join(c, 'SimObjects'))) c = path.dirname(c);
    return { community: c, models: hasTrafficModels(c) };
}

function parseCfg(text) {
    const res = { general: {}, variation: {}, fltsims: [] };
    let cur = null;
    for (const raw of text.split(/\r?\n/)) {
        const line = raw.trim();
        if (!line || line.startsWith(';') || line.startsWith('//')) continue;
        const sec = /^\[([^\]]+)\]/.exec(line);
        if (sec) {
            const name = sec[1].toUpperCase();
            if (name.startsWith('FLTSIM.')) {
                cur = {};
                res.fltsims.push(cur);
            } else cur = name === 'GENERAL' ? res.general : name === 'VARIATION' ? res.variation : null;
            continue;
        }
        const kv = /^([A-Za-z0-9_]+)\s*=\s*(?:"([^"]*)"|([^;]*))/.exec(line);
        if (kv && cur) cur[kv[1].toLowerCase()] = (kv[2] ?? kv[3]).trim();
    }
    return res;
}

function readCfg(file) {
    try {
        return parseCfg(fs.readFileSync(file, 'latin1'));
    } catch {
        return null;
    }
}

/**
 * Pitch (deg, + = nose up) at which the model rests on the ground: static_pitch from its
 * flight_model.cfg / aircraft.cfg. Most airliners rest slightly nose-down (-0.1 to -1.7 deg); held
 * level, the nose wheel hangs in the air. null if the folder has none.
 */
function readStaticPitch(folder) {
    for (const f of ['flight_model.cfg', 'aircraft.cfg']) {
        try {
            const m = /^\s*static_pitch\s*=\s*(-?\d+(?:\.\d+)?)/im.exec(fs.readFileSync(path.join(folder, f), 'latin1'));
            if (m) return Math.max(-5, Math.min(5, Number(m[1])));
        } catch {
            // no such file
        }
    }
    return null;
}

function loadRelated() {
    const map = new Map();
    const text = fs.readFileSync(path.join(ROOT, 'resources', 'related.txt'), 'utf8');
    for (const raw of text.split(/\r?\n/)) {
        const line = raw.replace(/;.*$/, '').trim();
        if (!line) continue;
        const group = line.split(/\s+/);
        for (const t of group) map.set(t, group);
    }
    return map;
}

export function loadDoc8643() {
    const map = new Map();
    const text = fs.readFileSync(path.join(ROOT, 'resources', 'Doc8643.txt'), 'utf8');
    for (const line of text.split(/\r?\n/)) {
        const f = line.split('\t');
        if (f.length >= 5 && !map.has(f[2])) map.set(f[2], { cls: f[3], wtc: f[4] });
    }
    return map;
}

// map-marker silhouettes: jets with engines on the rear fuselage, and fast military jets
const REAR_ENGINES = new Set(['CRJ1', 'CRJ2', 'CRJ7', 'CRJ9', 'CRJX', 'E135', 'E145', 'E35L', 'F28', 'F70', 'F100', 'MD81',
    'MD82', 'MD83', 'MD87', 'MD88', 'MD90', 'B712', 'DC91', 'DC93', 'DC94', 'DC95', 'B721', 'B722', 'T134', 'T154', 'IL62',
    'YK40', 'YK42', 'SU95']);
const FIGHTERS = new Set(['A10', 'AJET', 'EUFI', 'F117', 'F14', 'F15', 'F18H', 'F18S', 'F22', 'F4', 'F5', 'RFAL', 'SU27',
    'SU30', 'SU33', 'SU34', 'SU35', 'SU57', 'MG29', 'MG31', 'MG25', 'TOR', 'T38', 'T50', 'M346', 'L39', 'L159', 'JF17']);

/**
 * Map-marker silhouette for the UI (FR24-like): heavy4 | wide | narrow | rj | biz | fighter | tprop4 | tprop | twin |
 * light | glider | heli | balloon | drone | ground. `doc` is the loadDoc8643() map; `category` the ADS-B emitter
 * category, used when the type is unknown.
 */
export function markerClass(doc, type, category) {
    const t = type?.toUpperCase();
    switch (t) {
        case 'BALL': case 'SHIP': return 'balloon';
        case 'GLID': return 'glider';
        case 'ULAC': return 'light';
        case 'GYRO': case 'UHEL': return 'heli';
    }
    const d = t ? doc.get(t) : null;
    if (d && d.cls !== '-') {
        const { cls, wtc } = d;
        const n = Number(cls[1]) || 2, eng = cls[2];
        if (cls[0] === 'H' || cls[0] === 'G' || cls[0] === 'T') return 'heli';
        if (eng === 'J') {
            if (FIGHTERS.has(t)) return 'fighter';
            if (wtc === 'H' || wtc === 'J') return n >= 4 ? 'heavy4' : 'wide';
            if (BIZJET.has(t)) return 'biz';
            if (REAR_ENGINES.has(t)) return 'rj';
            if (n === 1) return t === 'SF50' || t === 'EA40' ? 'biz' : 'fighter';
            if (n === 4) return 'heavy4';
            return wtc === 'L' ? 'biz' : 'narrow';
        }
        if (n >= 4) return 'tprop4';
        if (n === 1) return 'light';
        return wtc === 'L' ? 'twin' : 'tprop';
    }
    switch (category) {
        case 'A1': case 'B4': return 'light';
        case 'A2': return 'twin';
        case 'A5': return 'wide';
        case 'A6': return 'fighter';
        case 'A7': return 'heli';
        case 'B1': return 'glider';
        case 'B2': return 'balloon';
        case 'B6': return 'drone';
        case 'C1': case 'C2': return 'ground';
        default: return 'narrow';
    }
}

/** Hash of a string to a stable non-negative int, so one aircraft always gets the same livery. */
function hash(s) {
    let h = 2166136261;
    for (let i = 0; i < s.length; i++) h = Math.imul(h ^ s.charCodeAt(i), 16777619);
    return h >>> 0;
}

export class ModelMatcher {
    constructor(cfg) {
        this.cfg = cfg;
        this.byType = new Map(); // type -> [{title, airline}]
        this.related = loadRelated();
        this.doc = loadDoc8643();
        this.blocked = new Set();
        this.byTitle = new Map(); // lower-case title -> model
        this.rules = new Map(); // "AIRLINE|TYPE" -> [model], from FSLTL_Rules.vmr
        this.context = null;
        this.simLiveries = null; // [{ title, livery }] listed by the sim (MSFS 2024)
        this.exTitles = new Map(); // model title -> { container, livery } for the sim's _EX1 create functions
        this.airlineNames = new Map(); // flat atc_airline name -> ICAO, from the installed liveries
    }

    /**
     * (Re)loads all liveries: FSLTL / AIG / FS Traffic packages in the Community folder (found
     * automatically or set as communityFolder), modelPackages and modelFolders. Never throws: a
     * missing folder or no models is kept in this.error ('community-not-found' | 'community-missing'
     * | 'no-models') for the window, which then asks for the folder.
     */
    load() {
        this.byType.clear();
        this.byTitle.clear();
        this.rules.clear();
        this.liveryCache?.clear();
        this.blankCount = 0;
        this.packages = [];
        this.error = null;
        this.exTitles.clear();
        this.airlineNames.clear();
        const auto = !this.cfg.communityFolder;
        const community = this.cfg.communityFolder || findCommunityFolder();
        this.community = community;
        this.communityAuto = auto;
        if (!community || !fs.existsSync(community)) {
            this.error = community ? 'community-missing' : 'community-not-found';
            log.warn(community ? `Community folder ${community} does not exist - choose it in Settings`
                : 'MSFS Community folder not found - choose it in Settings (or set "communityFolder" in config.json)');
            return false;
        }
        log.info(`Community folder: ${community}${auto ? ' (found automatically)' : ''}`);
        const pkgs = new Map(); // package folder -> source id
        for (const pkg of this.cfg.modelPackages ?? []) pkgs.set(path.join(community, pkg), sourceOf(pkg) ?? 'fsltl');
        try {
            for (const ent of fs.readdirSync(community, { withFileTypes: true })) {
                const src = ent.isDirectory() || ent.isSymbolicLink() ? sourceOf(ent.name) : null;
                if (src) pkgs.set(path.join(community, ent.name), src);
            }
        } catch (e) {
            log.warn(`Cannot read ${community}: ${e.message}`);
        }
        // packages kept elsewhere: a package folder, or a folder of packages
        for (const f of this.cfg.modelFolders ?? []) {
            try {
                if (fs.existsSync(path.join(f, 'SimObjects'))) pkgs.set(f, sourceOf(path.basename(f)) ?? 'other');
                else for (const n of fs.readdirSync(f)) if (fs.existsSync(path.join(f, n, 'SimObjects'))) pkgs.set(path.join(f, n), sourceOf(n) ?? 'other');
            } catch {
                log.warn(`Model folder not found: ${f}`);
            }
        }
        let count = 0;
        for (const [pkgDir, src] of pkgs) {
            const dir = path.join(pkgDir, 'SimObjects', 'Airplanes');
            const name = path.basename(pkgDir);
            if (!fs.existsSync(dir)) {
                if ((this.cfg.modelPackages ?? []).includes(name)) log.warn(`Model package not found: ${dir}`);
                continue;
            }
            if (this.cfg.modelSources?.[src] === false) {
                log.info(`Models: ${name} (${MODEL_SOURCES[src]?.name ?? src}) switched off in the settings`);
                this.packages.push({ name, source: src, liveries: 0, off: true });
                continue;
            }
            const n = this.scanAirplanes(dir, src);
            this.loadRules(pkgDir);
            this.packages.push({ name, source: src, liveries: n });
            log.info(`Models: ${name} (${MODEL_SOURCES[src]?.name ?? src}) - ${n} liveries`);
            count += n;
        }
        for (const [type, titles] of Object.entries(this.cfg.extraTitles ?? {})) {
            for (const title of [].concat(titles)) this.addModel(type.toUpperCase(), title, null, { user: true });
        }
        if (this.simLiveries) count += this.applySimLiveries();
        const tails = this.markTails();
        log.info(`Models: ${count} liveries for ${this.byType.size} types, ${this.blankCount} blank/white ${this.cfg.liveries?.allowBlank ? 'allowed (liveries.allowBlank)' : 'excluded'}, ${tails} tail-specific`);
        if (!this.byType.size) {
            this.error = 'no-models';
            log.warn(`No traffic models in ${community} - install FSLTL, AIG or FS Traffic, or choose another Community folder in Settings`);
            return false;
        }
        return true;
    }

    /** ICAO type from aircraft.cfg sections: icao_type_designator, else atc_model if it is an ICAO type (AIG, FS Traffic). */
    cfgType(...sections) {
        for (const sec of sections) {
            const t = sec?.icao_type_designator?.toUpperCase();
            if (t) return t;
        }
        for (const sec of sections) {
            const t = sec?.atc_model?.toUpperCase().replace(/[^A-Z0-9]/g, '');
            if (t && t.length <= 4 && this.doc.has(t)) return t;
        }
        return null;
    }

    /** Airline of a [FLTSIM] section: icao_airline, else the first 3-letter parking code (AIG, FS Traffic). */
    static cfgAirline(fltsim) {
        const a = fltsim.icao_airline?.toUpperCase();
        if (a) return a;
        return (fltsim.atc_parking_codes ?? '').split(/[,\s]+/).map(x => x.trim().toUpperCase()).find(x => /^[A-Z]{3}$/.test(x)) ?? null;
    }

    scanAirplanes(dir, src = 'fsltl') {
        let count = 0;
        const typeCache = new Map();
        const typeOf = folder => {
            if (!typeCache.has(folder)) {
                const c = readCfg(path.join(folder, 'aircraft.cfg'));
                typeCache.set(folder, c ? this.cfgType(c.general, c.fltsims[0]) : null);
            }
            return typeCache.get(folder);
        };
        const pitchCache = new Map();
        const pitchOf = folder => {
            if (!pitchCache.has(folder)) pitchCache.set(folder, readStaticPitch(folder));
            return pitchCache.get(folder);
        };
        for (const ent of fs.readdirSync(dir, { withFileTypes: true })) {
            if (!ent.isDirectory()) continue;
            const folder = path.join(dir, ent.name);
            const cfg = readCfg(path.join(folder, 'aircraft.cfg'));
            if (!cfg) continue;
            let type = this.cfgType(cfg.general, cfg.fltsims[0]);
            const baseContainer = (cfg.variation.base_container ?? cfg.general.base_container)?.replace(/\\/g, '/');
            if (!type && baseContainer) type = typeOf(path.resolve(folder, baseContainer));
            if (!type) continue;
            // livery packages (FSLTL) take the flight model of their base container
            const staticPitch = readStaticPitch(folder) ?? (baseContainer ? pitchOf(path.resolve(folder, baseContainer)) : null) ?? 0;
            // FSLTL: a livery package points to its model with base_container and brings its own
            // textures. Variations inside the model folder itself use the model's shared base
            // texture: those are FSLTL's white "STUB"/ZZZZ placeholders. AIG and FS Traffic keep
            // their real liveries in the model folder, so this rule is for FSLTL only.
            const baseFolder = src === 'fsltl' && !baseContainer;
            for (const fs_ of cfg.fltsims) {
                if (!fs_.title) continue;
                const t = this.cfgType(fs_) || type;
                // AIG / FS Traffic: a variation without its own texture folder is the white base model
                const noTexture = src !== 'fsltl' && fs_.texture !== undefined && !fs_.texture;
                const al = ModelMatcher.cfgAirline(fs_);
                if (al && fs_.atc_airline && !BLANK_AIRLINE.has(al)) this.airlineNames.set(flatName(fs_.atc_airline), al);
                this.addModel(t, fs_.title, al, {
                    baseFolder: baseFolder || noTexture, src, staticPitch,
                    parking: parkingCodes(fs_.atc_parking_codes), foreignPaint: foreignPaint(fs_.title, fs_.ui_variation),
                });
                count++;
            }
        }
        return count;
    }

    /**
     * The simulator's own aircraft (MSFS 2024: listed by the sim, see sim.js 'liveries'). Kept, so a
     * reload of the models adds them again. Returns the number of liveries added.
     */
    addSimLiveries(list) {
        this.simLiveries = list;
        const n = this.applySimLiveries();
        this.liveryCache?.clear();
        if (n) {
            this.markTails();
            if (this.error === 'no-models') this.error = null;
            log.info(`Models: ${n} liveries of the simulator's own aircraft (MSFS) for ${new Set([...this.exTitles.values()].map(e => e.type)).size} types`);
        }
        return n;
    }

    applySimLiveries() {
        this.packages = this.packages.filter(p => p.source !== 'msfs');
        for (const [title, e] of this.exTitles) {
            const list = this.byType.get(e.type);
            if (list) this.byType.set(e.type, list.filter(m => m.title !== title));
            this.byTitle.delete(title.toLowerCase());
        }
        this.exTitles.clear();
        if (this.cfg.modelSources?.msfs === false) {
            this.packages.push({ name: 'MSFS', source: 'msfs', liveries: 0, off: true });
            return 0;
        }
        // traffic packages scanned from disk come with their own titles: those are not doubled
        const cand = [];
        for (const { title, livery } of this.simLiveries ?? []) {
            if (!title || this.byTitle.has(title.toLowerCase())) continue;
            const type = typeFromTitle(title) ?? typeFromTitle(livery);
            if (!type) continue;
            cand.push({ title, livery: livery ?? '', type, ai: AI_CONTAINER.test(title) });
        }
        const aiTypes = new Set(cand.filter(c => c.ai).map(c => c.type));
        let n = 0;
        for (const c of cand) {
            if (aiTypes.has(c.type) && !c.ai) continue;
            const key = c.livery ? `${c.title} | ${c.livery}` : c.title;
            if (this.byTitle.has(key.toLowerCase())) continue;
            const airline = airlineFromLivery(c.livery || c.title, this.airlineNames);
            this.addModel(c.type, key, airline, { src: 'msfs' });
            // a house livery of the default aircraft (Asobo, World Travel...) is painted, not white: a
            // neutral stand-in, better than another airline's colours
            if (!airline) {
                const m = this.byTitle.get(key.toLowerCase());
                if (m.blank) this.blankCount--;
                m.blank = false;
                m.neutral = true;
            }
            this.exTitles.set(key, { container: c.title, livery: c.livery, type: c.type });
            n++;
        }
        this.packages.push({ name: 'MSFS', source: 'msfs', liveries: n });
        return n;
    }

    addModel(type, title, airline, { baseFolder = false, user = false, src = 'user', staticPitch = 0, parking = [], foreignPaint = false } = {}) {
        if (!this.byType.has(type)) this.byType.set(type, []);
        // models listed in extraTitles are the user's choice and never count as blank
        const blank = !user && (baseFolder || !airline || BLANK_AIRLINE.has(airline) || BLANK_TITLE.test(title));
        // parking: the livery's atc_parking_codes - for regional liveries the brand it flies for
        // ("AALX,SKW,AAL" = American Eagle by SkyWest). foreignPaint: another airline's colours
        // (wet lease "Lufthansa A220 - AirBaltic"): right for live flights, odd as a parked aircraft.
        const m = { title, airline: BLANK_AIRLINE.has(airline) ? null : airline, blank, cargo: isCargoTitle(title), src, staticPitch, parking, foreignPaint };
        this.byType.get(type).push(m);
        this.byTitle.set(title.toLowerCase(), m);
        if (blank) this.blankCount = (this.blankCount ?? 0) + 1;
    }

    /**
     * FSLTL's model matching rules (*.vmr in the package): CallsignPrefix + TypeCode -> ModelName
     * ("//"-separated alternatives). Only rules to installed liveries of that same airline are
     * kept; FSLTL's fallbacks to white ZZZZ liveries are not.
     */
    loadRules(pkgDir) {
        let files;
        try {
            files = fs.readdirSync(pkgDir).filter(f => f.toLowerCase().endsWith('.vmr'));
        } catch {
            return;
        }
        let n = 0;
        for (const file of files) {
            const text = fs.readFileSync(path.join(pkgDir, file), 'latin1');
            const re = /<ModelMatchRule\s+CallsignPrefix\s*=\s*"([A-Z0-9]+)"\s+TypeCode\s*=\s*"([A-Z0-9]+)"\s+ModelName\s*=\s*"([^"]+)"/gi;
            for (let r; (r = re.exec(text));) {
                const airline = r[1].toUpperCase();
                const key = `${airline}|${r[2].toUpperCase()}`;
                if (this.rules.has(key)) continue;
                const models = r[3].split('//').map(t => this.byTitle.get(t.trim().toLowerCase()))
                    .filter(m => m && !m.blank && m.airline === airline);
                if (models.length) {
                    this.rules.set(key, models);
                    n++;
                }
            }
        }
        if (n) log.info(`FSLTL rules: ${n} airline+type rules to installed liveries`);
    }

    /**
     * Substitute airlines: { regAirlines(reg), localAirlines() }, each -> Map airline -> weight, or null;
     * airlineTypes(airline) -> Map type -> n of the types the airline was seen flying, or null;
     * localTypes(airline) -> the same at the player's airport (statistics), or null.
     */
    setContext(ctx) {
        this.context = ctx;
    }

    /**
     * Sets m.tail (normalized registration) on registration-named liveries whose airline has a
     * regular livery for the same type. An airline with only registration-named liveries (e.g.
     * one per tail) keeps using them freely.
     */
    markTails() {
        let n = 0;
        for (const list of this.byType.values()) {
            const regular = new Set(list.filter(m => m.airline && !m.blank && !TITLE_REG.test(m.title)).map(m => m.airline));
            for (const m of list) {
                const r = !m.blank && regular.has(m.airline) && TITLE_REG.exec(m.title);
                if (r) {
                    m.tail = normReg(r[1]);
                    n++;
                }
            }
        }
        return n;
    }

    /** The tail-specific livery of `reg` if the list has one, else the list without tail-specific liveries. */
    forReg(list, reg) {
        const r = normReg(reg);
        const own = r ? list.filter(m => m.tail === r) : [];
        return own.length ? own : list.filter(m => !m.tail);
    }

    /** Not blocked, and not blank unless blank liveries are allowed (liveries.allowBlank). */
    usable(m) {
        return !this.blocked.has(m.title) && (!m.blank || this.cfg.liveries?.allowBlank === true);
    }

    /** Rank of a livery's model set in modelPriority (lower = preferred; extraTitles always first). */
    rank(m) {
        if (m.src === 'user') return -1;
        const order = this.cfg.modelPriority ?? ['fsltl', 'aig', 'fstraffic'];
        const i = order.indexOf(m.src);
        return i < 0 ? order.length : i;
    }

    pick(list, key) {
        list = list.filter(m => this.usable(m));
        if (!list.length) return null;
        // several model sets have a fitting livery: only the preferred set's ones
        const best = Math.min(...list.map(m => this.rank(m)));
        list = list.filter(m => this.rank(m) === best);
        return list[hash(key) % list.length];
    }

    /** pick() honouring tail-specific liveries: the aircraft's own one, otherwise only regular ones. */
    pickFor(list, key, reg) {
        return this.pick(this.forReg(list, reg), key) ?? this.pick(list.filter(m => !m.tail), key);
    }

    fromTypes(types, airline, key, reg = null) {
        const all = types.flatMap(t => this.byType.get(t) ?? []);
        if (airline) {
            const m = this.pickFor(all.filter(x => x.airline === airline), key, reg);
            if (m) return m;
        }
        return null;
    }

    /**
     * Some livery of the type when the airline has none of its own: a real airline livery.
     * Blank ones only with liveries.allowBlank, and then only as the last resort.
     */
    anyFromType(type, key) {
        // the simulator's own airline liveries only for their own airline (see substitute); its house
        // liveries are a neutral choice after the traffic packages' airline liveries
        const list = (this.byType.get(type) ?? []).filter(m => !m.tail && !(m.src === 'msfs' && m.airline));
        return this.pick(list.filter(m => !m.blank && m.airline && !NOT_REAL.test(m.title)), key) ??
            this.pick(list.filter(m => !m.blank), key) ?? this.pick(list, key);
    }

    classKey(type, category) {
        const d = this.doc.get(type);
        if (d) {
            if (d.cls.startsWith('H')) return 'H';
            const wtc = d.wtc === 'J' ? 'H' : d.wtc;
            const key = `${d.cls}-${wtc}`;
            return this.cfg.classFallbackTypes[key] ? key : d.cls;
        }
        // no type: guess from ADS-B emitter category
        switch (category) {
            case 'A1': return 'L1P';
            case 'A2': return 'L2T';
            case 'A3': return 'L2J-M';
            case 'A5': return 'L2J-H';
            case 'A7': return 'H';
            default: return 'L2J-M';
        }
    }

    /** Livery of `airline` for `type`: own type, FSLTL rule, related type. { m, how } or null. */
    airlineLivery(airline, type, key, reg) {
        if (!airline || !type) return null;
        let m = this.fromTypes([type], airline, key, reg);
        if (m) return { m, how: m.tail ? 'type+airline+reg' : 'type+airline' };
        const rule = this.rules.get(`${airline}|${type}`);
        if (rule) {
            m = this.pickFor(rule, key, reg);
            if (m) return { m, how: 'fsltl rule' };
        }
        m = this.fromTypes(this.related.get(type) ?? [], airline, key, reg);
        if (m) return { m, how: 'related+airline' };
        return null;
    }

    /**
     * When the aircraft's own airline has no livery (or is unknown): the livery of an airline of
     * the same registration country, else of an airline flying at the player's airport. Weighted
     * by how often each airline was seen; stable per aircraft.
     */
    substitute(flight, type, key) {
        // local airlines: the types they fly at this airport, else anywhere
        const local = a => this.context?.localTypes?.(a) ?? this.context?.airlineTypes?.(a);
        const tries = [
            ['reg country', this.context?.regAirlines?.(flight.reg), a => this.context?.airlineTypes?.(a)],
            ['local', this.context?.localAirlines?.(), local],
        ];
        // first airlines seen with this type, then with this size class, then never seen at all
        for (const tier of ['type', 'class', 'unknown']) {
            for (const [why, airlines, typesOf] of tries) {
                if (!airlines?.size) continue;
                const cands = [];
                for (const [airline, w] of airlines) {
                    if (airline === flight.airline || !(w > 0) || this.flies(airline, type, typesOf(airline)) !== tier) continue;
                    const r = this.airlineLivery(airline, type, key, null);
                    // the simulator's own liveries are few: as a stand-in they almost always put the
                    // aircraft in the colours of a quite different airline (Virgin shown as Iberia)
                    if (r && !NOT_REAL.test(r.m.title) && !r.m.cargo && r.m.src !== 'msfs') cands.push({ ...r, airline, w });
                }
                if (!cands.length) continue;
                let x = (hash(`${key}|sub`) / 4294967296) * cands.reduce((a, c) => a + c.w, 0);
                const c = cands.find(c => (x -= c.w) <= 0) ?? cands[cands.length - 1];
                return { m: c.m, how: `${why} ${c.airline}${tier === 'type' ? '' : ` (${tier})`}` };
            }
        }
        return null;
    }

    /**
     * Does `airline` fly `type`, as far as the live traffic showed: 'type' (that type or a related
     * one), 'class' (another type of the same size class), 'no' (only other classes), 'unknown'.
     * `known`: Map type -> n to judge by (default: all types the airline was seen with).
     */
    flies(airline, type, known = this.context?.airlineTypes?.(airline)) {
        if (!known?.size) return 'unknown';
        if (known.has(type) || (this.related.get(type) ?? []).some(t => known.has(t))) return 'type';
        const cls = this.classOfType(type);
        for (const t of known.keys()) if (this.classOfType(t) === cls) return 'class';
        return 'no';
    }

    /**
     * Type unknown: the airline's own livery on a type it really flies (learned fleet, fitting
     * the ADS-B size category), else on a type of the class. { m, how } or null.
     */
    guessType(flight, key) {
        const airline = flight.airline;
        if (!airline) return null;
        const want = { A1: ['ga', 'bizjet'], A2: ['regional', 'ga', 'bizjet'], A3: ['narrow', 'regional'], A4: ['narrow'], A5: ['heavy'] }[flight.category] ?? null;
        const cands = [];
        for (const [t, n] of this.context?.airlineTypes?.(airline) ?? []) {
            if (want && !want.includes(this.classOfType(t))) continue;
            const r = this.airlineLivery(airline, t, key, flight.reg);
            if (r) cands.push({ ...r, t, w: n });
        }
        if (cands.length) {
            let x = (hash(`${key}|type`) / 4294967296) * cands.reduce((a, c) => a + c.w, 0);
            const c = cands.find(c => (x -= c.w) <= 0) ?? cands[cands.length - 1];
            return { m: c.m, how: `type guess ${c.t} (airline fleet), ${c.how}` };
        }
        const cls = this.classKey(null, flight.category);
        const listed = this.cfg.classFallbackTypes[cls] ?? this.cfg.classFallbackTypes[cls.split('-')[0]] ?? [];
        const sameClass = [...this.byType.keys()].filter(t => !listed.includes(t) && this.classKey(t, null) === cls).sort();
        for (const t of [...listed, ...sameClass]) {
            const r = this.airlineLivery(airline, t, key, flight.reg);
            if (r) return { m: r.m, how: `type guess ${t} (class ${cls}), ${r.how}` };
        }
        return null;
    }

    /**
     * Returns { title, how, guessed } or null if nothing suitable (e.g. helicopter without a
     * mapped model). `guessed`: the type was unknown.
     */
    match(flight) {
        const m = this.matchType(flight);
        if (m && !flight.type) m.guessed = true;
        return m;
    }

    matchType(flight) {
        const type = flight.type?.toUpperCase() ?? null;
        const key = flight.hex;
        const best = t => this.airlineLivery(flight.airline, t, key, flight.reg) ?? this.substitute(flight, t, key);

        if (!type) {
            const g = this.guessType(flight, key);
            if (g) return { title: g.m.title, how: g.how };
        }
        if (type) {
            const r = best(type);
            if (r) return { title: r.m.title, how: r.how };
            let m = this.anyFromType(type, key);
            if (m) return { title: m.title, how: 'type' };
            for (const t of this.related.get(type) ?? []) {
                m = this.anyFromType(t, key);
                if (m) return { title: m.title, how: `related ${t}` };
            }
        }
        const cls = this.classKey(type, flight.category);
        for (const t of this.cfg.classFallbackTypes[cls] ?? this.cfg.classFallbackTypes[cls.split('-')[0]] ?? []) {
            const r = best(t);
            if (r) return { title: r.m.title, how: `class ${cls} -> ${t}, ${r.how}` };
            const m = this.anyFromType(t, key);
            if (m) return { title: m.title, how: `class ${cls} -> ${t}` };
        }
        return null;
    }

    /** Resting pitch (deg, + = nose up) of a model by title; 0 if unknown. */
    staticPitch(title) {
        return this.byTitle.get(title?.toLowerCase())?.staticPitch ?? 0;
    }

    block(title) {
        this.blocked.add(title);
    }

    /** Size class of an ICAO type: heavy | narrow | regional | bizjet | ga | null (helicopter...). */
    classOfType(type) {
        const t = type?.toUpperCase();
        if (!t) return null;
        if (REGIONAL.has(t)) return 'regional';
        if (BIZJET.has(t)) return 'bizjet';
        const d = this.doc.get(t);
        if (!d) return 'narrow';
        const { cls, wtc } = d;
        if (cls.startsWith('H') || cls.startsWith('G') || cls.startsWith('A')) return null;
        if (wtc === 'H' || wtc === 'J') return 'heavy';
        if (cls.endsWith('J')) return wtc === 'L' ? 'bizjet' : 'narrow';
        if (cls === 'L2T' || cls === 'L4T') return wtc === 'L' ? 'ga' : 'regional';
        return 'ga';
    }

    /** Installed types of a size class (see classOfType), e.g. all business jets of the loaded packages. */
    typesOfClass(cls) {
        return [...this.byType.keys()].filter(t => this.classOfType(t) === cls);
    }

    /**
     * A real (not fictional/historical/blank) livery of `airline` for `type`, or for a closely
     * related type of the same airline (e.g. B763 when the statistics say B764). Cached.
     */
    liveryFor(airline, type, seed = '', cargo = false, accept = null) {
        this.liveryCache ??= new Map();
        const key = `${airline}|${type}|${cargo ? 'F' : 'P'}`;
        if (!this.liveryCache.has(key)) {
            // tail-specific (special) schemes and other airlines' colours are never used for parked
            // aircraft; freighter liveries only on cargo ramps, passenger ones only at gates
            const ok = m => m.airline === airline && !m.blank && !m.tail && !m.foreignPaint && !NOT_REAL.test(m.title) && m.cargo === cargo;
            let found = null;
            for (const t of [type, ...(this.related.get(type) ?? [])]) {
                const list = (this.byType.get(t) ?? []).filter(ok);
                if (list.length) {
                    found = { list, type: t };
                    break;
                }
            }
            this.liveryCache.set(key, found);
        }
        const c = this.liveryCache.get(key);
        // accept(m): e.g. only liveries of the brand the stand is for
        const list = c?.list.filter(m => this.usable(m) && (!accept || accept(m)));
        if (!list?.length) return null;
        const m = list[hash(`${key}|${seed}`) % list.length];
        return { title: m.title, type: c.type, airline, parking: m.parking };
    }

    /**
     * Livery for a static (parked) aircraft: one of `types`, preferably of one of the
     * `airlines` (weighted list seen at the airport), never a blank livery if a real one exists.
     * `seed` makes the choice stable for a parking spot. `cargo`: freighter liveries only, else none.
     * `accept(airline, type, livery)`: optional filter (terminal rules of the spot).
     */
    pickStatic(types, airlines, seed, cargo = false, accept = null, typesOf = null) {
        // other airlines' colours: not for airliners (owners' colours on business jets are normal)
        const ok = (m, type) => (!m.foreignPaint || ['ga', 'bizjet'].includes(this.classOfType(type))) && (!accept || accept(m.airline, type, m));
        const fits = m => this.usable(m) && m.cargo === cargo;
        const available = types.filter(t => this.byType.get(t)?.some(fits));
        if (!available.length) return null;
        let h = hash(seed);
        const next = n => {
            h = Math.imul(h ^ (h >>> 15), 2246822519) >>> 0;
            return h % n;
        };
        const ofAirline = (airline, type) => this.byType.get(type).filter(x => x.airline === airline && !x.tail && fits(x) && !NOT_REAL.test(x.title) && ok(x, type));
        for (let attempt = 0; attempt < 6 && airlines.length; attempt++) {
            const airline = airlines[next(airlines.length)];
            if (airline === 'ZZZZ') continue;
            // typesOf(airline): the types it flies at this airport (statistics) - better than what it flies anywhere
            // (Korean Air has A220s at home, none at Frankfurt)
            const known = typesOf?.(airline) ?? undefined;
            const withAirline = available.filter(t => this.flies(airline, t, known) !== 'no' && ofAirline(airline, t).length);
            if (!withAirline.length) continue;
            const type = withAirline[next(withAirline.length)];
            const m = this.pick(ofAirline(airline, type), `${seed}:${attempt}`);
            if (m) return { title: m.title, type, airline, parking: m.parking, how: 'static airline' };
        }
        // no airline match: any real (non-blank) livery of the class that passes the filter
        const start = next(available.length);
        for (let i = 0; i < available.length; i++) {
            const type = available[(start + i) % available.length];
            const list = this.byType.get(type).filter(x => !x.tail && x.cargo === cargo && ok(x, type));
            // real livery first; pick() never returns a blank one unless liveries.allowBlank
            const m = this.pick(list.filter(x => x.airline && !x.blank && !NOT_REAL.test(x.title)), seed) ?? this.pick(list, seed);
            if (m) return { title: m.title, type, airline: m.airline, parking: m.parking, how: 'static any' };
        }
        return null;
    }

    summary() {
        const types = {};
        for (const [t, list] of this.byType) types[t] = list.length;
        const blank = [];
        for (const list of this.byType.values()) for (const m of list) if (m.blank) blank.push(m.title);
        return {
            community: this.community, communityAuto: this.communityAuto, error: this.error, packages: this.packages, liveries: Object.values(types).reduce((a, b) => a + b, 0), types,
            blank: { excluded: this.cfg.liveries?.allowBlank !== true, count: blank.length, sample: blank.slice(0, 50) },
        };
    }
}
