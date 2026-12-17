// TrafficBrain offline AI traffic source - replaces ADS-B sources with synthetic traffic
import { Source } from './source.js';
import fs from 'node:fs';
import path from 'node:path';
import { ROOT } from '../config.js';
import { log } from '../log.js';
import { diag } from '../diag.js';
import { nowSec } from '../clock.js';

// TrafficBrain output file (written by TrafficBrain.Core C#)
// Repo root is the fork's parent folder, wherever the project lives.
const OUTPUT_FILE = path.join(ROOT, '..', 'trafficbrain-output.json');

// Aircraft type database (ICAO code → category)
const AIRCRAFT_CATEGORIES = {
    'A20N': 'A3', 'A21N': 'A3', 'A319': 'A3', 'A320': 'A3', 'A321': 'A3',
    'B737': 'A3', 'B738': 'A3', 'B739': 'A3', 'B38M': 'A3', 'B39M': 'A3',
    'B77W': 'A5', 'B77L': 'A5', 'B789': 'A5', 'B78X': 'A5',
    'A359': 'A5', 'A35K': 'A5', 'A388': 'A6',
    'C172': 'A1', 'C182': 'A1', 'PA28': 'A1', 'BE36': 'A1',
};

export class TrafficBrainSource extends Source {
    constructor(cfg) {
        super('TrafficBrain', cfg.intervalSec ?? 1);
        this.cfg = cfg;
        this.aircraft = new Map(); // hex -> aircraft state
        this.accidents = new Map(); // hex -> accident state
        log.info('TrafficBrain source: offline AI traffic generator initialized');
        diag.write('sources', { ev: 'init', source: 'trafficbrain', outputFile: OUTPUT_FILE });
    }

    async fetch(center, radiusNm) {
        try {
            // Read TrafficBrain output file. No file (or a stale one)
            // means TrafficBrain.Core is not running: return no
            // traffic rather than inventing a ghost aircraft at JFK.
            // Synthetic fallback is opt-in via cfg.syntheticFallback.
            if (!fs.existsSync(OUTPUT_FILE)) {
                if (!this._warnedMissing) {
                    this._warnedMissing = true;
                    log.warn(`TrafficBrain source: no output file at ${OUTPUT_FILE} - is TrafficBrain.Core running with the bridge on?`);
                }
                return this.cfg.syntheticFallback
                    ? this.generateSyntheticTraffic(center)
                    : [];
            }

            const data = fs.readFileSync(OUTPUT_FILE, 'utf8');
            const aircraft = JSON.parse(data);
            const now = nowSec();
            const positions = [];

            for (const ac of aircraft) {
                // Drop snapshots older than 5 s: the writer is dead or
                // paused, and extrapolating them would fly a ghost.
                const tSec = ac.t ? ac.t / 1000 : now;
                if (now - tSec > 5) continue;
                // Convert TrafficBrain format to LiveTraffic position format
                positions.push({
                    hex: ac.hex || this.generateHex(ac.callsign),
                    callsign: ac.callsign || null,
                    reg: ac.registration || null,
                    type: ac.type || 'A320',
                    category: AIRCRAFT_CATEGORIES[ac.type] || 'A3',
                    lat: ac.lat,
                    lon: ac.lon,
                    altBaroFt: ac.altFt,
                    altGeomFt: ac.altFt,
                    gsKt: ac.speedKts,
                    track: ac.heading,
                    vsFpm: ac.verticalSpeedFpm || 0,
                    onGround: ac.onGround || false,
                    t: tSec,
                    source: 'trafficbrain',
                    kind: 'synthetic',
                });

                // Track accidents
                if (ac.accident) {
                    this.accidents.set(ac.hex, ac.accident);
                    diag.write('accidents', {
                        ev: 'inject',
                        hex: ac.hex,
                        callsign: ac.callsign,
                        type: ac.accident.type,
                        severity: ac.accident.severity,
                    });
                }
            }

            return positions;
        } catch (e) {
            if (e.code !== 'ENOENT') {
                log.warn(`TrafficBrain source: error reading output file: ${e.message}`);
            }
            return this.cfg.syntheticFallback
                ? this.generateSyntheticTraffic(center)
                : [];
        }
    }

