'use strict';
// LiveTraffic MSFS window: flight-tracker layout. Polls /api/state once a second.

const $ = s => document.querySelector(s);
const api = (path, body) =>
  fetch(path, body === undefined ? {} : { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) })
    .then(r => r.json());
const store = {
  get(k, d) { try { const v = localStorage.getItem(k); return v === null ? d : JSON.parse(v); } catch { return d; } },
  set(k, v) { try { localStorage.setItem(k, JSON.stringify(v)); } catch { /* private mode */ } },
};

const PLANE = '<svg viewBox="0 0 24 24"><use href="#plane"/></svg>';
const PHASES = {
  parked: t('На стоянке'), taxi: t('Руление'), pushback: t('Выталкивание'), 'takeoff roll': t('Разбег'), 'initial climb': t('Отрыв'),
  climb: t('Набор высоты'), cruise: t('Эшелон'), descent: t('Снижение'), final: t('Посадка'), 'roll-out': t('Пробег'),
  approach: t('Заход'), departure: t('Вылет'), stopped: t('Остановлен'),
};
const EVENT_PHASES = new Set(['takeoff roll', 'initial climb', 'final', 'roll-out']);

let state = null;
let selected = null;
let followSel = false;
let followUser = store.get('followUser', true);
const markers = new Map();

