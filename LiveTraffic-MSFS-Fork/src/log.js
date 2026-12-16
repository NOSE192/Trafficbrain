// Logger: console + main.log in the diagnostic session folder.
// The file always receives every level including debug; the console shows debug only if enabled.
import fs from 'node:fs';
import path from 'node:path';

let stream = null;
let debugEnabled = false;

export function initLog(dir, debug) {
    debugEnabled = !!debug;
    stream = fs.createWriteStream(path.join(dir, 'main.log'), { flags: 'a' });
}

function write(level, args) {
    const ts = new Date().toTimeString().substring(0, 8);
    const msg = args.map(a => (a instanceof Error ? a.stack : typeof a === 'object' ? JSON.stringify(a) : String(a))).join(' ');
    const line = `${ts} ${level} ${msg}`;
    if (level !== 'DBG' || debugEnabled) {
        console.log(line);
        recent.push(line);
        if (recent.length > 400) recent.shift();
    }
    stream?.write(line + '\n');
}

const recent = [];

/** Last console lines, for the UI. */
export function recentLines() {
    return recent.slice();
}

export const log = {
    info: (...a) => write('INF', a),
    warn: (...a) => write('WRN', a),
    error: (...a) => write('ERR', a),
    debug: (...a) => write('DBG', a),
};
