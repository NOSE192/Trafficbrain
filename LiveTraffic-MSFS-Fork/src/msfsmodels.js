// The simulator's own aircraft as traffic models (source "msfs"). MSFS 2024 keeps them in encrypted
// archives, so they are not scanned from disk: the sim lists them over SimConnect
// (EnumerateSimObjectsAndLiveries: a container title + a livery name each, sim.js), and they are
// created with the _EX1 functions that take both. Their type comes from the container title, their
// airline from the livery name. Used after FSLTL / AIG / FS Traffic (last in modelPriority).
import fs from 'node:fs';
import path from 'node:path';
import { ROOT } from './config.js';

// [pattern on "container livery", ICAO type] - first match wins, so variants come before families
const TYPES = [
    [/a\s*-?\s*318/, 'A318'],
    [/a\s*-?\s*319\s*-?\s*neo|a19n/, 'A19N'],
    [/a\s*-?\s*319/, 'A319'],
    [/a\s*-?\s*320\s*-?\s*neo|a20n/, 'A20N'],
    [/a\s*-?\s*320/, 'A320'],
    [/a\s*-?\s*321\s*-?\s*(neo|lr|xlr)|a21n/, 'A21N'],
    [/a\s*-?\s*321/, 'A321'],
    [/a\s*-?\s*310/, 'A310'],
    [/a\s*-?\s*300\s*-?\s*600|a306|beluga/, 'A306'],
    [/a\s*-?\s*330\s*-?\s*900|a330\s*neo|a339/, 'A339'],
    [/a\s*-?\s*330\s*-?\s*200|a332/, 'A332'],
    [/a\s*-?\s*330|a333/, 'A333'],
    [/a\s*-?\s*340\s*-?\s*600|a346/, 'A346'],
    [/a\s*-?\s*340/, 'A343'],
    [/a\s*-?\s*350\s*-?\s*1000|a35k/, 'A35K'],
    [/a\s*-?\s*350/, 'A359'],
    [/a\s*-?\s*380/, 'A388'],
    [/a\s*-?\s*220\s*-?\s*100|bcs1|cs100/, 'BCS1'],
    [/a\s*-?\s*220|bcs3|cs300/, 'BCS3'],
    [/737\s*-?\s*max\s*-?\s*10|b3xm/, 'B3XM'],
    [/737\s*-?\s*max\s*-?\s*9|b39m/, 'B39M'],
    [/737\s*-?\s*max\s*-?\s*7|b37m/, 'B37M'],
    [/737\s*-?\s*max|b38m/, 'B38M'],
    // (the ICAO code only on its own: "B737-800" contains "b737")
    [/737\s*-?\s*900|\bb739(?![-\w])/, 'B739'],
    [/737\s*-?\s*800|\bb738(?![-\w])/, 'B738'],
    [/737\s*-?\s*700|\bb737(?![-\w])/, 'B737'],
    [/737\s*-?\s*600|\bb736(?![-\w])/, 'B736'],
    [/737\s*-?\s*500|\bb735(?![-\w])/, 'B735'],
    [/737\s*-?\s*400|\bb734(?![-\w])/, 'B734'],
    [/737\s*-?\s*300|\bb733(?![-\w])/, 'B733'],
    [/737/, 'B738'],
    [/747\s*-?\s*8|b748/, 'B748'],
    [/747/, 'B744'],
    [/757\s*-?\s*300|b753/, 'B753'],
    [/757/, 'B752'],
    [/767\s*-?\s*400|b764/, 'B764'],
    [/767\s*-?\s*200|b762/, 'B762'],
    [/767/, 'B763'],
    [/777\s*-?\s*9|b779/, 'B779'],
    [/777\s*-?\s*f|777\s*freighter|b77l/, 'B77L'],
    [/777\s*-?\s*300|b77w/, 'B77W'],
    [/777/, 'B772'],
    [/787\s*-?\s*10|b78x/, 'B78X'],
    [/787\s*-?\s*0?8|b788/, 'B788'],
    [/787/, 'B789'],
    [/717/, 'B712'],
    [/md\s*-?\s*11/, 'MD11'],
    [/md\s*-?\s*10/, 'DC10'],
    [/md\s*-?\s*88/, 'MD88'],
    [/md\s*-?\s*90/, 'MD90'],
    [/dhc\s*-?\s*8\s*-?\s*400/, 'DH8D'],
    [/dhc\s*-?\s*8\s*-?\s*300/, 'DH8C'],
    [/dhc\s*-?\s*8\s*-?\s*200/, 'DH8B'],
    [/dhc\s*-?\s*8\s*-?\s*100/, 'DH8A'],
    [/atr\s*-?\s*72|at76|at75/, 'AT76'],
    [/atr\s*-?\s*42|at46|at45/, 'AT46'],
    [/q\s*400|dash\s*-?\s*8|dh8d/, 'DH8D'],
    [/crj\s*-?\s*1000|crjx/, 'CRJX'],
    [/crj\s*-?\s*900|crj9/, 'CRJ9'],
    [/crj\s*-?\s*700|crj7/, 'CRJ7'],
    [/crj\s*-?\s*[12]00|crj2/, 'CRJ2'],
    [/e\s*-?\s*175|erj\s*-?\s*175|e75l/, 'E75L'],
    [/e\s*-?\s*170|erj\s*-?\s*170/, 'E170'],
    [/e\s*-?\s*195\s*-?\s*e2|e295/, 'E295'],
    [/e\s*-?\s*190\s*-?\s*e2|e290/, 'E290'],
    [/e\s*-?\s*195|erj\s*-?\s*195/, 'E195'],
    [/e\s*-?\s*190|erj\s*-?\s*190/, 'E190'],
    [/erj\s*-?\s*145|e145/, 'E145'],
    [/c\s*-?\s*919|c919/, 'C919'],
    [/ssj|superjet|su\s*-?\s*95/, 'SU95'],
    [/\bs340/, 'SF34'],
    [/\be\s*-?\s*135\b/, 'E135'],
    [/\be\s*-?\s*140\b/, 'E135'],
    // business jets and general aviation (MSFS 2024's passive aircraft)
    [/citation\s*longitude/, 'C700'],
    [/citation\s*latitude/, 'C68A'],
    [/citation\s*sovereign/, 'C680'],
    [/citation\s*xls/, 'C56X'],
    [/citation\s*x\b/, 'C750'],
    [/citation\s*mustang/, 'C510'],
    [/citation\s*m2/, 'C25M'],
    [/citation\s*cj4/, 'C25C'],
    [/citation\s*cj3/, 'C25B'],
    [/citation\s*cj2/, 'C25A'],
    [/citation\s*cj1?\b/, 'C525'],
    [/citation\s*vii/, 'C650'],
    [/citation\s*vi\b/, 'C650'],
    [/citation\s*v\b/, 'C560'],
    [/citation\s*iii/, 'C650'],
    [/citation\s*ii\b/, 'C550'],
    [/citation\s*i\b/, 'C500'],
    [/phenom\s*300/, 'E55P'],
    [/phenom\s*100/, 'E50P'],
    [/praetor\s*600/, 'E550'],
    [/praetor\s*500/, 'E545'],
    [/legacy\s*500/, 'E550'],
    [/\bpc\s*-?\s*24/, 'PC24'],
    [/\bpc\s*-?\s*12/, 'PC12'],
    [/\bpc\s*-?\s*6\b/, 'PC6T'],
    [/tbm\s*9/, 'TBM9'],
    [/\bsf50/, 'SF50'],
    [/king\s*air\s*3[56]0/, 'B350'],
    [/king\s*air\s*2[06]0/, 'BE20'],
    [/beechcraft\s*1900/, 'B190'],
    [/baron/, 'BE58'],
    [/bonanza/, 'BE36'],
    [/kodiak/, 'KODI'],
    [/\bc\s*-?\s*208/, 'C208'],
    [/\bc\s*-?\s*172\s*rg/, 'C72R'],
    [/\bc\s*-?\s*172/, 'C172'],
    [/\bc\s*-?\s*152/, 'C152'],
    [/\bc\s*-?\s*150/, 'C150'],
    [/\bc\s*-?\s*182|\b[rt]{1,2}182/, 'C182'],
    [/\bc\s*-?\s*177\s*rg/, 'C77R'],
    [/\bc\s*-?\s*177/, 'C177'],
    [/\bc\s*-?\s*170/, 'C170'],
    [/\bc\s*-?\s*185/, 'C185'],
    [/\bc\s*-?\s*402/, 'C402'],
    [/\bc\s*-?\s*404/, 'C404'],
    [/\bc\s*-?\s*337/, 'C337'],
    [/\bc\s*-?\s*441/, 'C441'],
    [/\bc\s*-?\s*206/, 'C206'],
    [/\bc\s*-?\s*210|\bt210/, 'C210'],
    [/\bc\s*-?\s*310/, 'C310'],
    [/\bc\s*-?\s*340/, 'C340'],
    [/\bc\s*-?\s*414/, 'C414'],
    [/\bc\s*-?\s*421/, 'C421'],
    [/\bsr\s*22/, 'SR22'],
    [/\bsr\s*20/, 'SR20'],
    [/\bda\s*-?\s*62/, 'DA62'],
    [/\bda\s*-?\s*42/, 'DA42'],
    [/\bda\s*-?\s*40/, 'DA40'],
    [/\bda\s*-?\s*20/, 'DV20'],
    [/husky/, 'HUSK'],
    [/model\s*390/, 'PRM1'],
    [/model\s*400/, 'BE40'],
    [/model\s*99/, 'BE99'],
    [/model\s*76/, 'BE76'],
    [/\bp\s*2012/, 'P212'],
    [/\bp\s*2010/, 'P210'],
    [/\bp\s*2008/, 'P208'],
    [/\bp\s*2006/, 'P06T'],
];

