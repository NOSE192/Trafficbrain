// Base class for a polling traffic source with back-off on errors.
import { log } from '../log.js';

export const USER_AGENT = 'livetraffic-msfs/0.1 (personal flight-sim use)';

const MAX_BACKOFF_MS = 120000;

/** Short human-readable reason of a failed request (HTTP status, timeout, network error code). */
export function errorText(e) {
    if (e?.name === 'TimeoutError' || e?.name === 'AbortError') return 'timeout';
    if (e?.status) return e.message;
    const code = e?.cause?.code ?? e?.code;
    return code ? `${e.message} (${code})` : e?.message ?? String(e);
}

/**
 * A normalized position record, as produced by every source:
 * { hex, t, lat, lon, altBaroFt, altGeomFt, onGround, gsKt, track, vsFpm,
 *   callsign, reg, type, category, source }
 * Any field other than hex/t/lat/lon/onGround may be null.
 */
export class Source {
    constructor(name, intervalSec) {
        this.name = name;
        this.baseInterval = intervalSec * 1000;
        this.interval = this.baseInterval;
        this.nextAt = 0;
        this.busy = false;
        this.lastCount = 0;
        this.errors = 0;
        this.lastError = null; // text of the last failure, kept until the next success
        this.lastOkAt = 0; // Date.now() of the last successful response
        this.failingSince = 0; // Date.now() of the first failure in the current series
        this.suspendedUntil = 0; // switched off for a while (failing long while others work)
    }

    /**
     * Called by the scheduler. Returns null if it's not time yet, else
     * { recs } on success or { error } on failure.
     */
    async poll(center, radiusNm) {
        const now = Date.now();
        if (this.busy || now < this.nextAt) return null;
        this.busy = true;
        this.nextAt = now + this.interval;
        try {
            const recs = await this.fetch(center, radiusNm);
            this.lastCount = recs.length;
            this.recovered = this.errors > 0;
            this.errors = 0;
            this.lastError = null;
            this.failingSince = 0;
            this.lastOkAt = Date.now();
            this.interval = this.baseInterval;
            this.nextAt = now + this.interval; // not the back-off pause set when the request started
            return { recs };
        } catch (e) {
            this.errors++;
            this.lastCount = 0;
            this.lastError = errorText(e);
            this.failingSince ||= now;
            this.interval = Math.min(this.baseInterval * 2 ** this.errors, MAX_BACKOFF_MS);
            this.nextAt = Date.now() + this.interval;
            log.warn(`${this.name}: ${this.lastError} - next try in ${Math.round(this.interval / 1000)}s`);
            return { error: this.lastError };
        } finally {
            this.busy = false;
        }
    }

    /** Switch the source off for `ms` (the next poll happens after that). */
    suspend(ms) {
        this.suspendedUntil = Date.now() + ms;
        this.nextAt = Math.max(this.nextAt, this.suspendedUntil);
    }

    get suspended() {
        return Date.now() < this.suspendedUntil;
    }

    /** For the window and the logs. */
    info() {
        const now = Date.now();
        return {
            name: this.name, count: this.lastCount, errors: this.errors, error: this.lastError,
            okAgoSec: this.lastOkAt ? Math.round((now - this.lastOkAt) / 1000) : null,
            failingSec: this.failingSince ? Math.round((now - this.failingSince) / 1000) : null,
            nextInSec: Math.max(0, Math.ceil((this.nextAt - now) / 1000)),
            suspendedSec: this.suspended ? Math.ceil((this.suspendedUntil - now) / 1000) : null,
        };
    }

    async getJson(url, headers = {}) {
        const res = await fetch(url, {
            headers: { 'User-Agent': USER_AGENT, Accept: 'application/json', ...headers },
            signal: AbortSignal.timeout(15000),
        });
        if (!res.ok) {
            const e = new Error(`HTTP ${res.status}${res.statusText ? ` ${res.statusText}` : ''}`);
            e.status = res.status;
            throw e;
        }
        return res.json();
    }
}

export const num = v => (typeof v === 'number' && Number.isFinite(v) ? v : null);

export function cleanStr(v) {
    const s = typeof v === 'string' ? v.trim() : '';
    return s || null;
}
