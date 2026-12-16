// Start with the simulator: an entry for "LiveTraffic MSFS.exe" in the EXE.xml of each installed MSFS
// (2020/2024, Steam and MS Store). MSFS starts the programs listed there when it starts.
// Other entries in the file are kept as they are; before the first change a backup EXE.xml.livetraffic.bak is made.
import fs from 'node:fs';
import path from 'node:path';
import { ROOT } from './config.js';

const NAME = 'LiveTraffic MSFS';
const EXE = path.join(ROOT, 'LiveTraffic MSFS.exe');
const MODES = ['browser', 'app', 'none'];

/** Folders of the installed simulators (the folder with UserCfg.opt is where EXE.xml belongs). */
function sims() {
    const appdata = process.env.APPDATA ?? '';
    const local = process.env.LOCALAPPDATA ?? '';
    return [
        { id: 'msfs2024-steam', label: 'MSFS 2024 (Steam)', dir: path.join(appdata, 'Microsoft Flight Simulator 2024') },
        { id: 'msfs2024-store', label: 'MSFS 2024 (MS Store)', dir: path.join(local, 'Packages', 'Microsoft.Limitless_8wekyb3d8bbwe', 'LocalCache') },
        { id: 'msfs2020-steam', label: 'MSFS 2020 (Steam)', dir: path.join(appdata, 'Microsoft Flight Simulator') },
        { id: 'msfs2020-store', label: 'MSFS 2020 (MS Store)', dir: path.join(local, 'Packages', 'Microsoft.FlightSimulator_8wekyb3d8bbwe', 'LocalCache') },
    ].filter(s => fs.existsSync(path.join(s.dir, 'UserCfg.opt')));
}

const esc = s => s.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
// our <Launch.Addon> block (with its indentation and line break)
const OURS = /[ \t]*<Launch\.Addon>(?:(?!<\/Launch\.Addon>)[\s\S])*?<Name>\s*LiveTraffic MSFS\s*<\/Name>[\s\S]*?<\/Launch\.Addon>[ \t]*\r?\n?/gi;

