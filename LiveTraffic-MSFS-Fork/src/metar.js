// QNH from the nearest METAR (aviationweather.gov), like LiveTraffic does.
// MSFS's SEA LEVEL PRESSURE simvar turned out to always report 1013.25 hPa,
// which put traffic up to a few hundred feet off near the ground.
import { log } from './log.js';
import { diag } from './diag.js';
import { distanceM } from './geo.js';
import { USER_AGENT } from './sources/source.js';

const REFRESH_MS = 10 * 60 * 1000;
const MOVE_REFRESH_M = 50000;

export class Qnh {
    constructor() {
        this.value = null;
        this.station = null;
        this.at = 0;
        this.center = null;
        this.busy = false;
    }

    /** Returns the current QNH in hPa (1013.25 if unknown) and refreshes in the background. */
    get(center) {
        if (center && !this.busy) {
            const moved = this.center ? distanceM(this.center.lat, this.center.lon, center.lat, center.lon) : Infinity;
            if (Date.now() - this.at > REFRESH_MS || moved > MOVE_REFRESH_M) this.refresh(center);
        }
        return this.value ?? 1013.25;
    }

    async refresh(center) {
        this.busy = true;
        this.center = { lat: center.lat, lon: center.lon };
        this.at = Date.now();
        try {
            const d = 1.0;
            const bbox = [center.lat - d, center.lon - d, center.lat + d, center.lon + d].map(v => v.toFixed(2)).join(',');
            const res = await fetch(`https://aviationweather.gov/api/data/metar?format=json&bbox=${bbox}`, {
                headers: { 'User-Agent': USER_AGENT },
                signal: AbortSignal.timeout(15000),
            });
            if (!res.ok) throw new Error(`HTTP ${res.status}`);
            const list = await res.json();
            let best = null;
            for (const m of list) {
                if (typeof m.altim !== 'number' || typeof m.lat !== 'number') continue;
                const dist = distanceM(center.lat, center.lon, m.lat, m.lon);
                if (!best || dist < best.dist) best = { ...m, dist };
            }
            if (best) {
                const qnh = best.altim < 40 ? best.altim * 33.8639 : best.altim; // inHg -> hPa if needed
                if (this.station !== best.icaoId || Math.abs((this.value ?? 0) - qnh) >= 1) {
                    log.info(`QNH ${qnh.toFixed(0)} hPa from ${best.icaoId} (${(best.dist / 1852).toFixed(0)} NM)`);
                }
                this.value = qnh;
                this.station = best.icaoId;
                diag.write('sim', { ev: 'qnh', qnh, station: best.icaoId, distNm: best.dist / 1852, raw: best.rawOb });
            } else {
                diag.write('anomalies', { kind: 'qnh-missing', note: 'no METAR with altimeter nearby', center });
            }
        } catch (e) {
            this.at = Date.now() - REFRESH_MS + 60000; // retry in a minute
            log.warn(`METAR: ${e.message}`);
            diag.write('anomalies', { kind: 'qnh-error', message: e.message });
        } finally {
            this.busy = false;
        }
    }
}
