// Airport geometry: runways and the taxiway network (from MSFS facility data or OurAirports).
import { LocalFrame, vecHeading, trackVec, angleDiff, norm360, FT_PER_M } from './geo.js';

// ------------------------------------------------------------------ runways

export class Runway {
    /**
     * @param o { icao, ident1, ident2, lat1, lon1, lat2, lon2, widthM, elevFt, disp1, disp2, source }
     *   lat1/lon1 = physical end where you start/land on ident1 (i.e. the ident1 threshold side).
     */
    constructor(o) {
        Object.assign(this, o);
        this.frame = new LocalFrame((o.lat1 + o.lat2) / 2, (o.lon1 + o.lon2) / 2);
        const [x1, y1] = this.frame.toXY(o.lat1, o.lon1);
        const [x2, y2] = this.frame.toXY(o.lat2, o.lon2);
        this.p1 = [x1, y1];
        this.p2 = [x2, y2];
        this.length = Math.hypot(x2 - x1, y2 - y1);
        this.dir = [(x2 - x1) / this.length, (y2 - y1) / this.length];
        this.name = `${o.ident1}/${o.ident2}`;
    }

    /** End 0 = operations on ident1 (from p1 towards p2), end 1 = ident2 (from p2 towards p1). */
    end(i) {
        const dir = i === 0 ? this.dir : [-this.dir[0], -this.dir[1]];
        return {
            i, ident: i === 0 ? this.ident1 : this.ident2,
            heading: vecHeading(dir[0], dir[1]),
            displaced: (i === 0 ? this.disp1 : this.disp2) ?? 0,
            origin: i === 0 ? this.p1 : this.p2,
            dir,
        };
    }

    /** Position relative to end i: along = metres from that end, cross = metres to the right of the centreline. */
    rel(i, lat, lon) {
        const e = this.end(i);
        const [x, y] = this.frame.toXY(lat, lon);
        const dx = x - e.origin[0];
        const dy = y - e.origin[1];
        return { along: dx * e.dir[0] + dy * e.dir[1], cross: dx * e.dir[1] - dy * e.dir[0] };
    }

    pointAt(i, along, cross = 0) {
        const e = this.end(i);
        const x = e.origin[0] + e.dir[0] * along + e.dir[1] * cross;
        const y = e.origin[1] + e.dir[1] * along - e.dir[0] * cross;
        const [lat, lon] = this.frame.toLatLon(x, y);
        return { lat, lon };
    }

    /** Is the point on the runway surface (with margins)? Returns the end aligned with `track` if given. */
    contains(lat, lon, marginM = 15) {
        const r = this.rel(0, lat, lon);
        return Math.abs(r.cross) <= this.widthM / 2 + marginM && r.along >= -60 && r.along <= this.length + 60;
    }

    /** End index whose direction best matches a track (or null if more than maxDiff off). */
    endFor(track, maxDiff = 30) {
        if (track === null || track === undefined) return null;
        for (const i of [0, 1]) if (Math.abs(angleDiff(this.end(i).heading, track)) <= maxDiff) return i;
        return null;
    }
}

// ------------------------------------------------------------------ taxi network

const PARKING_NAMES = ['', 'Parking', 'N Parking', 'NE Parking', 'E Parking', 'SE Parking', 'S Parking', 'SW Parking',
    'W Parking', 'NW Parking', 'Gate', 'Dock'];

/** Human-readable parking name from the facility NAME code and NUMBER ("Gate B 12"). */
export function parkingLabel(name, number) {
    const n = name >= 12 && name <= 37 ? `Gate ${String.fromCharCode(65 + name - 12)}` : PARKING_NAMES[name] ?? 'Parking';
    return `${n} ${number ?? ''}`.trim();
}

/** Parking TYPE codes of the facility data. */
export const PARKING_TYPE = {
    RAMP_GA: 1, RAMP_GA_SMALL: 2, RAMP_GA_MEDIUM: 3, RAMP_GA_LARGE: 4, RAMP_CARGO: 5, RAMP_MIL_CARGO: 6, RAMP_MIL_COMBAT: 7,
    GATE_SMALL: 8, GATE_MEDIUM: 9, GATE_HEAVY: 10, DOCK_GA: 11, FUEL: 12, VEHICLE: 13, RAMP_GA_EXTRA: 14, GATE_EXTRA: 15,
};

