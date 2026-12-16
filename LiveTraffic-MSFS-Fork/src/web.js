// Local UI server (127.0.0.1 only); opens the UI in a separate app window or the default browser.
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';
import { spawn, execFile } from 'node:child_process';
import { ROOT } from './config.js';
import { log, recentLines } from './log.js';
import { diag } from './diag.js';
import { checkCommunityFolder } from './models.js';
import { autostartStatus, setAutostart } from './autostart.js';

const MIME = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.svg': 'image/svg+xml' };

const PORT_FILE = path.join(ROOT, 'cache', 'ui-port.txt'); // the port in use, for a second start (findRunning)
const PORT_TRIES = 10; // the configured port and the next ones

/** Settings that only take effect after a restart. */
export const RESTART_KEYS = ['bufferDelaySec', 'sources', 'fetchRadiusNm', 'classFallbackTypes', 'aircraftDbCsv', 'ui'];
/** Settings after which the models are loaded again (no restart needed). */
const MODEL_KEYS = ['communityFolder', 'modelPackages', 'modelSources', 'modelPriority', 'modelFolders', 'extraTitles'];

const POWERSHELL = path.join(process.env.WINDIR ?? 'C:\Windows', 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe');

function powershell(args, { timeout = 0, env = {} } = {}) {
    return new Promise(resolve => {
        execFile(POWERSHELL, ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', ...args], { windowsHide: true, timeout, env: { ...process.env, ...env } },
            (err, stdout, stderr) => resolve({ err, out: String(stdout).trim(), errText: String(stderr).trim() }));
    });
}

/** Windows folder dialog (on top of the window), returns the chosen folder or null. */
async function pickFolder(start) {
    const script = `
Add-Type -AssemblyName System.Windows.Forms
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$owner = New-Object System.Windows.Forms.Form -Property @{ TopMost = $true; ShowInTaskbar = $false; WindowState = 'Minimized' }
$d = New-Object System.Windows.Forms.FolderBrowserDialog
$d.Description = $env:LT_PICK_TITLE
$d.ShowNewFolderButton = $false
if ($env:LT_PICK_START -and (Test-Path $env:LT_PICK_START)) { $d.SelectedPath = $env:LT_PICK_START }
if ($d.ShowDialog($owner) -eq 'OK') { $d.SelectedPath }`;
    const r = await powershell(['-STA', '-Command', script], { env: { LT_PICK_START: start ?? '', LT_PICK_TITLE: 'MSFS Community' } });
    if (r.err) log.warn(`Folder dialog: ${r.errText || r.err.message}`);
    return r.out || null;
}

function isObj(v) {
    return v && typeof v === 'object' && !Array.isArray(v);
}

function merge(base, over) {
    const out = { ...base };
    for (const [k, v] of Object.entries(over ?? {})) out[k] = isObj(v) && isObj(base[k]) ? merge(base[k], v) : v;
    return out;
}

/** Copies values of `src` into `dst` in place (so modules holding cfg see the change). */
function assignDeep(dst, src) {
    for (const [k, v] of Object.entries(src)) {
        if (isObj(v) && isObj(dst[k])) assignDeep(dst[k], v);
        else dst[k] = v;
    }
}

function readBody(req) {
    return new Promise((resolve, reject) => {
        let b = '';
        req.on('data', c => {
            b += c;
            if (b.length > 1e6) req.destroy();
        });
        req.on('end', () => {
            try {
                resolve(b ? JSON.parse(b) : {});
            } catch (e) {
                reject(e);
            }
        });
    });
}

/**
 * app: { cfg, defaults, state(), airportGeometry(icao), mark(note), removeAll(), setPaused(bool),
 *        flightAction({hex, action: hide|show|delete|restore}), reserveParking(), reserveMine() }
 */
export function startWeb(app) {
    const basePort = app.cfg.ui?.port ?? 42901;
    let port = basePort;
    unblockAppFiles();
    const uiDir = path.join(ROOT, 'ui');
    const server = http.createServer(async (req, res) => {
        const url = new URL(req.url, 'http://x');
        const json = (obj, code = 200) => {
            res.writeHead(code, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store' });
            res.end(JSON.stringify(obj));
        };
        try {
            if (url.pathname.startsWith('/api/')) {
                const route = `${req.method} ${url.pathname}`;
                if (route === 'GET /api/state') return json(app.state());
                // a second start of the program asks this one who it is and to show its window
                if (route === 'GET /api/instance') return json({ root: ROOT, version: app.version, pid: process.pid, window: app.cfg.ui?.window ?? null });
                if (route === 'POST /api/window') {
                    const body = await readBody(req);
                    const mode = ['app', 'browser'].includes(body.mode) ? body.mode : app.cfg.ui?.window === 'browser' ? 'browser' : 'app';
                    openWindow(mode, { focus: true });
                    return json({ ok: true, mode });
                }
                if (route === 'GET /api/log') return json({ lines: recentLines() });
                if (route === 'GET /api/config') {
                    const userFile = path.join(ROOT, 'config.json');
                    const user = fs.existsSync(userFile) ? JSON.parse(fs.readFileSync(userFile, 'utf8').replace(/^﻿/, '')) : {};
                    return json({ effective: app.cfg, user, defaults: app.defaults, restartKeys: RESTART_KEYS });
                }
                if (route === 'POST /api/config') {
                    const body = await readBody(req);
                    const userFile = path.join(ROOT, 'config.json');
                    const user = fs.existsSync(userFile) ? JSON.parse(fs.readFileSync(userFile, 'utf8').replace(/^﻿/, '')) : {};
                    const next = merge(user, body);
                    fs.writeFileSync(userFile, JSON.stringify(next, null, 2) + '\n');
                    assignDeep(app.cfg, body);
                    // ui.lang alone applies at once (the page reloads)
                    const langOnly = isObj(body.ui) && Object.keys(body.ui).join() === 'lang';
                    const restart = Object.keys(body).filter(k => RESTART_KEYS.includes(k) && !(k === 'ui' && langOnly));
                    // models (Community folder, model sets) are loaded again at once
                    if (Object.keys(body).some(k => MODEL_KEYS.includes(k))) app.reloadModels?.();
                    log.info(`Settings saved from the UI: ${Object.keys(body).join(', ')}${restart.length ? ' (restart needed for ' + restart.join(', ') + ')' : ''}`);
                    diag.write('sim', { ev: 'config-changed', changes: body, restart });
                    return json({ ok: true, restart });
                }
                if (route === 'POST /api/pick-folder') {
                    const body = await readBody(req);
                    const dir = await pickFolder(String(body.start ?? ''));
                    if (!dir) return json({ cancelled: true });
                    return json({ path: dir, ...checkCommunityFolder(dir) });
                }
                if (route === 'POST /api/check-folder') {
                    const body = await readBody(req);
                    return json(checkCommunityFolder(String(body.path ?? '')));
                }
                if (route === 'GET /api/autostart') return json(autostartStatus());
                if (route === 'POST /api/autostart') {
                    const body = await readBody(req);
                    // the window that opens when the simulator starts the program: the current one
                    const r = setAutostart(!!body.enabled, body.mode ?? app.cfg.ui?.window);
                    if (r.error) log.warn(`Start with the simulator: ${r.error}`);
                    else log.info(`Start with the simulator: ${body.enabled ? 'on' : 'off'} (${r.sims.map(s => s.label).join(', ')})`);
                    return json(r);
                }
                if (route === 'POST /api/reload-models') return json(app.reloadModels?.() ?? { error: 'not available' });
                if (route === 'POST /api/mark') {
                    const body = await readBody(req);
                    return json({ ok: true, mark: app.mark(String(body.note ?? '')) });
                }
                if (route === 'POST /api/remove-all') {
                    app.removeAll();
                    return json({ ok: true });
                }
                if (route === 'POST /api/pause') {
                    const body = await readBody(req);
                    app.setPaused(!!body.paused);
                    return json({ ok: true });
                }
                if (route === 'POST /api/flight') return json(app.flightAction(await readBody(req)));
                if (route === 'POST /api/parking') return json(app.reserveParking(await readBody(req)));
                if (route === 'POST /api/parking/mine') return json(app.reserveMine());
                if (route === 'POST /api/open-logs') {
                    spawn('explorer.exe', [diag.dir], { detached: true, stdio: 'ignore' }).unref();
                    return json({ ok: true });
                }
                const m = /^GET \/api\/airport\/([A-Z0-9-]+)$/.exec(route);
                if (m) return json(app.airportGeometry(m[1]) ?? { error: 'not loaded' }, 200);
                return json({ error: 'not found' }, 404);
            }
            // static files
            const rel = url.pathname === '/' ? 'index.html' : url.pathname.slice(1);
            const file = path.normalize(path.join(uiDir, rel));
            if (!file.startsWith(uiDir) || !fs.existsSync(file)) {
                res.writeHead(404);
                return res.end('not found');
            }
            res.writeHead(200, { 'Content-Type': MIME[path.extname(file)] ?? 'application/octet-stream', 'Cache-Control': 'no-store' });
            // the page gets the configured language (ru / en / auto) for ui/i18n.js
            if (rel === 'index.html') return res.end(fs.readFileSync(file, 'utf8').replace('data-lang=""', `data-lang="${app.cfg.ui?.lang ?? 'auto'}"`));
            fs.createReadStream(file).pipe(res);
        } catch (e) {
            log.warn(`UI request ${req.url}: ${e.message}`);
            json({ error: e.message }, 500);
        }
    });
    // The port may be taken by another program, or reserved by Windows (Hyper-V / WSL / Docker reserve
    // port ranges: EACCES). Then the server never started and no window opened - so the next ports are tried.
    server.on('error', e => {
        if ((e.code === 'EADDRINUSE' || e.code === 'EACCES') && port < basePort + PORT_TRIES - 1) {
            log.warn(`UI port ${port}: ${e.code === 'EACCES' ? 'reserved by Windows' : 'in use'} - trying ${port + 1}`);
            port++;
            server.listen(port, '127.0.0.1');
            return;
        }
        log.warn(`UI server: ${e.message} - no window. Set another "ui": { "port": ... } in config.json`);
    });
    server.on('listening', () => {
        uiUrl = `http://127.0.0.1:${port}/`;
        log.info(`Window: ${uiUrl}`);
        try {
            fs.mkdirSync(path.dirname(PORT_FILE), { recursive: true });
            fs.writeFileSync(PORT_FILE, String(port));
        } catch {
            // only a hint for a second start
        }
        openWindow(app.cfg.ui?.window);
    });
    server.listen(port, '127.0.0.1');
    return server;
}

/**
 * Ports a running copy may answer on: the configured one first, then the one the last start really
 * used (it may have moved on, see startWeb), then the following ones.
 */
export function candidatePorts(cfgPort = 42901) {
    const out = [cfgPort];
    try {
        const p = Number(fs.readFileSync(PORT_FILE, 'utf8').trim());
        if (Number.isInteger(p) && p > 0) out.push(p);
    } catch {
        // never started yet
    }
    for (let p = cfgPort + 1; p < cfgPort + PORT_TRIES; p++) out.push(p);
    return [...new Set(out)];
}

/**
 * Removes the "downloaded from the internet" mark (Zone.Identifier stream) from the window's exe and
 * DLLs. Unpacked from the release ZIP with Windows Explorer they carry it, and .NET Framework then
 * refused to load the WebView2 DLLs (the exe now loads them anyway - this is for older ones too).
 */
function unblockAppFiles() {
    const files = [APP_EXE, ...['Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll', 'WebView2Loader.dll'].map(f => path.join(ROOT, 'app', f))];
    for (const f of files) {
        try {
            fs.unlinkSync(`${f}:Zone.Identifier`);
            log.info(`Unblocked ${path.relative(ROOT, f)} (downloaded-file mark removed)`);
        } catch {
            // not marked (or not NTFS)
        }
    }
}

let uiUrl = null;
let appWindow = null; // the program window while it is open
const APP_EXE = path.join(ROOT, 'LiveTraffic MSFS.exe');

/**
 * Opens the UI: 'app' - separate window ("LiveTraffic MSFS.exe" --window, WebView2), 'browser' - a tab
 * in the default browser, 'none' - nothing. Closing the app window leaves the program running.
 * (Edge in app mode is not used: with its own profile it imported the user's Chrome data.)
 */
export function openWindow(mode = 'browser', { focus = false } = {}) {
    if (!uiUrl || mode === 'none') return;
    if (mode !== 'app') return openBrowser();
    if (appWindow) {
        // asked again (second start of the program): bring it to the front
        if (focus) focusWindow(appWindow.pid);
        return log.info('The window is already open');
    }
    if (!fs.existsSync(APP_EXE)) {
        log.warn(`${path.relative(ROOT, APP_EXE)} not found - opening the browser instead`);
        return openBrowser();
    }
    try {
        const p = spawn(APP_EXE, ['--window', uiUrl, '--parent', String(process.pid)], { stdio: 'ignore' });
        appWindow = p;
        const startedAt = Date.now();
        p.on('error', e => {
            appWindow = null;
            log.warn(`Could not start the app window (${e.message}) - opening the browser instead`);
            openBrowser();
        });
        p.on('exit', code => {
            appWindow = null;
            if (code === 2) {
                log.warn('WebView2 Runtime is not installed - opening the browser instead. Install it: https://go.microsoft.com/fwlink/p/?LinkId=2124703');
                openBrowser();
            } else if (code !== 0 && code !== null) {
                // 3: WebView2 could not start; anything else: the window crashed (window.log in app\data or
                // %LOCALAPPDATA%\LiveTraffic MSFS tells why)
                log.warn(`The app window could not start (code ${code}${Date.now() - startedAt > 15000 ? ', after it was open' : ''}) - opening the browser instead`);
                openBrowser();
            } else {
                log.info('Window closed - LiveTraffic keeps running. Type w + Enter to open it again (Ctrl+C to quit)');
            }
        });
    } catch (e) {
        appWindow = null;
        log.warn(`Could not start the app window (${e.message}) - opening the browser instead`);
        openBrowser();
    }
}

function openBrowser() {
    openUrl(uiUrl);
}

/** Opens a URL in the default browser; explorer.exe when cmd's start fails. */
export function openUrl(url) {
    const fallback = () => {
        try {
            spawn('explorer.exe', [url], { detached: true, stdio: 'ignore' }).unref();
        } catch (e) {
            log.warn(`Could not open the browser (${e.message}) - open ${url} yourself`);
        }
    };
    try {
        const p = spawn('cmd.exe', ['/c', 'start', '', url], { detached: true, stdio: 'ignore', windowsHide: true });
        p.on('error', fallback);
        p.on('exit', code => {
            if (code) fallback();
        });
        p.unref();
    } catch {
        fallback();
    }
}

/** Brings the window of a process to the front (Windows keeps it behind when another program asks). */
function focusWindow(pid) {
    const script = `$s = New-Object -ComObject WScript.Shell; [void]$s.AppActivate(${Number(pid)})`;
    powershell(['-Command', script], { timeout: 5000 });
}
