// OpenSky Network REST API (/states/all). Anonymous access works but is heavily
// rate limited; with an API client (clientId/clientSecret) it uses OAuth2.
import { Source, num, cleanStr, USER_AGENT } from './source.js';
import { FT_PER_M, M_PER_NM } from '../geo.js';
import { nowSec } from '../clock.js';

const TOKEN_URL = 'https://auth.opensky-network.org/auth/realms/opensky-network/protocol/openid-connect/token';
const CATEGORY = ['', '', 'A1', 'A2', 'A3', 'A4', 'A5', 'A6', 'A7', 'B1', 'B2', 'B3', 'B4', 'B6', 'B7', 'C1', 'C2', 'C3'];

export class OpenSkySource extends Source {
    constructor(cfg, aircraftDb) {
        super('OpenSky', cfg.intervalSec);
        this.cfg = cfg;
        this.db = aircraftDb;
        this.token = null;
        this.tokenExp = 0;
    }

    async authHeader() {
        if (!this.cfg.clientId || !this.cfg.clientSecret) return {};
        if (!this.token || Date.now() > this.tokenExp) {
            const res = await fetch(TOKEN_URL, {
                method: 'POST',
                headers: { 'Content-Type': 'application/x-www-form-urlencoded', 'User-Agent': USER_AGENT },
                body: new URLSearchParams({
                    grant_type: 'client_credentials',
                    client_id: this.cfg.clientId,
                    client_secret: this.cfg.clientSecret,
                }),
                signal: AbortSignal.timeout(15000),
            });
            if (!res.ok) throw new Error(`OAuth token HTTP ${res.status}`);
            const j = await res.json();
            this.token = j.access_token;
            this.tokenExp = Date.now() + (j.expires_in - 60) * 1000;
        }
        return { Authorization: `Bearer ${this.token}` };
    }

    async fetch(center, radiusNm) {
        const dLat = (radiusNm * M_PER_NM) / 111320;
        const dLon = dLat / Math.max(0.1, Math.cos((center.lat * Math.PI) / 180));
        const q = new URLSearchParams({
            lamin: (center.lat - dLat).toFixed(3),
            lamax: (center.lat + dLat).toFixed(3),
            lomin: (center.lon - dLon).toFixed(3),
            lomax: (center.lon + dLon).toFixed(3),
            extended: '1',
        });
        const json = await this.getJson(`https://opensky-network.org/api/states/all?${q}`, await this.authHeader());
        // server timestamps -> local clock (the PC clock may be off)
        const clockOffset = (num(json.time) ?? nowSec()) - nowSec();
        const out = [];
        for (const s of json.states ?? []) {
            const lat = num(s[6]);
            const lon = num(s[5]);
            const tServer = num(s[3]);
            if (lat === null || lon === null || tServer === null) continue;
            const t = tServer - clockOffset;
            const hex = String(s[0]).toLowerCase();
            const info = this.db?.get(hex);
            const baro = num(s[7]);
            const geo = num(s[13]);
            const gs = num(s[9]);
            const vs = num(s[11]);
            out.push({
                hex,
                t,
                lat,
                lon,
                altBaroFt: baro === null ? null : baro * FT_PER_M,
                altGeomFt: geo === null ? null : geo * FT_PER_M,
                onGround: s[8] === true,
                gsKt: gs === null ? null : gs * 1.943844,
                track: num(s[10]),
                vsFpm: vs === null ? null : vs * FT_PER_M * 60,
                callsign: cleanStr(s[1]),
                reg: info?.reg ?? null,
                type: info?.type ?? null,
                category: CATEGORY[s[17]] || null,
                source: this.name,
            });
        }
        return out;
    }
}