export const PATH_TAXI = 1;
export const PATH_RUNWAY = 2;
const PATH_PARKING = 3;
const PATH_PATH = 4;
const USABLE = new Set([PATH_TAXI, PATH_RUNWAY, PATH_PARKING, PATH_PATH]);
const CELL = 60; // spatial grid cell (m)

export class TaxiGraph {
    /**
     * @param frame   LocalFrame of the airport reference point
     * @param points  [{x, y, type}]            taxi points (x east, y north, metres)
     * @param parkings[{x, y, heading, radius, type, name, number}]
     * @param paths   [{type, width, start, end, rwy}]  start/end index taxi points, or parkings for PARKING paths
     */
    constructor(frame, points, parkings, paths) {
        this.frame = frame;
        this.nodes = [
            ...points.map(p => ({ x: p.x, y: p.y, kind: 'point', type: p.type })),
            ...parkings.map(p => ({ x: p.x, y: p.y, kind: 'parking', heading: p.heading, radius: p.radius, type: p.type, label: parkingLabel(p.name, p.number) })),
        ];
        this.parkingBase = points.length;
        this.edges = [];
        this.adj = this.nodes.map(() => []);
        for (const p of paths) {
            if (!USABLE.has(p.type)) continue;
            const a = p.start;
            const b = p.type === PATH_PARKING ? this.parkingBase + p.end : p.end;
            if (!this.nodes[a] || !this.nodes[b] || a === b) continue;
            const na = this.nodes[a];
            const nb = this.nodes[b];
            const len = Math.hypot(nb.x - na.x, nb.y - na.y);
            if (len < 0.5) continue;
            const id = this.edges.length;
            this.edges.push({ a, b, len, type: p.type, width: p.width, rwy: p.rwy ?? null });
            this.adj[a].push(id);
            this.adj[b].push(id);
        }
        this.grid = new Map();
        this.edges.forEach((e, id) => this.index(e, id));
    }

    index(e, id) {
        const a = this.nodes[e.a];
        const b = this.nodes[e.b];
        const x0 = Math.floor(Math.min(a.x, b.x) / CELL);
        const x1 = Math.floor(Math.max(a.x, b.x) / CELL);
        const y0 = Math.floor(Math.min(a.y, b.y) / CELL);
        const y1 = Math.floor(Math.max(a.y, b.y) / CELL);
        for (let x = x0; x <= x1; x++) {
            for (let y = y0; y <= y1; y++) {
                const k = `${x},${y}`;
                if (!this.grid.has(k)) this.grid.set(k, []);
                this.grid.get(k).push(id);
            }
        }
    }

    edgeHeading(e) {
        const a = this.nodes[e.a];
        const b = this.nodes[e.b];
        return vecHeading(b.x - a.x, b.y - a.y);
    }

    /**
     * Best taxiway position for (x, y). Heading (if given and the aircraft moves) favours
     * edges aligned with the movement, so parallel taxiways are told apart.
     */
    snap(x, y, heading, maxDist = 45) {
        const cx = Math.floor(x / CELL);
        const cy = Math.floor(y / CELL);
        const seen = new Set();
        let best = null;
        for (let i = -1; i <= 1; i++) {
            for (let j = -1; j <= 1; j++) {
                for (const id of this.grid.get(`${cx + i},${cy + j}`) ?? []) {
                    if (seen.has(id)) continue;
                    seen.add(id);
                    const e = this.edges[id];
                    const a = this.nodes[e.a];
                    const b = this.nodes[e.b];
                    const dx = b.x - a.x;
                    const dy = b.y - a.y;
                    const t = Math.max(0, Math.min(1, ((x - a.x) * dx + (y - a.y) * dy) / (e.len * e.len)));
                    const px = a.x + dx * t;
                    const py = a.y + dy * t;
                    const dist = Math.hypot(x - px, y - py);
                    if (dist > maxDist) continue;
                    let score = dist;
                    if (heading !== null && heading !== undefined) {
                        const diff = Math.abs(angleDiff(vecHeading(dx, dy), heading));
                        score += 25 * (Math.min(diff, 180 - diff) / 90); // either direction of travel
                    }
                    if (e.type === PATH_RUNWAY) score += 5; // prefer taxiways when ambiguous
                    if (!best || score < best.score) best = { edge: id, t, x: px, y: py, dist, score };
                }
            }
        }
        return best;
    }