function esc(s) {
  return String(s ?? '').replace(/[&<>"]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
}
/** Who a waiting aircraft waits for (separation.js labels). */
function waitText(b) {
  if (b === 'player') return t('за вами');
  const m = /^runway (\S+) \((.+)\)$/.exec(b);
  if (m) return t('полоса {0}: {1}', esc(m[1]), t(m[2] === 'you on final' ? 'вы на заходе' : 'вы на полосе'));
  return t('за {0}', esc(b));
}
const fmtNum = n => Number(n).toLocaleString(LANG === 'ru' ? 'ru-RU' : 'en-US');
function fmtAlt(f) {
  if (f.gnd) return 'GND';
  return f.alt >= 10000 ? `FL${String(Math.round(f.alt / 100)).padStart(3, '0')}` : `${fmtNum(f.alt)} ft`;
}

// ------------------------------------------------------------------ map

const map = L.map('map', { zoomControl: false, attributionControl: true, preferCanvas: true }).setView([50.03, 8.57], 10);
const esri = name => `https://server.arcgisonline.com/ArcGIS/rest/services/Canvas/${name}/MapServer/tile/{z}/{y}/{x}`;
const ATTR = 'Tiles &copy; Esri &mdash; Esri, HERE, Garmin, &copy; OpenStreetMap contributors';
const BASES = {
  light: [L.tileLayer(esri('World_Light_Gray_Base'), { maxNativeZoom: 16, maxZoom: 19, attribution: ATTR }),
    L.tileLayer(esri('World_Light_Gray_Reference'), { maxNativeZoom: 16, maxZoom: 19 })],
  dark: [L.tileLayer(esri('World_Dark_Gray_Base'), { maxNativeZoom: 16, maxZoom: 19, attribution: ATTR }),
    L.tileLayer(esri('World_Dark_Gray_Reference'), { maxNativeZoom: 16, maxZoom: 19, opacity: 0.7 })],
};
let mapStyle = store.get('mapStyle', 'light');
function setMapStyle(s) {
  mapStyle = s;
  for (const [k, layers] of Object.entries(BASES)) for (const l of layers) (k === s ? l.addTo(map) : l.remove());
  for (const l of BASES[s]) l.bringToBack();
  document.body.classList.toggle('map-light', s === 'light');
  document.body.classList.toggle('map-dark', s === 'dark');
  $('#bMapLbl').textContent = t(s === 'light' ? 'Тёмная' : 'Светлая');
  store.set('mapStyle', s);
  redrawAirports();
}

const airportLayer = L.layerGroup().addTo(map);
const radiusCircle = L.circle([0, 0], { radius: 1, color: '#f5a623', weight: 1.2, opacity: 0.6, fill: false, dashArray: '6 6', interactive: false }).addTo(map);
const userMarker = L.marker([0, 0], { icon: L.divIcon({ className: 'userpos', html: `<div class="uh">${PLANE}</div>`, iconSize: [32, 32], iconAnchor: [16, 16] }), zIndexOffset: 2000, interactive: false });
const loadedAirports = new Map(); // icao -> { key, data, layer }

map.on('dragstart', () => {
  followUser = false;
  followSel = false;
  syncFollow();
});
map.on('click', () => select(null));
$('#bZoomIn').onclick = () => map.zoomIn();
$('#bZoomOut').onclick = () => map.zoomOut();
$('#bCenter').onclick = () => {
  followUser = !followUser;
  followSel = false;
  syncFollow();
  if (followUser && state?.user) map.panTo([state.user.lat, state.user.lon]);
};
function syncFollow() {
  $('#bCenter').classList.toggle('on', followUser);
  $('#cFollow').classList.toggle('on', followSel);
  $('#cFollow span').textContent = t(followSel ? 'Слежу' : 'Следить');
  store.set('followUser', followUser);
}

// ------------------------------------------------------------------ aircraft silhouettes (FR24-like)
// Top view, nose up, 32x32 box. Built from parts: fuselage f = [nose y, tail y, width], wing/tailplane
// w/t = [span, root leading edge y, root chord, sweep (tip LE offset), tip chord, kinked trailing edge],
// eng = under-wing pods [x offset, width, length], rear = pods on the rear fuselage [y, width, length],
// nac = prop nacelles [x offset, width, length], prop = propeller disc width (nacelles), nose = nose prop width,
// rake = raked/curved wing tip (how far the tip trails back).
const AC_DEFS = {
  heavy4: { f: [1, 30.6, 3.6], w: [31, 10.4, 8.2, 9.2, 1.5, 1], t: [12, 25, 4, 3.2, 1.5], eng: [[5.6, 1.6, 3.6], [10.2, 1.5, 3.4]] },
  wide: { f: [1.2, 30.6, 3.3], w: [31, 11, 7.6, 8.8, 1.4, 1], t: [11.2, 25, 3.8, 3, 1.4], eng: [[6, 2.3, 4.4]] },
  narrow: { f: [1.4, 30.6, 2.8], w: [29, 11.6, 6.6, 7.8, 1.25, 1], t: [10.5, 25.2, 3.5, 2.8, 1.3], eng: [[5, 2, 3.6]] },
  // popular types; proportions (span vs length) follow the real aircraft
  a380: { f: [1.8, 30.2, 4.4], w: [31.5, 10.2, 9.6, 8.4, 1.6, 1], t: [12.6, 24.6, 4.2, 3.2, 1.5], eng: [[5.6, 1.9, 3.8], [9.8, 1.7, 3.5]] },
  b747: { f: [.8, 31.2, 3.6], w: [28.5, 11, 8.4, 8.8, 1.5, 1], t: [11.6, 25.6, 3.8, 3.2, 1.4], eng: [[5.4, 1.7, 3.6], [9.4, 1.6, 3.4]] },
  a340: { f: [.6, 31.4, 3.1], w: [27.5, 11.8, 7.4, 8.2, 1.3, 1], t: [10.6, 26, 3.4, 3, 1.2], eng: [[5, 1.5, 3.2], [9, 1.4, 3]] },
  a330: { f: [1, 31, 3.2], w: [29, 11.6, 7.6, 8.4, 1.3, 1], t: [11, 25.6, 3.6, 3, 1.3], eng: [[5.6, 2.3, 4.2]] },
  a350: { f: [1, 31, 3.3], w: [30, 11.4, 7.8, 8.4, 1.4, 1], t: [11, 25.4, 3.8, 3, 1.4], eng: [[5.8, 2.5, 4.4]], rake: .7 },
  b787: { f: [1.2, 30.8, 3.1], w: [30, 11.6, 7.2, 8.4, 1.2, 1], t: [10.8, 25.2, 3.6, 3.2, 1.3], eng: [[5.8, 2.4, 4.4]], rake: 1.2 },
  b777: { f: [.6, 31.4, 3.4], w: [28.5, 11.6, 8, 8.2, 1.3, 1], t: [11.6, 25.8, 4, 3.2, 1.5], eng: [[5.6, 2.8, 5]], rake: .8 },
  b767: { f: [1.2, 30.8, 3.1], w: [27.5, 11.8, 7.4, 7.2, 1.5, 1], t: [11, 25.3, 3.8, 3, 1.4], eng: [[5.2, 2.3, 4]] },
  b757: { f: [.8, 31.2, 2.6], w: [26, 12.6, 6.6, 6.4, 1.4, 1], t: [10, 26, 3.4, 2.8, 1.3], eng: [[4.8, 2.2, 4]] },
  b737: { f: [1.6, 30.4, 2.9], w: [29, 12, 6.8, 7.4, 1.3, 1], t: [11, 25, 3.6, 2.8, 1.3], eng: [[4.8, 2.2, 3.4]] },
  a320: { f: [1.6, 30.4, 3], w: [30, 11.8, 7, 7.2, 1.3, 1], t: [11.5, 25, 3.6, 2.8, 1.3], eng: [[5, 2.1, 3.6]] },
  a321: { f: [.9, 31.1, 2.8], w: [26, 12.4, 6.4, 6.4, 1.2, 1], t: [10, 26, 3.2, 2.6, 1.2], eng: [[4.5, 2, 3.4]] },
  a319: { f: [2.4, 29.6, 3.1], w: [31, 11.6, 7.2, 7.4, 1.3, 1], t: [12, 24.4, 3.6, 2.8, 1.3], eng: [[5.2, 2.2, 3.6]] },
  rj: { f: [1.8, 30.4, 2.5], w: [24, 12.4, 5.8, 5.6, 1.2, 1], t: [9, 26.8, 2.8, 2.6, 1.2], rear: [20, 1.9, 4.4] },
  biz: { f: [2.4, 29.6, 2.4], w: [22, 12.8, 5.4, 5.6, 1.1, 0], t: [8, 26.4, 2.6, 2.8, 1.1], rear: [19.6, 1.8, 3.8] },
  tprop: { f: [2.4, 30.2, 2.6], w: [29.5, 11, 3.6, .6, 2.1, 0], t: [10, 26.2, 2.8, 1.2, 1.6], nac: [[4.6, 1.9, 6.4]], prop: 7 },
  tprop4: { f: [1.8, 30.6, 3.2], w: [31, 10.5, 4, .8, 2.2, 0], t: [11.5, 25.8, 3.2, 1.4, 1.8], nac: [[4.8, 1.7, 5.8], [9.8, 1.6, 5.2]], prop: 5.4 },
  twin: { f: [3.6, 28.4, 2.3], w: [25, 12, 3.4, .3, 2.4, 0], t: [9.5, 24.6, 2.6, .8, 1.8], nac: [[4.2, 1.7, 5.4]], prop: 5.2 },
  light: { f: [4.6, 28.4, 2.3], w: [27, 11.4, 3.5, 0, 3, 0], t: [9.5, 24.6, 2.6, .5, 2], nose: 6.4 },
  glider: { f: [5.4, 27.6, 1.5], w: [31.5, 12, 2.4, .4, 1.1, 0], t: [6.8, 25.8, 1.6, .4, 1] },
};
const AC_CUSTOM = {
  fighter: { s: ['M16 1.5C16.9 3 17.4 5.6 17.4 8.6V12.6L26.4 22.4V24.6L17.4 22.6 17.1 24.6 20.2 27.4V29.2L16.6 28.6H15.4L11.8 29.2V27.4L14.9 24.6 14.6 22.6 5.6 24.6V22.4L14.6 12.6V8.6C14.6 5.6 15.1 3 16 1.5Z'],
    d: ['M15.2 6.2C15.4 5.3 15.7 4.6 16 4.3 16.3 4.6 16.6 5.3 16.8 6.2 16.6 7.4 16.3 8 16 8 15.7 8 15.4 7.4 15.2 6.2Z'] },
  heli: { s: ['M5.3 4.6 27.4 26.7 26.7 27.4 4.6 5.3Z', 'M26.7 4.6 27.4 5.3 5.3 27.4 4.6 26.7Z',
    'M16 8.6C18.2 8.6 19.5 10.9 19.5 14 19.5 16.7 18.2 18.6 16.8 19.2V25.6H15.2V19.2C13.8 18.6 12.5 16.7 12.5 14 12.5 10.9 13.8 8.6 16 8.6Z',
    'M13.4 25.2H18.6V26.6H13.4Z'], d: ['M14.3 11.4C14.7 10.3 15.3 9.8 16 9.8S17.3 10.3 17.7 11.4Z'] },
  balloon: { s: ['M16 3.5A8.5 8.5 0 0 1 24.5 12C24.5 16.6 20.4 20.1 17.8 22H14.2C11.6 20.1 7.5 16.6 7.5 12A8.5 8.5 0 0 1 16 3.5Z', 'M14.4 24H17.6V27.4H14.4Z'],
    d: ['M16 3.5C13.4 6 12.6 9 12.6 12S13.6 18.8 14.6 22M16 3.5C18.6 6 19.4 9 19.4 12S18.4 18.8 17.4 22'] },
  drone: { s: ['M9.4 8 24 22.6 22.6 24 8 9.4Z', 'M22.6 8 24 9.4 9.4 24 8 22.6Z', 'M13.2 13.2H18.8V18.8H13.2Z',
    'M4.6 8.7A4.1 4.1 0 1 0 12.8 8.7 4.1 4.1 0 1 0 4.6 8.7Z', 'M19.2 8.7A4.1 4.1 0 1 0 27.4 8.7 4.1 4.1 0 1 0 19.2 8.7Z',
    'M4.6 23.3A4.1 4.1 0 1 0 12.8 23.3 4.1 4.1 0 1 0 4.6 23.3Z', 'M19.2 23.3A4.1 4.1 0 1 0 27.4 23.3 4.1 4.1 0 1 0 19.2 23.3Z'] },
  ground: { s: ['M11.5 5H20.5A2.5 2.5 0 0 1 23 7.5V24.5A2.5 2.5 0 0 1 20.5 27H11.5A2.5 2.5 0 0 1 9 24.5V7.5A2.5 2.5 0 0 1 11.5 5Z'],
    d: ['M10.6 9.6H21.4V12.6H10.6Z'] },
};
// marker size in px: per class, overridden per ICAO type so that e.g. an A380 stands out from a 777
const AC_SIZE = { heavy4: 42, wide: 38, narrow: 31, rj: 27, biz: 24, fighter: 25, tprop4: 33, tprop: 28, twin: 23, light: 21,
  glider: 25, heli: 25, balloon: 21, drone: 17, ground: 15 };
const TYPE_SIZE = {
  A388: 48, B748: 45, B744: 43, B742: 42, B741: 42, A346: 42, A345: 41, A343: 39, A342: 38, IL96: 39, A124: 47, C5M: 46, B52: 42,
  K35R: 34, E3TF: 34, B461: 28, B462: 29, B463: 30, RJ70: 28, RJ85: 29, RJ1H: 30,
  B77W: 41, B779: 42, B77L: 40, B772: 39, A35K: 40, A359: 39, A339: 38, A338: 37, A333: 38, A332: 37, B78X: 39, B789: 38, B788: 36,
  B764: 37, B763: 35, B762: 34, A306: 34, A30B: 34, A310: 33, MD11: 38, DC10: 37, C17: 39, A3ST: 38, BLCF: 43,
  B753: 34, B752: 33, A321: 33, A21N: 33, B739: 33, B39M: 33, B738: 32, B38M: 32, A320: 31, A20N: 31, B737: 30, B37M: 30,
  A319: 30, A19N: 30, B736: 29, A318: 29, BCS3: 30, BCS1: 29, E295: 30, E195: 29, E290: 29, E190: 28, E75L: 28, E75S: 27, E170: 27,
  MD81: 31, MD82: 31, MD83: 31, MD88: 31, MD90: 32, MD87: 29, B712: 29, B721: 31, B722: 32, T154: 33, T134: 29, IL62: 36, SU95: 29,
  CRJX: 28, CRJ9: 28, CRJ7: 27, CRJ2: 25, CRJ1: 25, E145: 25, E135: 24, E35L: 24, F100: 28, F70: 26,
  C130: 33, C30J: 33, A400: 36, P3: 32, AN12: 33, DH8D: 30, AT76: 29, AT75: 29, AT72: 29, AT45: 27, AT43: 27, DH8C: 27, SF34: 25,
  JS41: 24, D328: 25, GLF6: 27, GL7T: 27, GLEX: 26, GL5T: 26, GLF5: 26, FA8X: 26, FA7X: 25, C25A: 22, C25B: 22, C525: 21, E55P: 22,
  E50P: 21, PC24: 22, SF50: 19,
};
// own silhouette for popular ICAO types (the server's class is used for everything else)
const TYPE_ICON = {};
for (const [icon, types] of Object.entries({
  a380: 'A388', b747: 'B741 B742 B743 B744 B748 B74S BLCF', a340: 'A342 A343 A345 A346', a330: 'A332 A333 A337 A338 A339',
  a350: 'A359 A35K', b787: 'B788 B789 B78X', b777: 'B772 B773 B77L B77W B778 B779', b767: 'B762 B763 B764',
  b757: 'B752 B753', b737: 'B733 B734 B735 B736 B737 B738 B739 B37M B38M B39M B3XM', a320: 'A320 A20N',
  a321: 'A321 A21N', a319: 'A318 A319 A19N',
})) for (const t of types.split(' ')) TYPE_ICON[t] = icon;
const r2 = v => Math.round(v * 100) / 100;
function acParts(p) {
  const s = [], d = [], st = [];
  const pt = (x, y) => `${r2(x)} ${r2(y)}`;
  const surface = ([span, ry, rc, sw, tc, kink], rake = 0) => {
    const x = span / 2;
    // raked tip: the leading edge bends smoothly backwards over the outer quarter of the span
    const tip = rake ? [[x * .75, ry + sw * .75], [x * .9, ry + sw * .9 + rake * .3], [x, ry + sw + rake], [x - .35, ry + sw + rake + .45],
      [x * .82, ry + sw * .82 + tc * 1.15]] : [[x, ry + sw], [x - .2, ry + sw + tc]];
    const right = [...tip, ...(kink ? [[span * .17, ry + rc]] : []), [0, ry + rc]];
    const pts = [[0, ry], ...right, ...right.slice(0, -1).reverse().map(([a, b]) => [-a, b])];
    return 'M' + pts.map(([a, b]) => pt(16 + a, b)).join('L') + 'Z';
  };
  const box = (x0, y0, x1, y1) => `M${pt(x0, y0)}H${r2(x1)}V${r2(y1)}H${r2(x0)}Z`;
  const pod = (x, y, w, l) => `M${pt(x - w / 2, y + w / 2)}A${r2(w / 2)} ${r2(w / 2)} 0 0 1 ${pt(x + w / 2, y + w / 2)}` +
    `V${r2(y + l - w * .3)}L${pt(x + w * .3, y + l)}H${r2(x - w * .3)}L${pt(x - w / 2, y + l - w * .3)}Z`;
  const bar = (x, y, w) => box(x - w / 2, y - .35, x + w / 2, y + .35);
  const [n, t, fw] = p.f, h = fw / 2;
  const [, tRy, tRc] = p.t, tTe = tRy + tRc;
  // fuselage: long rounded nose, full width to ~2/3, then tapering into the tail and a thin tail cone behind the tailplane
  const nl = fw * 2.4, yb = n + (t - n) * .66, sting = Math.min(.32, h * .3);
  const half = sx => [[h, n + nl], [h, yb], [h * .5, tRy], [h * .32, tTe], [sting, tTe], [sting, t]].map(([a, b]) => pt(16 + sx * a, b));
  const fus = `M16 ${n}C${pt(16 + h * .75, n)} ${pt(16 + h, n + nl * .35)} ${half(1).join('L')}L${half(-1).reverse().join('L')}` +
    `C${pt(16 - h, n + nl * .35)} ${pt(16 - h * .75, n)} 16 ${n}Z`;
  const [span, ry, rc, sw, tc, kink] = p.w;
  const le = x => ry + sw * x / (span / 2);
  s.push(surface(p.w, p.rake), surface(p.t), fus);
  // jet engines: square pods on a pylon, sticking out ahead of the leading edge
  for (const [x, w, l] of p.eng ?? []) for (const sx of [-x, x]) {
    const cx = 16 + sx, y0 = le(x) - l * .8, yp = y0 + l * .62, r = w * .2;
    s.push(`M${pt(cx - w / 2 + r, y0)}H${r2(cx + w / 2 - r)}Q${pt(cx + w / 2, y0)} ${pt(cx + w / 2, y0 + r)}V${r2(yp)}H${r2(cx + w * .2)}` +
      `V${r2(le(x) + 1)}H${r2(cx - w * .2)}V${r2(yp)}H${r2(cx - w / 2)}V${r2(y0 + r)}Q${pt(cx - w / 2, y0)} ${pt(cx - w / 2 + r, y0)}Z`);
  }
  // flap track fairings on the trailing edge of swept wings
  if (kink) {
    const x = span / 2, kx = span * .17, ky = ry + rc, tx = x - .2, ty = ry + sw + tc;
    const fr = (p.eng?.length ?? 0) > 1 ? [.36, .5, .64, .78] : [.4, .56, .72];
    for (const f of fr) for (const sx of [-1, 1]) {
      const fx = x * f, fy = ky + (ty - ky) * (fx - kx) / (tx - kx);
      s.push(box(16 + sx * fx - .3, fy - .6, 16 + sx * fx + .3, fy + .7));
    }
  }
  for (const [x, w, l] of p.nac ?? []) for (const sx of [-x, x]) {
    const y = le(x) - l * .4, e = pod(16 + sx, y, w, l);
    s.push(e); d.push(e, bar(16 + sx, y - .5, p.prop));
  }
  if (p.rear) {
    const [y, w, l] = p.rear;
    for (const sx of [-1, 1]) { const e = pod(16 + sx * (h + w / 2 - .15), y, w, l); s.push(e); d.push(e); }
  }
  if (p.nose) d.push(bar(16, n - .2, p.nose));
  // faint panel lines where the wing passes through the fuselage
  if (fw >= 2.4) for (const sx of [-1, 1]) st.push(`M${pt(16 + sx * h * .7, ry - .4)}V${r2(ry + rc + .4)}`);
  return { s, d, st };
}
(function buildAcSymbols() {
  // outline only around the whole silhouette: all parts stroked thick, then all fills on top, then detail lines
  const defs = document.querySelector('symbol#plane').parentNode;
  const g = (attrs, list) => `<g ${attrs}>${list.map(x => `<path d="${x}"/>`).join('')}</g>`;
  let html = '';
  for (const kind of [...Object.keys(AC_DEFS), ...Object.keys(AC_CUSTOM)]) {
    const { s, d = [], st = [] } = AC_DEFS[kind] ? acParts(AC_DEFS[kind]) : AC_CUSTOM[kind];
    html += `<symbol id="ac-${kind}" viewBox="0 0 32 32">${g('stroke-width="1.9"', s)}${g('stroke="none"', s)}` +
      `${g('fill="none" stroke-width=".45" stroke-opacity=".55"', d)}${g('fill="none" stroke-width=".35" stroke-opacity=".2"', st)}</symbol>`;
  }
  defs.insertAdjacentHTML('beforeend', html);
})();
function acSvg(kind, type) {
  const id = TYPE_ICON[type?.toUpperCase()] ?? (AC_SIZE[kind] ? kind : 'narrow');
  return `<svg viewBox="0 0 32 32"><use href="#ac-${id}"/></svg>`;
}
function acSize(kind, type) {
  return TYPE_SIZE[type?.toUpperCase()] ?? AC_SIZE[kind] ?? AC_SIZE.narrow;
}
/** FR24-style shadow: falls further from the aircraft the higher it flies. */
function acShadow(f) {
  const o = f.gnd ? 1 : r2(1.6 + Math.min(Math.max(f.alt ?? 0, 0), 40000) / 40000 * 4.4);
  return `filter:drop-shadow(${o}px ${o}px ${f.gnd ? 1 : 1.6}px rgba(0,0,0,.32))`;
}

function planeIcon(f) {
  const cls = `ac ${f.hex === selected ? 'sel' : f.shown ? 'shown' : 'tracked'}${f.hidden ? ' hidden' : ''}`;
  const s = acSize(f.icon, f.type);
  return L.divIcon({
    className: cls,
    html: `<div class="sh" style="${acShadow(f)}"><div class="pl" style="--s:${s}px;transform:rotate(${f.hdg}deg)">${acSvg(f.icon, f.type)}</div></div><span class="lbl" style="left:${s - 4}px;top:${s / 2 - 9}px">${esc(f.cs)}</span>`,
    iconSize: [s, s], iconAnchor: [s / 2, s / 2],
  });
}

// ------------------------------------------------------------------ parking spots

const parkingMarkers = new Map(); // "ICAO#idx" -> { m, p, icao }
const staticMarkers = new Map();
const PARKING_TYPES = {
  1: t('Перрон GA'), 2: t('Перрон GA (малый)'), 3: t('Перрон GA (средний)'), 4: t('Перрон GA (большой)'), 5: t('Грузовой перрон'),
  6: t('Военный грузовой'), 7: t('Военный'), 8: t('Гейт (малый)'), 9: t('Гейт (средний)'), 10: t('Гейт (тяжёлый)'), 11: t('Причал'),
  12: t('Заправка'), 13: t('Техника'), 14: t('Перрон GA'), 15: t('Гейт'),
};
const OCC = {
  free: t('свободна'), static: t('припаркованный самолёт'), live: t('живой самолёт'), user: t('ваш самолёт'), reserved: t('освобождена вами'),
};

function occupancyOf(icao, idx) {
  const pk = state?.parking;
  const reserved = pk?.reserved?.some(r => r.icao === icao && r.idx === idx);
  if (reserved) return { status: 'reserved' };
  if (!pk || pk.icao !== icao) return { status: 'free' };
  return pk.occupancy[idx] ?? { status: 'free' };
}

function openParking(icao, p) {
  const occ = occupancyOf(icao, p.i);
  const reserved = occ.status === 'reserved';
  const who = occ.who ? ` · ${esc(occ.who)}` : '';
  const html = `<div class="pk-title">${esc(p.l || t('Стоянка'))}</div>
    <div class="pk-sub">${esc(icao)} · ${PARKING_TYPES[p.t] ?? t('Стоянка')}${p.r ? t(' · радиус {0} м', Math.round(p.r)) : ''}</div>
    <div class="pk-status">${t('Сейчас:')} <b>${OCC[occ.status] ?? occ.status}</b>${who}</div>
    <button class="pk-btn${reserved ? ' off' : ''}" data-icao="${esc(icao)}" data-idx="${p.i}" data-label="${esc(p.l || '')}" data-res="${reserved ? 0 : 1}">
      ${t(reserved ? 'Вернуть стоянку трафику' : 'Освободить стоянку')}</button>`;
  L.popup({ closeButton: true, autoPan: true }).setLatLng(p.p).setContent(html).openOn(map);
}

function setReserved(icao, idx, on, label) {
  return api('/api/parking', { icao, idx, reserved: on, label }).then(r => {
    flash(r.error ? t('Не удалось: {0}', r.error) : t(on ? 'Стоянка {0} освобождена' : 'Стоянка {0} снова доступна', label));
    refresh();
  });
}

map.on('popupopen', e => {
  const b = e.popup.getElement()?.querySelector('.pk-btn');
  if (!b) return;
  b.onclick = () => {
    map.closePopup();
    setReserved(b.dataset.icao, Number(b.dataset.idx), b.dataset.res === '1', b.dataset.label);
  };
});

/** Colour parking circles by status; draw parked (static) aircraft. */
function drawParking() {
  const pk = state.parking;
  const light = mapStyle === 'light';
  for (const { m, icao, p } of parkingMarkers.values()) {
    const st = occupancyOf(icao, p.i).status;
    const color = st === 'reserved' ? '#e8322c' : st === 'user' ? '#3d9bff' : st === 'free' ? (light ? '#2f6fd1' : '#5aa2ff') : '#9a9a9a';
    m.setStyle({ color, fillColor: color, fillOpacity: st === 'reserved' ? 0.6 : 0.35, weight: st === 'reserved' ? 2 : 1.2 });
    m.setRadius(st === 'reserved' ? 5 : 3.5);
  }
  const seen = new Set();
  for (const s of pk?.statics ?? []) {
    seen.add(s.key);
    if (staticMarkers.has(s.key)) continue;
    const sz = Math.round(acSize(s.icon, s.type) * 0.9);
    const icon = L.divIcon({ className: 'ac static', html: `<div class="sh" style="${acShadow({ gnd: true })}"><div class="pl" style="--s:${sz}px;transform:rotate(${s.hdg}deg)">${acSvg(s.icon, s.type)}</div></div>`, iconSize: [sz, sz], iconAnchor: [sz / 2, sz / 2] });
    const mk = L.marker([s.lat, s.lon], { icon, zIndexOffset: -100 }).addTo(map);
    mk.bindTooltip(`${esc(s.label)} · ${esc(s.type ?? '')} ${esc(s.airline ?? '')} ${t('(припаркован)')}`, { direction: 'top', offset: [0, -10] });
    mk.on('click', () => {
      const pm = parkingMarkers.get(s.key);
      if (pm) openParking(pm.icao, pm.p);
    });
    staticMarkers.set(s.key, mk);
  }
  for (const [key, mk] of staticMarkers) {
    if (!seen.has(key)) {
      mk.remove();
      staticMarkers.delete(key);
    }
  }
}

/** List of released spots in the settings panel. */
function drawReserved() {
  const el = document.getElementById('reservedList');
  if (!el) return;
  const list = state?.parking?.reserved ?? [];
  el.innerHTML = list.length
    ? list.map(r => `<li><span>${esc(r.label)} · ${esc(r.icao)}</span><button type="button" data-icao="${esc(r.icao)}" data-idx="${r.idx}" data-label="${esc(r.label)}">${t('Вернуть')}</button></li>`).join('')
    : `<li class="none">${t('Нет освобождённых стоянок. Освободить можно кликом по стоянке на карте или кнопкой «Моя стоянка».')}</li>`;
}
document.addEventListener('click', e => {
  const b = e.target.closest('#reservedList button');
  if (b) setReserved(b.dataset.icao, Number(b.dataset.idx), false, b.dataset.label);
});

function drawMap() {
  const seen = new Set();
  for (const f of state.flights) {
    seen.add(f.hex);
    let m = markers.get(f.hex);
    const key = `${f.hex === selected}|${f.shown}|${f.hidden}|${Math.round(f.hdg / 3)}|${f.cs}`;
    if (!m) {
      m = L.marker([f.lat, f.lon], { icon: planeIcon(f), zIndexOffset: f.shown ? 100 : 0 }).addTo(map);
      // mousedown: markers get new icons every second, a full click could be lost
      m.on('mousedown', e => {
        L.DomEvent.stopPropagation(e);
        select(f.hex);
      });
      m.key = key;
      markers.set(f.hex, m);
    } else {
      m.setLatLng([f.lat, f.lon]);
      if (m.key !== key) {
        m.setIcon(planeIcon(f));
        m.setZIndexOffset(f.hex === selected ? 1000 : f.shown ? 100 : 0);
        m.key = key;
      }
    }
  }
  for (const [hex, m] of markers) {
    if (!seen.has(hex)) {
      m.remove();
      markers.delete(hex);
    }
  }
  const u = state.user;
  if (u && Number.isFinite(u.lat)) {
    userMarker.setLatLng([u.lat, u.lon]);
    if (!map.hasLayer(userMarker) && state.app.mode === 'live') userMarker.addTo(map);
    // the player's heading: the marker's own element keeps Leaflet's translate, so rotate the inner one
    const uh = userMarker.getElement()?.querySelector('.uh');
    if (uh && Number.isFinite(u.heading)) uh.style.transform = `rotate(${Math.round(u.heading)}deg)`;
    radiusCircle.setLatLng([u.lat, u.lon]).setRadius(state.displayRadiusNm * 1852);
  }
  const sel = selected && state.flights.find(f => f.hex === selected);
  if (followSel && sel) map.panTo([sel.lat, sel.lon], { animate: true, duration: 0.8 });
  else if (followUser && u && Number.isFinite(u.lat)) map.panTo([u.lat, u.lon], { animate: true, duration: 0.8 });

  for (const a of state.airports) {
    const key = `${a.source}:${a.taxi}`;
    const have = loadedAirports.get(a.icao);
    if (have?.key === key) continue;
    loadedAirports.set(a.icao, { key, data: have?.data ?? null, layer: have?.layer ?? null });
    api(`/api/airport/${encodeURIComponent(a.icao)}`).then(g => {
      const cur = loadedAirports.get(a.icao);
      if (!cur || !g || g.error) return;
      cur.data = g;
      cur.layer?.remove();
      cur.layer = drawAirport(g);
    });
  }
}

function drawAirport(a) {
  const light = mapStyle === 'light';
  const g = L.layerGroup();
  if (a.graph) {
    for (const e of a.graph.edges) {
      if (e.t === 2) continue; // runway paths are drawn as runways
      L.polyline(e.p, { color: light ? '#b58a00' : '#c9a227', weight: 1.3, opacity: 0.8, interactive: false }).addTo(g);
    }
    for (const p of a.graph.parkings) {
      const m = L.circleMarker(p.p, { radius: 3.5, color: light ? '#2f6fd1' : '#5aa2ff', weight: 1.2, fillOpacity: 0.35, bubblingMouseEvents: false }).addTo(g);
      m.on('click', () => openParking(a.icao, p));
      parkingMarkers.set(`${a.icao}#${p.i}`, { m, p, icao: a.icao });
    }
  }
  for (const r of a.runways) {
    L.polyline(r.p, { color: light ? '#6b7280' : '#cfd3d8', weight: 5, opacity: 0.85, interactive: false }).addTo(g);
  }
  g.addTo(airportLayer);
  return g;
}

function redrawAirports() {
  for (const a of loadedAirports.values()) {
    if (!a.data) continue;
    a.layer?.remove();
    a.layer = drawAirport(a.data);
  }
}

// ------------------------------------------------------------------ header

function st(id, cls, text) {
  const el = $(id);
  el.className = `st ${cls}`;
  el.lastElementChild.textContent = text;
}

function drawTop() {
  const s = state;
  $('#ver').textContent = `v${s.app.version}${s.app.mode === 'dry' ? t(' · проверка без MSFS') : ''}`;
  if (s.app.mode === 'dry') st('#pSim', 'warn', t('Без MSFS'));
  else if (s.sim.connected) st('#pSim', 'ok', `MSFS ${s.sim.info?.name === 'SunRise' ? '2024' : s.sim.info?.name === 'KittyHawk' ? '2020' : ''}`);
  else st('#pSim', 'bad', t('Ожидание MSFS'));
  const bad = s.sources.filter(x => x.errors || x.suspendedSec).length;
  st('#pSrc', bad === s.sources.length ? 'bad' : bad ? 'warn' : 'ok', s.sources.map(x => `${x.name} ${x.suspendedSec ? t('выкл') : x.errors ? '✕' : x.count}`).join(' · '));
  $('#pSrc').title = s.sources.map(sourceLine).join('\n');
  st('#pQnh', s.qnh.value ? 'ok' : 'warn', s.qnh.value ? `QNH ${Math.round(s.qnh.value)} ${s.qnh.station}` : 'QNH —');
  const home = $('#pHome');
  home.hidden = !s.home;
  if (s.home) home.lastElementChild.textContent = t('Приоритет: {0}', s.home.icao);
  $('#pShown').textContent = s.counts.shown;
  const b = s.buffering;
  $('#pBuf').hidden = !b.waiting || s.counts.visible === 0;
  if (b.waiting) $('#pBuf').textContent = t('+{0} в буфере', b.waiting);
  drawBuffer(s);
  drawModelsWarn(s);
  $('#pCnt').textContent = t('{0} из {1}', t(s.app.mode === 'dry' ? 'в радиусе' : 'в симуляторе'), s.counts.visible);
  $('#bPauseLbl').textContent = t(s.app.paused ? 'Продолжить' : 'Пауза');
  $('#bPause').classList.toggle('active', s.app.paused);
}

// search with suggestions
$('#q').oninput = () => {
  drawSuggest();
  if (!$('#drawer').hidden && drawerPane === 'list') drawList();
};
$('#q').onkeydown = e => {
  if (e.key === 'Enter') {
    const first = $('#suggest [data-hex]');
    if (first) select(first.dataset.hex, true);
    $('#suggest').hidden = true;
  } else if (e.key === 'Escape') {
    $('#q').value = '';
    drawSuggest();
  }
};
$('#q').onblur = () => setTimeout(() => { $('#suggest').hidden = true; }, 150);
$('#q').onfocus = drawSuggest;
function matches(f, q) {
  return `${f.cs} ${f.type ?? ''} ${f.reg ?? ''} ${f.hex}`.toUpperCase().includes(q);
}
function drawSuggest() {
  const q = $('#q').value.trim().toUpperCase();
  const box = $('#suggest');
  if (!q || !state) {
    box.hidden = true;
    return;
  }
  const list = state.flights.filter(f => matches(f, q)).slice(0, 8);
  box.innerHTML = list.length
    ? list.map(f => `<div data-hex="${f.hex}"><b>${esc(f.cs)}</b><span>${esc(f.type ?? '')} ${esc(f.reg ?? '')} · ${fmtAlt(f)}</span></div>`).join('')
    : `<div><span>${t('Ничего не найдено')}</span></div>`;
  box.hidden = false;
}
$('#suggest').onpointerdown = e => {
  const d = e.target.closest('[data-hex]');
  if (!d) return;
  select(d.dataset.hex, true);
  $('#suggest').hidden = true;
};

// ------------------------------------------------------------------ flight panel

function select(hex, pan) {
  selected = hex || null;
  followSel = false;
  const f = selected && state?.flights.find(x => x.hex === selected);
  if (f && pan) {
    map.setView([f.lat, f.lon], Math.max(map.getZoom(), 11));
    followUser = false;
  }
  syncFollow();
  if (state) {
    drawMap();
    drawCard();
    if (!$('#drawer').hidden && drawerPane === 'list') drawList();
  }
}

$('#cClose').onclick = () => select(null);
$('#cFollow').onclick = () => {
  followSel = !followSel;
  if (followSel) followUser = false;
  syncFollow();
};
$('#cCenter').onclick = () => {
  const f = selected && state?.flights.find(x => x.hex === selected);
  if (f) map.setView([f.lat, f.lon], Math.max(map.getZoom(), 13));
};
$('#cMark').onclick = () => openMark(selected && state?.flights.find(x => x.hex === selected)?.cs);

// ------------------------------------------------------------------ traffic control (hide / delete)

function flightAction(hex, action) {
  return api('/api/flight', { hex, action }).then(r => {
    const done = { hide: 'скрыт', show: 'снова показывается', delete: 'удалён', restore: 'восстановлен' }[action];
    flash(r.error ? t('Не удалось: {0}', r.error) : `${r.cs} ${t(done)}`);
    if (action === 'delete' && hex === selected) select(null);
    return refresh();
  });
}
$('#cHide').onclick = () => {
  const f = selected && state?.flights.find(x => x.hex === selected);
  if (f) flightAction(f.hex, f.hidden ? 'show' : 'hide');
};
$('#cDelete').onclick = () => {
  const f = selected && state?.flights.find(x => x.hex === selected);
  if (f && confirm(t('Удалить {0} из симулятора? Его данные будут игнорироваться до перезапуска программы (вернуть можно в списке «Трафик»).', f.cs))) flightAction(f.hex, 'delete');
};
// select the aircraft closest to the user's own aircraft that is in the sim
$('#bNearest').onclick = () => {
  const u = state?.user;
  if (!u || !Number.isFinite(u.lat)) return flash(t('Позиция вашего самолёта неизвестна'));
  const d = f => ((f.lat - u.lat) * 111320) ** 2 + ((f.lon - u.lon) * 111320 * Math.cos(u.lat * Math.PI / 180)) ** 2;
  const list = state.flights.filter(f => f.shown);
  if (!list.length) return flash(t('В симуляторе нет самолётов трафика'));
  const f = list.reduce((a, b) => (d(b) < d(a) ? b : a));
  select(f.hex, true);
};

/** Hidden and deleted aircraft with buttons to bring them back (top of the traffic list). */
function drawControl() {
  const c = state?.control;
  const items = [
    ...(c?.hidden ?? []).map(h => `<li><span>${esc(h.cs)}<em>${t('скрыт')}${h.tracked ? '' : t(', нет данных')}</em></span><button type="button" data-hex="${esc(h.hex)}" data-act="show">${t('Показать')}</button></li>`),
    ...(c?.deleted ?? []).map(h => `<li><span>${esc(h.cs)}<em>${t('удалён')}</em></span><button type="button" data-hex="${esc(h.hex)}" data-act="restore">${t('Вернуть')}</button></li>`),
  ];
  $('#ctlBox').hidden = !items.length;
  $('#ctlList').innerHTML = items.join('');
}
$('#ctlList').onclick = e => {
  const b = e.target.closest('button[data-act]');
  if (b) flightAction(b.dataset.hex, b.dataset.act);
};

function drawCard() {
  const card = $('#card');
  const f = selected && state.flights.find(x => x.hex === selected);
  document.body.classList.toggle('card-open', !!f);
  if (!f) {
    card.hidden = true;
    return;
  }
  card.hidden = false;
  const dry = state.app.mode === 'dry';
  $('#cCs').textContent = f.cs;
  $('#cSub').textContent = [f.reg, f.hex.toUpperCase()].filter(Boolean).join(' · ');
  $('#cType').textContent = f.type ?? t('Тип неизвестен');
  $('#cModelShort').textContent = f.model ?? t(dry ? 'подбор модели — только с MSFS' : f.shown ? '' : 'не создан в симуляторе');
  const badge = $('#cBadge');
  badge.textContent = t(f.hidden ? 'Скрыт' : f.shown ? (dry ? 'В радиусе' : 'В симуляторе') : 'Только данные');
  badge.className = `badge${f.shown && !f.hidden ? '' : ' off'}`;
  $('#cHide').classList.toggle('on', !!f.hidden);
  $('#cHideLbl').textContent = t(f.hidden ? 'Показать' : 'Скрыть');

  const ph = $('#cPhase');
  ph.textContent = PHASES[f.phase] ?? f.phase ?? '—';
  ph.className = `pb-phase${EVENT_PHASES.has(f.phase) ? ' ev' : ''}`;
  const ev = f.events?.[0];
  $('#cProcShort').textContent = ev ? t('{0} · ВПП {1}', t(ev.kind === 'takeoff' ? 'Взлёт' : ev.forced ? 'Принуд. посадка' : 'Посадка'), ev.runway)
    : f.prio < 2 && state.home ? t('Аэропорт {0} · приоритет', state.home.icao)
    : f.dist === null ? '' : t('{0} NM от вас', (f.dist / 1852).toFixed(1));

  const cell = (label, value, small = '') => `<div><span>${t(label)}</span><b>${value}</b>${small ? `<small>${small}</small>` : ''}</div>`;
  $('#cGrid').innerHTML = [
    cell('Высота', f.gnd ? t('на земле') : fmtAlt(f)),
    cell('Над землёй', f.gnd ? '0 ft' : f.agl === null ? '—' : `${fmtNum(f.agl)} ft`),
    cell('Скорость', `${f.gs} kt`, `${Math.round(f.gs * 1.852)} ${t('км/ч')}`),
    cell('Верт. скорость', `${f.vs > 0 ? '+' : ''}${fmtNum(f.vs)}`, 'ft/min'),
    cell('Курс', `${String(f.hdg).padStart(3, '0')}°`),
    cell('Возраст данных', t('{0} с', f.dataAge)),
    ...(f.sep && (f.sep.lag >= 1 || f.sep.behind) ? [cell('Очередь', f.sep.behind ? t('ждёт') : t('{0} с', `+${Math.round(f.sep.lag)}`),
      f.sep.behind ? `${waitText(f.sep.behind)} · ${t('{0} с', `+${Math.round(f.sep.lag)}`)}` : t('отставание от реального'))] : []),
  ].join('');
  $('#cAc').innerHTML = [
    cell('Тип', esc(f.type ?? '—')),
    cell('Регистрация', esc(f.reg ?? '—')),
    cell('Код ICAO 24', esc(f.hex.toUpperCase())),
    cell('Расстояние', f.dist === null ? '—' : `${(f.dist / 1852).toFixed(1)} NM`),
  ].join('');
  const rows = [];
  if (f.model) rows.push(`<div><span>${t('Модель в MSFS')}</span>${esc(f.model)}<br><span style="text-transform:none;letter-spacing:0">${t('подбор: {0}', esc(f.how))}</span></div>`);
  for (const e of f.events ?? []) {
    if (!e.forced) rows.push(`<div><span>${t(e.kind === 'takeoff' ? 'Взлёт' : 'Посадка')}</span>${t('ВПП {0}', esc(e.runway))}</div>`);
    else {
      const trig = t(e.trigger?.startsWith('height') ? 'по высоте' : 'у торца ВПП');
      const end = t(e.taxi === 'taxiway' ? ', руление с полосы и остановка' : e.taxi === 'runway' ? ', остановка на полосе (нет схемы рулёжек)' : '');
      rows.push(`<div><span>${t('Принудительная посадка')}</span>${t('ВПП {0} · сработала {1}{2}', esc(e.runway), trig, end)}</div>`);
    }
  }
  if (f.snap) {
    rows.push(`<div><span>${t('Рулёжки {0}', esc(f.snap.icao))}</span>${t('отклонение от осевой {0} м · маршрут {1} м', f.snap.dev, f.snap.route)}${f.snap.parking ? t(' · на стоянке') : ''}</div>`);
  }
  $('#cProc').innerHTML = rows.length ? rows.join('') : `<div class="none">${t('Нет данных')}</div>`;
}

// ------------------------------------------------------------------ right panel

const TITLES = { list: t('Трафик'), settings: t('Настройки'), log: t('Журнал') };
let drawerPane = null;
function openDrawer(name) {
  if (drawerPane === name && !$('#drawer').hidden) {
    closeDrawer();
    return;
  }
  drawerPane = name;
  $('#drawer').hidden = false;
  document.body.classList.add('drawer-open');
  $('#dTitle').textContent = TITLES[name];
  document.querySelectorAll('.pane').forEach(p => p.classList.toggle('on', p.id === `pane-${name}`));
  document.querySelectorAll('.toolbar [data-open]').forEach(b => b.classList.toggle('on', b.dataset.open === name));
  if (name === 'settings') loadSettings();
  if (name === 'log') loadLog();
  if (name === 'list' && state) {
    drawList();
    drawControl();
  }
  store.set('drawer', name);
}
function closeDrawer() {
  $('#drawer').hidden = true;
  document.body.classList.remove('drawer-open');
  drawerPane = null;
  document.querySelectorAll('.toolbar [data-open]').forEach(b => b.classList.remove('on'));
  store.set('drawer', null);
}
document.querySelectorAll('.toolbar [data-open]').forEach(b => { b.onclick = () => openDrawer(b.dataset.open); });
$('#dClose').onclick = closeDrawer;

function drawList() {
  const q = $('#q').value.trim().toUpperCase();
  const list = state.flights
    .filter(f => !q || matches(f, q))
    .sort((a, b) => (b.shown - a.shown) || (a.dist ?? 1e9) - (b.dist ?? 1e9));
  $('#rows').innerHTML = list.map(f => `
    <tr data-hex="${f.hex}" class="${f.shown ? 'shown' : 'tracked'}${f.hidden ? ' hid' : ''}${f.hex === selected ? ' sel' : ''}">
      <td><span class="dot"></span>${esc(f.cs)}${prioTag(f)}</td>
      <td>${esc(f.type ?? '—')}</td>
      <td class="ph${EVENT_PHASES.has(f.phase) ? ' ev' : ''}">${esc(PHASES[f.phase] ?? f.phase ?? '')}</td>
      <td class="r">${fmtAlt(f)}</td>
      <td class="r">${f.gs}</td>
      <td class="r">${f.dist === null ? '—' : (f.dist / 1852).toFixed(1)}</td>
    </tr>`).join('');
}
// pointerdown: the list is re-rendered every second, a click (down+up) could land on a replaced row
$('#rows').onpointerdown = e => {
  const tr = e.target.closest('tr');
  if (tr) select(tr.dataset.hex, true);
};

// ------------------------------------------------------------------ toolbar actions

$('#bMap').onclick = () => setMapStyle(mapStyle === 'light' ? 'dark' : 'light');
$('#bAirports').onclick = () => {
  const on = !map.hasLayer(airportLayer);
  on ? airportLayer.addTo(map) : airportLayer.remove();
  $('#bAirports').classList.toggle('on', on);
  store.set('airports', on);
};
$('#bLabels').onclick = () => {
  const off = document.body.classList.toggle('nolabels');
  $('#bLabels').classList.toggle('on', !off);
  store.set('labels', !off);
};
function openMark(prefill) {
  $('#markNote').value = prefill ? `${prefill}: ` : '';
  $('#dMark').showModal();
}
$('#bMark').onclick = () => openMark();
$('#dMark').addEventListener('close', () => {
  if ($('#dMark').returnValue !== 'ok') return;
  api('/api/mark', { note: $('#markNote').value }).then(r => flash(t('Метка #{0} сохранена', r.mark)));
});
$('#bPause').onclick = () => api('/api/pause', { paused: !state?.app.paused }).then(refresh);
$('#bRemove').onclick = () => {
  if (confirm(t('Удалить из симулятора все созданные самолёты? Они появятся снова, если не включена пауза.'))) api('/api/remove-all', {});
};
$('#bLogs').onclick = () => api('/api/open-logs', {});
$('#bMyStand').onclick = () => api('/api/parking/mine', {}).then(r => {
  const why = t({ 'parking needs MSFS': 'нужен MSFS', 'no parking data here': 'нет схемы аэропорта' }[r.error] ?? 'рядом нет стоянки (80 м)');
  flash(r.error ? t('Моя стоянка: {0}', why) : t('Стоянка {0} ({1}) освобождена', r.label, r.icao));
  refresh();
});

function flash(text) {
  $('#ver').textContent = text;
  setTimeout(() => state && drawTop(), 4000);
}

// ------------------------------------------------------------------ settings

const SETTINGS = [
  { type: 'lang' },
  { type: 'autostart' },
  { group: 'Показ' },
  { key: 'displayRadiusNm', label: 'Радиус показа', type: 'range', min: 5, max: 100, step: 5, unit: 'NM' },
  { key: 'maxAircraft', label: 'Максимум самолётов', type: 'range', min: 5, max: 150, step: 5 },
  { key: 'bufferDelaySec', label: 'Задержка показа', type: 'range', min: 20, max: 120, step: 5, unit: 'с', restart: true,
    hint: 'Больше — плавнее и меньше «додумывания» на земле; меньше — ближе к реальному времени.' },
  { group: 'Аэропорт' },
  { key: 'taxiSnap', label: 'Привязка к рулёжкам', type: 'range', min: 0, max: 1, step: 0.05, scale: ['живые данные', 'строго по осевой'],
    hint: 'Маршрут всегда идёт по схеме рулёжек из MSFS; ползунок задаёт, насколько самолёт прижимается к осевой.' },
  { key: 'groundSeparation.enabled', label: 'Трафик видит мой самолёт и друг друга на земле', type: 'check',
    hint: 'Самолёты на земле не проезжают сквозь вас и другой трафик: тормозят и ждут позади (очередь на вылет). Реальная траектория не меняется — самолёт просто воспроизводится позже; отставание потом нагоняется там, где это не видно.' },
  { key: 'groundSeparation.gapFactor', label: 'Дистанция в очереди', type: 'range', min: 0.2, max: 1.5, step: 0.1, unit: '× длины ВС',
    hint: 'От хвоста впереди стоящего до носа — в длинах своего самолёта (не меньше 8 м).' },
  { key: 'groundSeparation.catchUpRate', label: 'Нагон отставания на рулении', type: 'range', min: 1, max: 1.5, step: 0.05, unit: '×',
    hint: 'Насколько быстрее реального рулит самолёт, пока не наверстает время, потерянное в очереди. Пока он стоит, время нагоняется быстрее само.' },
  { key: 'procedures', label: 'Взлёт и посадка по полосе', type: 'check', hint: 'Разбег, подъём носа, касание в зоне приземления, пробег.' },
  { key: 'forcedLanding.enabled', label: 'Принудительная посадка', type: 'check',
    hint: 'Если данные обрываются на заходе, самолёт всё равно садится: глиссада, касание, пробег, руление с полосы и остановка.' },
  { key: 'forcedLanding.triggerAglFt', label: 'Высота срабатывания', type: 'range', min: 100, max: 3000, step: 50, unit: 'ft',
    hint: 'Над полосой, на прямой к ВПП.' },
  { key: 'forcedLanding.thresholdDistM', label: 'Или расстояние до торца ВПП', type: 'range', min: 100, max: 1000, step: 50, unit: 'м' },
  { key: 'forcedLanding.stopHoldSec', label: 'Стоять после остановки', type: 'range', min: 10, max: 300, step: 10, unit: 'с',
    hint: 'Потом самолёт удаляется, если по нему не пришли новые данные.' },
  { key: 'priorityAirport', label: 'Приоритет аэропорта, где я нахожусь', type: 'check',
    hint: 'Сначала создаются самолёты на земле этого аэропорта, затем заходящие и вылетающие (до 12 NM, ниже 5000 ft), потом остальные.' },
  { group: 'Припаркованные самолёты' },
  { key: 'static.enabled', label: 'Заполнять стоянки аэропорта приоритета и назначения', type: 'check',
    hint: 'Статичные самолёты на свободных стоянках. Нужна схема аэропорта из MSFS. Живой трафик всегда главнее.' },
  { key: 'static.destination', label: 'Аэропорт назначения (ICAO, необязательно)', type: 'text',
    hint: 'Если указан, в полёте заполняется именно он, как только окажется в радиусе. Пусто - определяется автоматически по курсу и снижению.' },
  { key: 'static.approachNm', label: 'Заполнять аэропорт назначения заранее, NM', type: 'range', min: 10, max: 60, step: 5,
    hint: 'На снижении стоянки аэропорта впереди по курсу заполняются с этого расстояния, чтобы к посадке самолёты уже стояли. Не дальше радиуса показа трафика.' },
  { key: 'static.density', label: 'Заполненность стоянок', type: 'range', min: 0, max: 1, step: 0.05, scale: ['пусто', 'все стоянки'] },
  { key: 'static.max', label: 'Максимум припаркованных', type: 'range', min: 0, max: 150, step: 5 },
  { key: 'static.ga', label: 'Лёгкие самолёты на перронах GA', type: 'check' },
  { key: 'static.cargo', label: 'Грузовые на грузовых перронах', type: 'check' },
  { key: 'static.coldDark', label: 'Cold & dark', type: 'check',
    hint: 'Двигатели выключены, все огни погашены. Если ИИ симулятора снова запустит двигатели, они будут заглушены.' },
  { key: 'static.flipHeading', label: 'Развернуть припаркованные на 180°', type: 'check', hint: 'Если в каком-то сценарии они стоят хвостом к терминалу.' },
  { key: 'static.fleetFile', label: 'Файл статистики авиакомпаний и типов (необязательно)', type: 'text',
    hint: 'JSON: {"ICAO": [{"airline": "DAL", "model": "B763", "pie": 0.05}, ...]}. Читается с диска, не копируется. Без файла статистика копится из живого трафика.' },
  { type: 'reserved' },
  { group: 'Источники данных' },
  { key: 'sources.adsbfi.enabled', label: 'adsb.fi', type: 'check', restart: true },
  { key: 'sources.adsbfi.intervalSec', label: 'Интервал adsb.fi', type: 'number', min: 2, max: 60, unit: 'с', restart: true },
  { key: 'sources.adsblol.enabled', label: 'adsb.lol', type: 'check', restart: true },
  { key: 'sources.adsblol.intervalSec', label: 'Интервал adsb.lol', type: 'number', min: 5, max: 60, unit: 'с', restart: true },
  { key: 'sources.opensky.enabled', label: 'OpenSky', type: 'check', restart: true },
  { key: 'sources.opensky.clientId', label: 'OpenSky client id', type: 'text', restart: true },
  { key: 'sources.opensky.clientSecret', label: 'OpenSky client secret', type: 'password', restart: true },
  { group: 'Модели самолётов' },
  { type: 'community' },
  { key: 'modelSources.fsltl', label: 'FSLTL', type: 'check' },
  { key: 'modelSources.aig', label: 'AIG AI Traffic', type: 'check' },
  { key: 'modelSources.fstraffic', label: 'FS Traffic (Just Flight)', type: 'check' },
  { key: 'modelSources.msfs', label: 'Стандартные самолёты MSFS', type: 'check',
    hint: 'Только MSFS 2024: самолёты и ливреи авиакомпаний самого симулятора, когда в наборах выше нужной ливреи нет. Список берётся у симулятора при подключении.' },
  { key: 'modelPriority', label: 'Если ливрея есть в нескольких наборах, брать из', type: 'select', csv: true,
    options: [['fsltl,aig,fstraffic', 'FSLTL → AIG → FS Traffic'], ['aig,fsltl,fstraffic', 'AIG → FSLTL → FS Traffic'], ['fstraffic,aig,fsltl', 'FS Traffic → AIG → FSLTL'],
      ['aig,fstraffic,fsltl', 'AIG → FS Traffic → FSLTL'], ['fstraffic,fsltl,aig', 'FS Traffic → FSLTL → AIG'], ['fsltl,fstraffic,aig', 'FSLTL → FS Traffic → AIG']],
    hint: 'Наборы ищутся в папке Community по имени: fsltl-traffic-base, aig-*, *fstraffic*. Применяется сразу, без перезапуска.' },
  { key: 'liveries.liveUpdate', label: 'Обновлять тип и ливрею на лету', type: 'check',
    hint: 'Когда источник позже сообщает тип самолёта, модель подбирается заново и самолёт пересоздаётся; статистика авиакомпаний копится каждую секунду. Выключите для экономии ресурсов: модель остаётся той, что выбрана при появлении.' },
  { group: 'Самолёты в симуляторе' },
  { key: 'liveries.allowBlank', label: 'Разрешить белые (пустые) ливреи', type: 'check',
    hint: 'Выключено: только ливреи авиакомпаний с текстурами. Лёгкие самолёты FSLTL есть только белыми — они тогда не появляются. Уже созданные самолёты не меняются.' },
  { key: 'startEngines', label: 'Запускать двигатели', type: 'check' },
  { key: 'setSystems', label: 'Шасси, закрылки и огни', type: 'check' },
  { key: 'tailNumber', label: 'Опознавательный номер (TCAS, метки)', type: 'select',
    options: [['callsign', 'Позывной рейса авиакомпании'], ['registration', 'Регистрация']],
    hint: 'Позывной: рейсы авиакомпаний показываются как BAW247, остальные — по регистрации. На ливреях с нарисованной регистрацией тогда тоже будет позывной. Применяется сразу.' },
  { key: 'ignoreCallsigns', label: 'Не показывать позывные', type: 'list', hint: 'Через запятую — например, свой рейс при полёте в онлайне.' },
  { key: 'groundVehicles.mode', label: 'Наземные машины с ADS-B', type: 'select',
    options: [['vehicles', 'Показывать машинами'], ['hide', 'Не показывать'], ['aircraft', 'Как самолёты (старое поведение)']],
    hint: 'Машины аэропорта (follow-me, пожарные, тягачи) узнаются по категории ADS-B или типу GND. Вышки и препятствия не показываются никогда.' },
  { key: 'groundVehicles.maxDistanceNm', label: 'Машины не дальше', type: 'number', min: 1, max: 10, unit: 'NM' },
  { group: 'Коррекция' },
  { key: 'groundOffsetFt', label: 'Поправка высоты на земле', type: 'number', min: -20, max: 20, step: 0.5, unit: 'ft', hint: 'Если самолёты на земле висят (минус) или проваливаются (плюс).' },
  { key: 'pitchSign', label: 'Знак тангажа', type: 'select', options: [[-1, '-1 (обычно)'], [1, '+1']] },
  { key: 'bankSign', label: 'Знак крена', type: 'select', options: [[-1, '-1 (обычно)'], [1, '+1']] },
  { group: 'Диагностика' },
  { key: 'debug', label: 'Подробный вывод в консоль', type: 'check' },
];


const SOURCE_NAMES = { fsltl: 'FSLTL', aig: 'AIG', fstraffic: 'FS Traffic', msfs: 'MSFS', other: '?' };
const MODEL_ERRORS = {
  'community-not-found': 'Папка Community не найдена автоматически.',
  'community-missing': 'Указанная папка Community не существует.',
  'no-models': 'В папке Community нет моделей трафика (FSLTL, AIG или FS Traffic). В MSFS 2024 будут использованы стандартные самолёты симулятора.',
};

/** Status of the models: folder, found packages, error. */
function modelsStatus(m) {
  if (!m) return '';
  const parts = [];
  if (m.error) parts.push(`<b class="bad">${esc(t(MODEL_ERRORS[m.error] ?? m.error))}</b>`);
  if (m.community) parts.push(esc(m.auto ? t('Найдена автоматически: {0}', m.community) : t('Используется: {0}', m.community)));
  for (const p of m.packages ?? []) parts.push(esc(`${SOURCE_NAMES[p.source] ?? p.source}: ${p.name} — ${p.off ? t('выключен') : t('{0} ливрей', p.liveries)}`));
  return parts.join('<br>');
}

/** Windows folder dialog -> Community folder saved, models loaded again. */
function pickCommunity() {
  const m = state?.models;
  return api('/api/pick-folder', { start: m?.community ?? '' }).then(r => {
    if (r.cancelled) return null;
    if (r.error) return alert(t('Папка не подходит: {0}', r.error));
    if (!r.models && !confirm(t('В папке {0} не найдено ни FSLTL, ни AIG, ни FS Traffic. Всё равно использовать её?', r.community))) return null;
    return api('/api/config', { communityFolder: r.community }).then(() => {
      refresh();
      if (drawerPane === 'settings') loadSettings();
      return r.community;
    });
  });
}

$('#bPickCommunity').onclick = () => pickCommunity();

function drawModelsWarn(s) {
  const m = s.models;
  const box = $('#modelsWarn');
  box.hidden = !m?.error;
  if (m?.error) $('#mwSub').textContent = t(MODEL_ERRORS[m.error] ?? m.error);
}

let cfgEffective = null;
const getKey = (obj, key) => key.split('.').reduce((o, k) => (o == null ? undefined : o[k]), obj);
function setKey(obj, key, v) {
  const parts = key.split('.');
  let o = obj;
  for (const p of parts.slice(0, -1)) o = o[p] ??= {};
  o[parts[parts.length - 1]] = v;
}

function loadSettings() {
  api('/api/config').then(c => {
    cfgEffective = c.effective;
    const html = [];
    let open = false;
    for (const s of SETTINGS) {
      if (s.group) {
        if (open) html.push('</fieldset>');
        html.push(`<fieldset><legend>${t(s.group)}</legend>`);
        open = true;
        continue;
      }
      if (s.type === 'community') {
        const m = state?.models;
        html.push(`<div class="field"><label for="f_communityFolder"><span>${t('Папка Community')}</span></label>
          <div class="row"><input type="text" id="f_communityFolder" data-key="communityFolder" value="${esc(c.effective.communityFolder ?? '')}" placeholder="${esc(t('Автоматически'))}${m?.auto && m.community ? ': ' + esc(m.community) : ''}">
          <button type="button" class="btn" id="bBrowse">${t('Обзор…')}</button></div>
          <div class="hint">${t('Пусто — искать автоматически. Если программа не находит папку, выберите её вручную.')}</div>
          <div class="hint" id="modelsStatus">${modelsStatus(m)}</div></div>`);
        continue;
      }
      if (s.type === 'autostart') {
        html.push(`<div class="field check"><label for="f_autostart"><span>${t('Запускать вместе с симулятором')}</span>
          <span class="switch"><input type="checkbox" id="f_autostart" disabled><i></i></span></label>
          <div class="hint">${t('Программа добавляется в EXE.xml симулятора: MSFS сам запускает её при старте. Применяется сразу.')}</div>
          <div class="hint" id="autostartStatus"></div></div>`);
        continue;
      }
      if (s.type === 'reserved') {
        html.push(`<div class="field"><label><span>${t('Освобождённые стоянки')}</span></label><ul class="resv" id="reservedList"></ul></div>`);
        continue;
      }
      if (s.type === 'lang') {
        const cur = c.effective.ui?.lang ?? 'auto';
        const opts = [['auto', t('Авто (как в браузере)')], ['ru', 'Русский'], ['en', 'English']];
        html.push(`<div class="field"><label for="f_lang">${LANG === 'ru' ? 'Язык / Language' : 'Language'}</label><select id="f_lang">
          ${opts.map(([ov, ol]) => `<option value="${ov}" ${ov === cur ? 'selected' : ''}>${ol}</option>`).join('')}</select></div>`);
        continue;
      }
      const v = getKey(c.effective, s.key);
      const label = t(s.label), unit = t(s.unit);
      const id = `f_${s.key.replace(/\./g, '_')}`;
      const rs = s.restart ? `<span class="restart">${t('после перезапуска')}</span>` : '';
      const hint = s.hint ? `<div class="hint">${t(s.hint)}</div>` : '';
      if (s.type === 'check') {
        html.push(`<div class="field check"><label for="${id}"><span>${label}${rs}</span>
          <span class="switch"><input type="checkbox" id="${id}" data-key="${s.key}" ${v ? 'checked' : ''}><i></i></span></label>${hint}</div>`);
      } else if (s.type === 'range') {
        const scale = s.scale ? `<div class="scale"><span>${t(s.scale[0])}</span><span>${t(s.scale[1])}</span></div>` : '';
        html.push(`<div class="field"><label for="${id}"><span>${label}${rs}</span><span class="val" id="${id}_v">${v}${unit ? ' ' + unit : ''}</span></label>
          <input type="range" id="${id}" data-key="${s.key}" min="${s.min}" max="${s.max}" step="${s.step}" value="${v}">${scale}${hint}</div>`);
      } else if (s.type === 'select') {
        const cur = s.csv ? (v ?? []).join(',') : v;
        html.push(`<div class="field"><label for="${id}">${label}${rs}</label><select id="${id}" data-key="${s.key}" ${s.csv ? 'data-type="list"' : 'data-num="1"'}>
          ${s.options.map(([ov, ol]) => `<option value="${ov}" ${ov === cur ? 'selected' : ''}>${t(ol)}</option>`).join('')}</select>${hint}</div>`);
      } else {
        const val = s.type === 'list' ? (v ?? []).join(', ') : v ?? '';
        const t = s.type === 'number' ? 'number' : s.type === 'password' ? 'password' : 'text';
        html.push(`<div class="field"><label for="${id}"><span>${label}${unit ? ', ' + unit : ''}${rs}</span></label>
          <input type="${t}" id="${id}" data-key="${s.key}" data-type="${s.type}" value="${esc(val)}" ${s.min !== undefined ? `min="${s.min}" max="${s.max}" step="${s.step ?? 1}"` : ''}>${hint}</div>`);
      }
    }
    if (open) html.push('</fieldset>');
    $('#form').innerHTML = html.join('');
    drawReserved();
    loadAutostart();
    $('#bBrowse').onclick = () => pickCommunity();
    $('#f_lang').onchange = e => api('/api/config', { ui: { lang: e.target.value } }).then(() => location.reload());
    $('#form').querySelectorAll('input[type=range]').forEach(r => {
      const s = SETTINGS.find(x => x.key === r.dataset.key);
      r.oninput = () => { $(`#${r.id}_v`).textContent = r.value + (s.unit ? ' ' + t(s.unit) : ''); };
    });
  });
}

const AUTOSTART_ERRORS = {
  'no-sim': 'MSFS не найден (нет UserCfg.opt ни в одной из папок Steam / MS Store).',
  'no-exe': 'Не найден LiveTraffic MSFS.exe в папке программы.',
};

/** "Start with the simulator": the switch shows the EXE.xml state, a change is written at once. */
function drawAutostart(r) {
  const box = $('#f_autostart');
  if (!box) return;
  box.checked = !!r.enabled;
  box.disabled = !r.sims?.length;
  const lines = [];
  if (r.error) lines.push(`<b class="bad">${esc(t(AUTOSTART_ERRORS[r.error] ?? r.error))}</b>`);
  else if (!r.sims?.length) lines.push(esc(t(AUTOSTART_ERRORS['no-sim'])));
  for (const s of r.sims ?? []) {
    const other = s.enabled && s.otherCopy ? ' — ' + t('указан другой экземпляр программы: {0}', s.path) : '';
    lines.push(esc(`${s.label}: ${s.enabled ? t('включено') : t('выключено')}${other}`));
  }
  $('#autostartStatus').innerHTML = lines.join('<br>');
}

function loadAutostart() {
  api('/api/autostart').then(drawAutostart);
  $('#f_autostart').onchange = e => {
    e.target.disabled = true;
    api('/api/autostart', { enabled: e.target.checked }).then(drawAutostart);
  };
}

$('#form').onsubmit = e => e.preventDefault();
$('#bSave').onclick = () => {
  if (!cfgEffective) return;
  const changes = {};
  $('#form').querySelectorAll('[data-key]').forEach(el => {
    const key = el.dataset.key;
    let v;
    if (el.type === 'checkbox') v = el.checked;
    else if (el.type === 'range' || el.type === 'number' || el.dataset.num) v = Number(el.value);
    else if (el.dataset.type === 'list') v = el.value.split(',').map(x => x.trim()).filter(Boolean);
    else v = el.value;
    if (JSON.stringify(v) !== JSON.stringify(getKey(cfgEffective, key))) setKey(changes, key, v);
  });
  const m = $('#saveMsg');
  if (!Object.keys(changes).length) {
    m.textContent = t('Изменений нет');
    m.className = 'msg';
    return;
  }
  api('/api/config', changes).then(r => {
    if (r.restart?.length) {
      m.textContent = t('Сохранено. Часть настроек — после перезапуска.');
      m.className = 'msg warn';
    } else {
      m.textContent = t('Сохранено и применено');
      m.className = 'msg ok';
    }
    loadSettings();
  });
};

// ------------------------------------------------------------------ log

function loadLog() {
  api('/api/log').then(r => {
    const el = $('#log');
    const atBottom = el.scrollHeight - el.scrollTop - el.clientHeight < 40;
    el.innerHTML = r.lines.map(l => {
      const c = / WRN /.test(l) ? 'w' : / ERR /.test(l) ? 'e' : '';
      return c ? `<span class="${c}">${esc(l)}</span>` : esc(l);
    }).join('\n');
    if (atBottom) el.scrollTop = el.scrollHeight;
  });
}

// ------------------------------------------------------------------ priority & buffering

function prioTag(f) {
  if (!state.home || f.prio === undefined || f.prio >= 2) return '';
  return f.prio === 0 ? `<em class="tag" title="${t('На земле в аэропорту приоритета')}">${esc(state.home.icao)}</em>`
    : `<em class="tag air" title="${t('Заход или вылет в аэропорту приоритета')}">${esc(state.home.icao)}</em>`;
}

function plural(n, one, few, many) {
  const m10 = n % 10;
  const m100 = n % 100;
  if (m10 === 1 && m100 !== 11) return one;
  if (m10 >= 2 && m10 <= 4 && (m100 < 12 || m100 > 14)) return few;
  return many;
}

/** Big notice while nothing can be shown yet: data is being buffered. */
/** One source's state in words: "adsb.fi: HTTP 429 · retry in 60 s". */
function sourceLine(x) {
  if (x.suspendedSec) return t('{0}: не отвечает ({1}) · выключен на {2} мин', x.name, x.error ?? '?', Math.ceil(x.suspendedSec / 60));
  if (x.errors) return t('{0}: {1} · повтор через {2} с', x.name, x.error ?? '?', x.nextInSec);
  if (x.okAgoSec === null) return t('{0}: ждём ответ', x.name);
  return t('{0}: {1} самолётов', x.name, x.count);
}

/** Why there is no traffic at all: no answer yet, sources failing, or nobody within range. */
function noDataReason(sources, radiusNm) {
  const answered = sources.filter(x => x.okAgoSec !== null && !x.errors && !x.suspendedSec);
  const failing = sources.filter(x => x.errors || x.suspendedSec);
  if (!answered.length && failing.length) {
    return [t('Источники ADS-B не отвечают'), failing.map(sourceLine).join(' · ')];
  }
  if (answered.length && answered.every(x => x.count === 0)) {
    return [t('Рядом нет самолётов'), t('Источники отвечают, но в радиусе {0} nm никого нет: здесь нет покрытия ADS-B (океан, малонаселённые районы)', radiusNm)];
  }
  if (failing.length) return [t('Загрузка данных ADS-B…'), failing.map(sourceLine).join(' · ')];
  return [t('Загрузка данных ADS-B…'), t('Ждём первый ответ от источников')];
}

function drawBuffer(s) {
  const b = s.buffering;
  const box = $('#buffer');
  const show = s.app.mode === 'dry' || s.sim.connected;
  if (!show || s.app.paused || s.counts.visible > 0 || (!b.waiting && !b.noData)) {
    box.hidden = true;
    return;
  }
  box.hidden = false;
  if (b.noData) {
    const [title, sub] = noDataReason(s.sources, b.fetchRadiusNm);
    $('#bufTitle').textContent = title;
    $('#bufSub').textContent = sub;
    $('#bufBar').style.width = '0%';
    return;
  }
  const left = b.nextInSec;
  $('#bufTitle').textContent = t('Буферизация · {0} с', left);
  $('#bufSub').textContent = t('{0} {1} с задержкой {2} с — так движение получается плавным', b.waiting, t(plural(b.waiting, 'самолёт появится', 'самолёта появятся', 'самолётов появятся')), b.delaySec);
  $('#bufBar').style.width = `${Math.max(0, Math.min(100, (1 - left / b.delaySec) * 100))}%`;
}

// ------------------------------------------------------------------ loop

let failures = 0;
function refresh() {
  return api('/api/state').then(s => {
    failures = 0;
    state = s;
    drawTop();
    drawMap();
    drawParking();
    drawCard();
    if (drawerPane === 'list') {
      drawList();
      drawControl();
    }
    if (drawerPane === 'settings') drawReserved();
  }).catch(() => {
    if (++failures === 3) st('#pSim', 'bad', t('Программа не отвечает'));
  });
}

// restore view preferences
setMapStyle(mapStyle);
if (!store.get('airports', true)) $('#bAirports').click();
if (!store.get('labels', true)) $('#bLabels').click();
syncFollow();
const lastDrawer = store.get('drawer', null);
if (lastDrawer) openDrawer(lastDrawer);

setInterval(refresh, 1000);
setInterval(() => { if (drawerPane === 'log') loadLog(); }, 2000);
refresh().then(() => {
  const u = state?.user;
  if (u && Number.isFinite(u.lat)) map.setView([u.lat, u.lon], 10);
});
