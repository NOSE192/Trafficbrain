// Typical performance per aircraft class, used to shape take-offs and landings.
// Values are in the spirit of LiveTraffic's FlightModels.prf (speeds in knots, lengths in metres).

const CLASSES = {
    HEAVY: { vr: 155, vapp: 145, rotPitch: 8.5, rotTime: 4, accel: 1.7, decel: 1.6, aim: 450, flare: 2.5, climbPitch: 12 },
    JET: { vr: 140, vapp: 135, rotPitch: 8.5, rotTime: 3.5, accel: 2.0, decel: 1.8, aim: 400, flare: 2.5, climbPitch: 13 },
    RJ: { vr: 130, vapp: 125, rotPitch: 9, rotTime: 3, accel: 2.2, decel: 2.0, aim: 350, flare: 2.5, climbPitch: 13 },
    TPROP: { vr: 105, vapp: 110, rotPitch: 7, rotTime: 3, accel: 1.6, decel: 1.6, aim: 300, flare: 2, climbPitch: 9 },
    GA_TWIN: { vr: 80, vapp: 85, rotPitch: 7, rotTime: 2, accel: 1.4, decel: 1.3, aim: 200, flare: 3, climbPitch: 9 },
    GA: { vr: 60, vapp: 70, rotPitch: 7, rotTime: 2, accel: 1.3, decel: 1.2, aim: 150, flare: 3, climbPitch: 8 },
};

/** Picks the performance class from ICAO Doc8643 info ({cls, wtc}) or the ADS-B emitter category. */
export function perfFor(doc, category) {
    let name = 'JET';
    if (doc) {
        const { cls, wtc } = doc;
        const engines = Number(cls[1]) || 2;
        if (cls.startsWith('H') || cls.startsWith('G')) name = null; // helicopters/gyros: no runway logic
        else if (cls.endsWith('J')) name = wtc === 'H' || wtc === 'J' ? 'HEAVY' : wtc === 'L' ? 'RJ' : 'JET';
        else if (cls.endsWith('T')) name = wtc === 'L' && engines === 1 ? 'GA' : 'TPROP';
        else if (cls.endsWith('P')) name = engines >= 2 ? 'GA_TWIN' : 'GA';
    } else {
        name = { A1: 'GA', A2: 'TPROP', A3: 'JET', A4: 'HEAVY', A5: 'HEAVY', A7: null }[category] ?? 'JET';
    }
    return name ? { name, ...CLASSES[name] } : null;
}