    nearestParking(x, y, maxDist = 30) {
        let best = null;
        for (let i = this.parkingBase; i < this.nodes.length; i++) {
            const n = this.nodes[i];
            const d = Math.hypot(n.x - x, n.y - y);
            if (d <= Math.max(maxDist, n.radius ?? 0) && (!best || d < best.dist)) best = { node: i, dist: d, ...n };
        }
        return best;
    }

    /**
     * Shortest path along the network between two snap results; returns a polyline
     * [[x, y], ...] including both snapped end points, or null if not reachable cheaply.
     * blocked(node) -> true keeps the route from using that node (e.g. nodes behind a moving aircraft).
     */
    route(s1, s2, blocked = null) {
        if (s1.edge === s2.edge) return [[s1.x, s1.y], [s2.x, s2.y]];
        const straight = Math.hypot(s2.x - s1.x, s2.y - s1.y);
        const maxCost = straight * 4 + 400;
        const cost = new Map();
        const prev = new Map();
        const e1 = this.edges[s1.edge];
        const e2 = this.edges[s2.edge];
        const weight = e => (e.type === PATH_RUNWAY ? 2 : 1);
        const open = [];
        const push = (node, c, from) => {
            if (c < (cost.get(node) ?? Infinity)) {
                cost.set(node, c);
                prev.set(node, from);
                open.push([c, node]);
            }
        };
        if (!blocked?.(e1.a)) push(e1.a, s1.t * e1.len * weight(e1), -1);
        if (!blocked?.(e1.b)) push(e1.b, (1 - s1.t) * e1.len * weight(e1), -1);
        const goal = new Map([[e2.a, s2.t * e2.len], [e2.b, (1 - s2.t) * e2.len]]);
        let bestEnd = null;
        let bestCost = Infinity;
        while (open.length) {
            let mi = 0;
            for (let i = 1; i < open.length; i++) if (open[i][0] < open[mi][0]) mi = i;
            const [c, n] = open.splice(mi, 1)[0];
            if (c > (cost.get(n) ?? Infinity) || c > maxCost || c >= bestCost) continue;
            if (goal.has(n) && c + goal.get(n) < bestCost) {
                bestCost = c + goal.get(n);
                bestEnd = n;
            }
            for (const id of this.adj[n]) {
                const e = this.edges[id];
                const m = e.a === n ? e.b : e.a;
                // do not route *through* parking spots
                if (this.nodes[m].kind === 'parking' && !goal.has(m)) continue;
                if (blocked?.(m) && !goal.has(m)) continue;
                push(m, c + e.len * weight(e), n);
            }
        }
        if (bestEnd === null || bestCost > maxCost) return null;
        const nodes = [];
        for (let n = bestEnd; n !== -1 && n !== undefined; n = prev.get(n)) nodes.unshift(n);
        return [[s1.x, s1.y], ...nodes.map(n => [this.nodes[n].x, this.nodes[n].y]), [s2.x, s2.y]];
    }

    /** Geometry for the UI map. */
    toJSON() {
        const ll = (x, y) => this.frame.toLatLon(x, y).map(v => Math.round(v * 1e6) / 1e6);
        return {
            edges: this.edges.map(e => ({ t: e.type, p: [ll(this.nodes[e.a].x, this.nodes[e.a].y), ll(this.nodes[e.b].x, this.nodes[e.b].y)] })),
            parkings: this.nodes.map((n, i) => (n.kind === 'parking' ? { i, p: ll(n.x, n.y), h: n.heading, r: n.radius, t: n.type, l: n.label } : null)).filter(Boolean),
        };
    }
}

// ------------------------------------------------------------------ polylines