// fictional / house liveries of the default aircraft: a model, not an airline. MSFS 2024 names its
// liveries by code ("A320_NEO_IBERIA", "MAX8_QATAR_AIRWAYS"); its house ones end in _0 / _OFFICIAL[_n].
const FICTIONAL = /\b(asobo|generic|default|white|blank|world\s*travel|pacifica|orbit|aviators|xbox|kenmore|microsoft|inibuilds|livery\s*\d+|medical)\b|_(0|official(_\d+)?)$/i;

/** ICAO type of a default aircraft from its container title (and livery name), or null. */
export function typeFromTitle(text) {
    const t = String(text ?? '').toLowerCase();
    for (const [re, type] of TYPES) if (re.test(t)) return type;
    return null;
}

const flat = s => String(s ?? '').normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase().replace(/[^a-z0-9]+/g, ' ').trim();

let names = null;
/** [{ icao, name }] from resources/airline-names.txt, longest names first. */
function airlineNames() {
    if (names) return names;
    names = [];
    try {
        for (const raw of fs.readFileSync(path.join(ROOT, 'resources', 'airline-names.txt'), 'utf8').split(/\r?\n/)) {
            const line = raw.replace(/;.*$/, '').trim();
            if (!line) continue;
            const [icao, list] = line.split('\t');
            if (!icao || !list) continue;
            for (const n of list.split('|')) if (flat(n)) names.push({ icao: icao.trim().toUpperCase(), name: flat(n) });
        }
    } catch {
        // no file: only ICAO codes in the livery name are found
    }
    names.sort((a, b) => b.name.length - a.name.length);
    return names;
}

