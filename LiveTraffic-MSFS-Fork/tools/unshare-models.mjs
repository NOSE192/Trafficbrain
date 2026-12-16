// Gives every livery of the given types its own copy of the shared FSLTL model.
//
// FSLTL liveries point to one shared model (model.cfg: normal=..\..\FSLTL_A388\model.rr\x.xml).
// MSFS 2024 keeps one model instance with the textures of the livery loaded first, so e.g. every
// Emirates A380 is drawn in Lufthansa or Korean colours once those were loaded. With its own
// model files each livery is a separate model and keeps its own textures.
//
//   node tools/unshare-models.mjs A388 [B748 ...]   copy the model into each livery of these types
//   node tools/unshare-models.mjs --revert          undo everything (restores layout.json/manifest.json)
//
// Restart MSFS afterwards. An FSLTL update overwrites the package: run the tool again.
import fs from 'node:fs';
import path from 'node:path';
import { loadConfig, ROOT } from '../src/config.js';
import { findCommunityFolder } from '../src/models.js';

const cfg = loadConfig();
const community = cfg.communityFolder || findCommunityFolder();
const pkg = path.join(community, 'fsltl-traffic-base');
const planes = path.join(pkg, 'SimObjects', 'Airplanes');
const backupDir = path.join(ROOT, 'cache', 'unshare-backup');
const stateFile = path.join(backupDir, 'state.json');

const rel = p => path.relative(pkg, p).split(path.sep).join('/');
const fileTime = ms => (BigInt(ms) * 10000n + 116444736000000000n).toString();
const readJson = f => JSON.parse(fs.readFileSync(f, 'utf8'));
// layout.json dates exceed 2^53: keep them as raw digits
const writeLayout = (file, layout) => fs.writeFileSync(file,
    JSON.stringify(layout, (k, v) => (k === 'date' ? `@@${v}@@` : v), 4).replace(/"@@(\d+)@@"/g, '$1'));
const readLayout = file => JSON.parse(fs.readFileSync(file, 'utf8').replace(/("date":\s*)(\d+)/g, '$1"$2"'));

function typeOf(folder) {
    try {
        const m = /icao_type_designator\s*=\s*"?([A-Z0-9]+)/i.exec(fs.readFileSync(path.join(folder, 'aircraft.cfg'), 'latin1'));
        return m?.[1].toUpperCase() ?? null;
    } catch {
        return null;
    }
}

function writeManifestSize(layout) {
    const mf = path.join(pkg, 'manifest.json');
    const text = fs.readFileSync(mf, 'utf8');
    const total = layout.content.reduce((a, e) => a + e.size, 0);
    fs.writeFileSync(mf, text.replace(/("total_package_size"\s*:\s*")\d+(")/, `$1${String(total).padStart(20, '0')}$2`));
}

function revert() {
    if (!fs.existsSync(stateFile)) return console.log('Nothing to revert.');
    const state = readJson(stateFile);
    for (const c of state.cfgs) fs.writeFileSync(path.join(pkg, c.path), c.text, 'latin1');
    for (const f of state.added) fs.rmSync(path.join(pkg, f), { force: true });
    fs.copyFileSync(path.join(backupDir, 'layout.json'), path.join(pkg, 'layout.json'));
    fs.copyFileSync(path.join(backupDir, 'manifest.json'), path.join(pkg, 'manifest.json'));
    fs.rmSync(backupDir, { recursive: true });
    console.log(`Reverted ${state.cfgs.length} liveries, removed ${state.added.length} files. Restart MSFS.`);
}

function unshare(types) {
    const state = fs.existsSync(stateFile) ? readJson(stateFile) : { cfgs: [], added: [] };
    if (!fs.existsSync(stateFile)) {
        fs.mkdirSync(backupDir, { recursive: true });
        fs.copyFileSync(path.join(pkg, 'layout.json'), path.join(backupDir, 'layout.json'));
        fs.copyFileSync(path.join(pkg, 'manifest.json'), path.join(backupDir, 'manifest.json'));
    }
    const layout = readLayout(path.join(pkg, 'layout.json'));
    const byPath = new Map(layout.content.map(e => [e.path.toLowerCase(), e]));
    const now = fileTime(Date.now());
    const setEntry = (file) => {
        const p = rel(file);
        const size = fs.statSync(file).size;
        const e = byPath.get(p.toLowerCase());
        if (e) {
            e.size = size;
            e.date = now;
        } else {
            const n = { path: p, size, date: now };
            layout.content.push(n);
            byPath.set(p.toLowerCase(), n);
        }
    };
    let done = 0;
    for (const ent of fs.readdirSync(planes, { withFileTypes: true })) {
        if (!ent.isDirectory()) continue;
        const folder = path.join(planes, ent.name);
        if (!types.has(typeOf(folder))) continue;
        for (const m of fs.readdirSync(folder, { withFileTypes: true })) {
            if (!m.isDirectory() || !/^model/i.test(m.name)) continue;
            const mdir = path.join(folder, m.name);
            const cfgName = fs.readdirSync(mdir).find(f => f.toLowerCase() === 'model.cfg');
            if (!cfgName) continue;
            const cfgPath = path.join(mdir, cfgName);
            const text = fs.readFileSync(cfgPath, 'latin1');
            // only models pointing into another folder are shared
            const ref = /^(\s*normal\s*=\s*)(\.\.[\\/][^\r\n;]+?)\s*$/im.exec(text);
            if (!ref) continue;
            const xml = path.resolve(mdir, ref[2].trim().replace(/\\/g, '/'));
            const src = path.dirname(xml);
            if (!fs.existsSync(xml)) {
                console.warn(`skip ${rel(mdir)}: ${ref[2]} not found`);
                continue;
            }
            for (const f of fs.readdirSync(src)) {
                if (f.toLowerCase() === 'model.cfg') continue;
                const dst = path.join(mdir, f);
                if (!fs.existsSync(dst)) {
                    fs.copyFileSync(path.join(src, f), dst);
                    state.added.push(rel(dst));
                }
                setEntry(dst);
            }
            state.cfgs.push({ path: rel(cfgPath), text });
            fs.writeFileSync(cfgPath, text.replace(ref[0], `${ref[1]}${path.basename(xml)}`), 'latin1');
            setEntry(cfgPath);
            console.log(`${rel(mdir)} <- ${rel(src)}`);
            done++;
        }
    }
    writeLayout(path.join(pkg, 'layout.json'), layout);
    writeManifestSize(layout);
    fs.writeFileSync(stateFile, JSON.stringify(state, null, 1));
    console.log(`${done} liveries now have their own model. Restart MSFS.`);
}

const args = process.argv.slice(2);
if (args.includes('--revert')) revert();
else if (!args.length) console.log('usage: node tools/unshare-models.mjs <ICAO type> ... | --revert');
else unshare(new Set(args.map(a => a.toUpperCase())));
