// Sources that serve readsb/tar1090-style JSON: adsb.fi open data and adsb.lol.
import { Source, num, cleanStr } from './source.js';
import { nowSec } from '../clock.js';

const ENDPOINTS = {
    adsbfi: {
        label: 'adsb.fi',
        url: (lat, lon, nm) => `https://opendata.adsb.fi/api/v2/lat/${lat.toFixed(4)}/lon/${lon.toFixed(4)}/dist/${nm}`,
        maxNm: 250,
    },
    adsblol: {
        label: 'adsb.lol',
        url: (lat, lon, nm) => `https://api.adsb.lol/v2/point/${lat.toFixed(4)}/${lon.toFixed(4)}/${nm}`,
        maxNm: 250,
    },
};

export class ReadsbSource extends Source {
    constructor(id, cfg) {
        const ep = ENDPOINTS[id];
        super(ep.label, cfg.intervalSec);
        this.ep = ep;
    }

    async fetch(center, radiusNm) {
        const nm = Math.min(Math.round(radiusNm), this.ep.maxNm);
        const json = await this.getJson(this.ep.url(center.lat, center.lon, nm));
        // Positions carry their age ("seen_pos"), so timestamps are derived from the
        // local clock: this keeps working even if the PC clock is off.
        const now = nowSec();
        const list = json.aircraft ?? json.ac ?? [];
        const out = [];
        for (const a of list) {
            const r = normalize(a, now, this.name);
            if (r) out.push(r);
        }
        return out;
    }
}

export function normalize(a, now, source) {
    const lat = num(a.lat);
    const lon = num(a.lon);
    if (lat === null || lon === null || !a.hex) return null;
    const seenPos = num(a.seen_pos) ?? num(a.seen) ?? 0;
    const onGround = a.alt_baro === 'ground';
    const altBaroFt = onGround ? null : num(a.alt_baro);
    return {
        hex: String(a.hex).toLowerCase(),
        t: now - seenPos,
        lat,
        lon,
        altBaroFt,
        altGeomFt: onGround ? null : num(a.alt_geom),
        onGround,
        gsKt: num(a.gs),
        track: num(a.track) ?? num(a.true_heading),
        vsFpm: num(a.baro_rate) ?? num(a.geom_rate),
        callsign: cleanStr(a.flight),
        reg: cleanStr(a.r),
        type: cleanStr(a.t),
        category: cleanStr(a.category),
        kind: cleanStr(a.type), // adsb_icao, mlat, tisb_*, adsr_*, mode_s ...
        source,
    };
}