/**
 * Airline (ICAO code) of a livery name, or null for a fictional or unknown one. `known`: more names
 * (Map flat name -> ICAO) from the installed traffic models' atc_airline.
 */
export function airlineFromLivery(livery, known = null) {
    if (!livery || FICTIONAL.test(livery)) return null;
    const f = ` ${flat(livery)} `;
    // the words run together in the codes ("CONDORAIRLINES", "QATARAIRWAYS"): compared without spaces too
    const compact = f.replace(/ /g, '');
    const words = new Set(f.trim().split(' '));
    const hit = n => {
        const c = n.replace(/ /g, '');
        return f.includes(` ${n} `) || words.has(c) || (c.length >= 5 && compact.includes(c));
    };
    let best = null;
    for (const [n, icao] of known ?? []) if (n.length > 3 && hit(n) && (!best || n.length > best.n.length)) best = { n, icao };
    for (const { icao, name } of airlineNames()) if (hit(name) && (!best || name.length > best.n.length)) best = { n: name, icao };
    if (best) return best.icao;
    // a code written in the name ("A320neo DLH")
    const codes = new Set(airlineNames().map(a => a.icao));
    for (const w of String(livery).split(/[^A-Za-z0-9]+/)) if (/^[A-Z]{3}$/.test(w) && codes.has(w)) return w;
    return null;
}

export { flat as flatName };