/** The file as text; windows-1252 files are read byte for byte (latin1) so nothing changes on writing. */
function readXml(file) {
    const buf = fs.readFileSync(file);
    const head = buf.subarray(0, 200).toString('latin1');
    const utf8 = !/encoding\s*=\s*["'](windows-1252|iso-8859-1)/i.test(head);
    let text = buf.toString(utf8 ? 'utf8' : 'latin1');
    if (utf8) text = text.replace(/^﻿/, '');
    return { text, utf8 };
}

function writeXml(file, text, utf8) {
    // a path with characters outside windows-1252 (Cyrillic etc.): the file becomes UTF-8
    if (!utf8 && /[^\x00-\xff]/.test(text)) {
        text = text.replace(/(encoding\s*=\s*["'])[^"']*/i, '$1UTF-8');
        utf8 = true;
    }
    const bak = file.replace(/\.xml$/i, '.xml.livetraffic.bak');
    if (fs.existsSync(file) && !fs.existsSync(bak)) fs.copyFileSync(file, bak);
    fs.writeFileSync(file, Buffer.from(text, utf8 ? 'utf8' : 'latin1'));
}

function entry(mode, eol) {
    return [
        '  <Launch.Addon>',
        `    <Name>${NAME}</Name>`,
        '    <Disabled>False</Disabled>',
        '    <ManualLoad>False</ManualLoad>',
        `    <Path>${esc(EXE)}</Path>`,
        `    <CommandLine>${mode}</CommandLine>`,
        '    <NewConsole>True</NewConsole>',
        '  </Launch.Addon>',
    ].join(eol) + eol;
}

/** { sims: [{id, label, file, enabled, path}], enabled, mode } - enabled when every found simulator has the entry. */
export function autostartStatus() {
    const list = sims().map(s => {
        const file = path.join(s.dir, 'EXE.xml');
        let block = null;
        try {
            block = readXml(file).text.match(OURS)?.[0] ?? null;
        } catch {
            // no EXE.xml yet
        }
        const p = block && /<Path>([^<]*)<\/Path>/i.exec(block)?.[1];
        const mode = block && /<CommandLine>([^<]*)<\/CommandLine>/i.exec(block)?.[1]?.trim();
        const disabled = block && /<Disabled>\s*True/i.test(block);
        return { id: s.id, label: s.label, file, enabled: !!block && !disabled, path: p ?? null, mode: mode ?? null,
            // the entry points to another copy of the program
            otherCopy: !!p && path.resolve(p.replace(/&amp;/g, '&')).toLowerCase() !== EXE.toLowerCase() };
    });
    return { sims: list, enabled: list.length > 0 && list.every(s => s.enabled), exe: EXE, exeFound: fs.existsSync(EXE) };
}

/**
 * Adds (on) or removes (off) the entry in every found EXE.xml. mode: window to open (browser | app | none).
 * Returns the new status, or { error } when no simulator was found or a file could not be written.
 */
export function setAutostart(on, mode = 'app') {
    if (!MODES.includes(mode)) mode = 'app';
    const found = sims();
    if (!found.length) return { error: 'no-sim' };
    if (on && !fs.existsSync(EXE)) return { error: 'no-exe' };
    const errors = [];
    for (const s of found) {
        const file = path.join(s.dir, 'EXE.xml');
        try {
            let text, utf8;
            if (fs.existsSync(file)) ({ text, utf8 } = readXml(file));
            else if (!on) continue;
            else {
                text = '<?xml version="1.0" encoding="UTF-8"?>\n<SimBase.Document Type="Launch" version="1,0">\n  <Descr>Launch</Descr>\n'
                    + '  <Filename>EXE.xml</Filename>\n  <Disabled>False</Disabled>\n  <Launch.ManualLoad>False</Launch.ManualLoad>\n</SimBase.Document>\n';
                utf8 = true;
            }
            const eol = text.includes('\r\n') ? '\r\n' : '\n';
            let next = text.replace(OURS, '');
            if (on) {
                const end = next.search(/<\/SimBase\.Document>/i);
                if (end < 0) throw new Error('not an EXE.xml (no </SimBase.Document>)');
                // the closing tag on a line of its own
                const before = next.slice(0, end).replace(/[ \t]*$/, '');
                next = before + (/\n$/.test(before) ? '' : eol) + entry(mode, eol) + next.slice(end);
            }
            if (next !== text) writeXml(file, next, utf8);
        } catch (e) {
            errors.push(`${s.label}: ${e.message}`);
        }
    }
    return errors.length ? { error: errors.join('; '), ...autostartStatus() } : autostartStatus();
}

/**
 * "Start with the simulator" was turned on in another copy of the program (usually the previous version
 * in another folder): the simulator would keep starting that one, and this one then only found it running.
 * The entry is moved to this copy when the other one is gone or older. Returns the labels changed, or [].
 */
export function adoptAutostart(version) {
    const st = autostartStatus();
    const other = st.sims.filter(s => s.enabled && s.otherCopy);
    if (!other.length || !fs.existsSync(EXE)) return [];
    const older = other.every(s => {
        const dir = path.dirname(s.path.replace(/&amp;/g, '&'));
        try {
            const v = JSON.parse(fs.readFileSync(path.join(dir, 'package.json'), 'utf8')).version;
            const n = x => String(x).split('.').map(Number);
            const [a, b] = [n(v), n(version)];
            for (let i = 0; i < 3; i++) if ((a[i] ?? 0) !== (b[i] ?? 0)) return (a[i] ?? 0) < (b[i] ?? 0);
            return false;
        } catch {
            return true; // that folder is gone
        }
    });
    if (!older) return [];
    const r = setAutostart(true, other[0].mode ?? 'app');
    return r.error ? [] : other.map(s => s.label);
}