    // Fallback: generate synthetic traffic for testing
    generateSyntheticTraffic(center) {
        const now = nowSec();

        // Generate 1 test aircraft if none exist
        if (this.aircraft.size === 0) {
            const hex = 'TEST01';
            this.aircraft.set(hex, {
                hex,
                callsign: 'TEST123',
                reg: 'N123TB',
                type: 'A320',
                lat: center?.lat || 40.6413, // JFK approximate
                lon: center?.lon || -73.7781,
                altFt: 14.0,
                speedKts: 0,
                heading: 90,
                verticalSpeedFpm: 0,
                onGround: true,
                phase: 'parked',
                lastUpdate: now,
            });
            log.info(`TrafficBrain synthetic: ${hex} TEST123 created`);
        }

        const positions = [];

        // Update synthetic aircraft (simple motion simulation)
        for (const [hex, ac] of this.aircraft) {
            const dt = now - ac.lastUpdate;

            switch (ac.phase) {
                case 'parked':
                    // Start taxi after 10 seconds
                    if (now - ac.lastUpdate > 10 && ac.speedKts === 0) {
                        ac.phase = 'taxi';
                        ac.speedKts = 10;
                        log.info(`TrafficBrain synthetic: ${ac.callsign} starting taxi`);
                    }
                    break;

                case 'taxi':
                    // Taxi for 60 seconds total, then takeoff
                    const timeSinceStart = this.aircraft.get(hex).lastUpdate;
                    if (now - timeSinceStart > 70) {
                        ac.phase = 'takeoff';
                        ac.speedKts = 0;
                        log.info(`TrafficBrain synthetic: ${ac.callsign} starting takeoff`);
                    } else {
                        // Move along heading
                        const distM = ac.speedKts * 0.514444 * dt;
                        const hdgRad = ac.heading * Math.PI / 180;
                        ac.lat += (distM / 111320) * Math.cos(hdgRad);
                        ac.lon += (distM / (111320 * Math.cos(ac.lat * Math.PI / 180))) * Math.sin(hdgRad);
                    }
                    break;

                case 'takeoff':
                    // Accelerate to 150 kts
                    if (ac.speedKts < 150) {
                        ac.speedKts += 3 * dt; // 3 kt/s
                    }
                    if (ac.speedKts >= 145 && ac.onGround) {
                        ac.onGround = false;
                        ac.verticalSpeedFpm = 1500;
                        log.info(`TrafficBrain synthetic: ${ac.callsign} rotating`);
                    }
                    if (!ac.onGround) {
                        ac.altFt += (ac.verticalSpeedFpm / 60) * dt;
                    }
                    if (ac.altFt > 200) {
                        ac.phase = 'climb';
                        log.info(`TrafficBrain synthetic: ${ac.callsign} airborne, climbing`);
                    }
                    // Move forward
                    const distM1 = ac.speedKts * 0.514444 * dt;
                    const hdgRad1 = ac.heading * Math.PI / 180;
                    ac.lat += (distM1 / 111320) * Math.cos(hdgRad1);
                    ac.lon += (distM1 / (111320 * Math.cos(ac.lat * Math.PI / 180))) * Math.sin(hdgRad1);
                    break;

                case 'climb':
                    // Climb to 2000 ft
                    if (ac.altFt < 2000) {
                        ac.altFt += (1500 / 60) * dt; // 1500 fpm
                        ac.speedKts = Math.min(180, ac.speedKts + 2 * dt);
                    } else {
                        ac.phase = 'cruise';
                        ac.verticalSpeedFpm = 0;
                        log.info(`TrafficBrain synthetic: ${ac.callsign} reached cruise altitude`);
                    }
                    // Move forward
                    const distM2 = ac.speedKts * 0.514444 * dt;
                    const hdgRad2 = ac.heading * Math.PI / 180;
                    ac.lat += (distM2 / 111320) * Math.cos(hdgRad2);
                    ac.lon += (distM2 / (111320 * Math.cos(ac.lat * Math.PI / 180))) * Math.sin(hdgRad2);
                    break;

                case 'cruise':
                    // Fly straight
                    const distM3 = ac.speedKts * 0.514444 * dt;
                    const hdgRad3 = ac.heading * Math.PI / 180;
                    ac.lat += (distM3 / 111320) * Math.cos(hdgRad3);
                    ac.lon += (distM3 / (111320 * Math.cos(ac.lat * Math.PI / 180))) * Math.sin(hdgRad3);
                    break;
            }

            ac.lastUpdate = now;

            // Add to positions array
            positions.push({
                hex: ac.hex,
                callsign: ac.callsign,
                reg: ac.reg,
                type: ac.type,
                category: AIRCRAFT_CATEGORIES[ac.type] || 'A3',
                lat: ac.lat,
                lon: ac.lon,
                altBaroFt: ac.altFt,
                altGeomFt: ac.altFt,
                gsKt: ac.speedKts,
                track: ac.heading,
                vsFpm: ac.verticalSpeedFpm,
                onGround: ac.onGround,
                t: now,
                source: 'trafficbrain',
                kind: 'synthetic',
            });
        }

        return positions;
    }

    generateHex(callsign) {
        let hash = 0;
        for (let i = 0; i < (callsign || 'UNKN').length; i++) {
            hash = ((hash << 5) - hash) + callsign.charCodeAt(i);
            hash |= 0;
        }
        return Math.abs(hash).toString(16).padStart(6, '0').toUpperCase().substring(0, 6);
    }
}
