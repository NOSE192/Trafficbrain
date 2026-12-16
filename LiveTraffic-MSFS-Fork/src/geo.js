// Geodesy helpers. Distances in metres, angles in degrees unless noted.

export const EARTH_R = 6371008.8;
export const M_PER_NM = 1852;
export const FT_PER_M = 3.28084;
export const MS_PER_KT = 0.514444;
export const G = 9.80665;

export const rad = d => (d * Math.PI) / 180;
export const deg = r => (r * 180) / Math.PI;

export function norm360(a) {
    a %= 360;
    return a < 0 ? a + 360 : a;
}

/** Signed smallest difference b - a in (-180, 180]. */
export function angleDiff(a, b) {
    let d = norm360(b) - norm360(a);
    if (d > 180) d -= 360;
    if (d <= -180) d += 360;
    return d;
}

export function distanceM(lat1, lon1, lat2, lon2) {
    const dLat = rad(lat2 - lat1);
    const dLon = rad(lon2 - lon1);
    const a = Math.sin(dLat / 2) ** 2 + Math.cos(rad(lat1)) * Math.cos(rad(lat2)) * Math.sin(dLon / 2) ** 2;
    return 2 * EARTH_R * Math.asin(Math.min(1, Math.sqrt(a)));
}

/** Local tangent plane (east, north) in metres around a reference point. Accurate for a few tens of km. */
export class LocalFrame {
    constructor(lat0, lon0) {
        this.lat0 = lat0;
        this.lon0 = lon0;
        this.kx = EARTH_R * Math.cos(rad(lat0)) * (Math.PI / 180);
        this.ky = EARTH_R * (Math.PI / 180);
    }
    toXY(lat, lon) {
        let dLon = lon - this.lon0;
        if (dLon > 180) dLon -= 360;
        if (dLon < -180) dLon += 360;
        return [dLon * this.kx, (lat - this.lat0) * this.ky];
    }
    toLatLon(x, y) {
        let lon = this.lon0 + x / this.kx;
        if (lon > 180) lon -= 360;
        if (lon < -180) lon += 360;
        return [this.lat0 + y / this.ky, lon];
    }
}

/** Unit vector (east, north) for a true track. */
export function trackVec(track) {
    const r = rad(track);
    return [Math.sin(r), Math.cos(r)];
}

/** True heading of an (east, north) vector. */
export function vecHeading(x, y) {
    return norm360(deg(Math.atan2(x, y)));
}

export const clamp = (v, lo, hi) => Math.min(hi, Math.max(lo, v));
export const lerp = (a, b, f) => a + (b - a) * f;
