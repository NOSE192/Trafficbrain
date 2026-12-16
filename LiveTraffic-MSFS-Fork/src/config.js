// Loads config.default.json and deep-merges the user's config.json on top of it.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');

function isObj(v) {
    return v && typeof v === 'object' && !Array.isArray(v);
}

function merge(base, over) {
    const out = { ...base };
    for (const [k, v] of Object.entries(over ?? {})) {
        out[k] = isObj(v) && isObj(base[k]) ? merge(base[k], v) : v;
    }
    return out;
}

function readJson(file) {
    try {
        return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^﻿/, ''));
    } catch (e) {
        if (e.code === 'ENOENT') return null;
        throw new Error(`Cannot parse ${file}: ${e.message}`);
    }
}

/** UI / console language: config ui.lang "ru" or "en"; "auto" follows the system locale. */
export function uiLang(cfg) {
    const l = cfg.ui?.lang;
    if (l === 'ru' || l === 'en') return l;
    return /^ru\b/i.test(Intl.DateTimeFormat().resolvedOptions().locale) ? 'ru' : 'en';
}

export function loadConfig() {
    const defaults = readJson(path.join(ROOT, 'config.default.json'));
    const user = readJson(path.join(ROOT, 'config.json')) ?? {};
    return merge(defaults, user);
}