/** Replaces sharp corners by short arcs so the aircraft turns smoothly instead of pivoting. */
export function roundCorners(poly, radius = 15) {
    if (poly.length < 3) return poly;
    const out = [poly[0]];
    for (let i = 1; i < poly.length - 1; i++) {
        const [ax, ay] = poly[i - 1];
        const [bx, by] = poly[i];
        const [cx, cy] = poly[i + 1];
        const l1 = Math.hypot(bx - ax, by - ay);
        const l2 = Math.hypot(cx - bx, cy - by);
        const turn = Math.abs(angleDiff(vecHeading(bx - ax, by - ay), vecHeading(cx - bx, cy - by)));
        const r = Math.min(radius, l1 / 2, l2 / 2);
        if (turn < 8 || r < 1 || l1 < 0.1 || l2 < 0.1) {
            out.push(poly[i]);
            continue;
        }
        const p0 = [bx - ((bx - ax) / l1) * r, by - ((by - ay) / l1) * r];
        const p2 = [bx + ((cx - bx) / l2) * r, by + ((cy - by) / l2) * r];
        const steps = Math.max(2, Math.ceil(turn / 5));
        for (let k = 0; k <= steps; k++) {
            const t = k / steps;
            const u = 1 - t;
            out.push([u * u * p0[0] + 2 * u * t * bx + t * t * p2[0], u * u * p0[1] + 2 * u * t * by + t * t * p2[1]]);
        }
    }
    out.push(poly[poly.length - 1]);
    return out;
}

const HEADING_BLEND_M = 8; // Polyline.at: the heading turns over this distance on each side of a vertex

export class Polyline {
    constructor(points) {
        this.p = points;
        this.cum = [0];
        for (let i = 1; i < points.length; i++) {
            this.cum.push(this.cum[i - 1] + Math.hypot(points[i][0] - points[i - 1][0], points[i][1] - points[i - 1][1]));
        }
        this.length = this.cum[this.cum.length - 1];
    }

    /** Direction of segment i (from point i-1 to i), or null for a zero-length one. */
    segHeading(i) {
        const p = this.p;
        if (i < 1 || i >= p.length || this.cum[i] - this.cum[i - 1] <= 0) return null;
        return vecHeading(p[i][0] - p[i - 1][0], p[i][1] - p[i - 1][1]);
    }

    /**
     * Point and heading at distance d from the start. The heading does not step at the vertices:
     * within HEADING_BLEND_M (at most half a segment) of one it turns gradually and is halfway
     * between both segment directions at the vertex itself. Over a rounded corner, whose chords
     * are short, the nose so follows the arc continuously instead of in steps.
     */
    at(d) {
        const p = this.p;
        if (p.length === 1 || this.length === 0) return { x: p[0][0], y: p[0][1], heading: null };
        d = Math.max(0, Math.min(this.length, d));
        let i = 1;
        while (i < p.length - 1 && this.cum[i] < d) i++;
        const seg = this.cum[i] - this.cum[i - 1];
        const f = seg > 0 ? (d - this.cum[i - 1]) / seg : 0;
        const x = p[i - 1][0] + (p[i][0] - p[i - 1][0]) * f;
        const y = p[i - 1][1] + (p[i][1] - p[i - 1][1]) * f;
        let heading = this.segHeading(i);
        if (heading !== null) {
            const span = Math.min(HEADING_BLEND_M, seg / 2);
            const fromStart = d - this.cum[i - 1];
            const toEnd = this.cum[i] - d;
            const before = fromStart < span ? this.segHeading(i - 1) : null;
            const after = toEnd < span ? this.segHeading(i + 1) : null;
            if (before !== null) heading = norm360(heading + angleDiff(heading, before) * 0.5 * (1 - fromStart / span));
            else if (after !== null) heading = norm360(heading + angleDiff(heading, after) * 0.5 * (1 - toEnd / span));
        }
        return { x, y, heading };
    }
}

// ------------------------------------------------------------------ airport

export class Airport {
    constructor({ icao, lat, lon, elevFt, source }) {
        this.icao = icao;
        this.lat = lat;
        this.lon = lon;
        this.elevFt = elevFt;
        this.source = source;
        this.frame = new LocalFrame(lat, lon);
        this.runways = [];
        this.graph = null;
    }

    /** Runway whose surface contains the point, preferring one aligned with the track. */
    runwayAt(lat, lon, track = null) {
        let best = null;
        for (const r of this.runways) {
            if (!r.contains(lat, lon)) continue;
            const end = r.endFor(track, 35);
            const score = end === null ? 1 : 0;
            if (!best || score < best.score) best = { runway: r, end, score };
        }
        return best;
    }

    toJSON() {
        return {
            icao: this.icao,
            source: this.source,
            lat: this.lat,
            lon: this.lon,
            elevFt: this.elevFt,
            runways: this.runways.map(r => ({ name: r.name, p: [[r.lat1, r.lon1], [r.lat2, r.lon2]], w: r.widthM })),
            graph: this.graph?.toJSON() ?? null,
        };
    }
}

export { FT_PER_M, trackVec, norm360 };
