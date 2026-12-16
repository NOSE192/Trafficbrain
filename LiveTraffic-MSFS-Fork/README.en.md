# LiveTraffic MSFS

[Русский](README.md) · **English**

LiveTraffic MSFS brings **real aircraft that are flying right now** into Microsoft Flight Simulator 2020 and 2024. They follow their real-world routes: they take off, land and taxi just like in reality, with a delay of about one minute.

The idea comes from the LiveTraffic plugin for X-Plane.

---

## What it does

- **Real traffic around you.** Aircraft fly their actual tracks instead of following the built-in MSFS AI.
- **Realistic take-offs and landings.** Aircraft line up, accelerate along the centreline and lift off. On landing they follow a 3° glide path, touch down in the touchdown zone and brake.
- **Taxiing on your airport's taxiways.** Aircraft don't cut corners across the grass. Pushback is shown as the aircraft moving backwards.
- **Landings even when the data drops out.** Coverage near the ground is often lost. If an aircraft was already on approach, the program lands it anyway and taxis it off to a taxiway.
- **Traffic notices you on the ground.** Aircraft don't drive through you or through each other. They stop behind, so a departure queue forms.
- **A busy airport.** Free stands fill with parked aircraft of the airlines and types that really fly to that airport.
- **Real liveries only.** Plain white liveries are not used.
- **Your airport comes first.** When you're on the ground or low, the program first shows aircraft at your airport and those arriving at it or departing from it.
- **A map window.** It shows all the aircraft, plus a card for each flight. You can hide or remove individual aircraft.
- **You can keep a stand free for yourself.** No parked or live aircraft will use it.
- **Free data, no sign-up.** The adsb.fi and adsb.lol services need no keys.
- **English and Russian.**

---

## How it works

Think of an online flight-tracking map like Flightradar24, except the aircraft on it appear right in your simulator.

1. Every few seconds the program checks online which aircraft are flying near you.
2. It collects their positions for about a minute before showing an aircraft. Thanks to this delay movement is smooth: the program already knows where the aircraft goes next.
3. The program places a 3D model from the FSLTL package in MSFS and moves it along the real track every frame.
4. Take-offs, landings and taxiing are completed using the runways and taxiways from your MSFS scenery.

This is a **separate program**, not an add-on for the Community folder. It runs alongside MSFS, and your simulator connects to it automatically.

For the technical details, see [For developers](#for-developers).

### What it doesn't do

- **MSFS ATC does not see these aircraft.**
- There are no jetways or ground services.
- Pushback is shown without a tug.
- In the air, traffic does not avoid you.
- **Don't run it together with the FSLTL injector** (the program that adds FSLTL traffic on its own). Otherwise aircraft will appear twice.

---

## Requirements

- **Windows.**
- **Microsoft Flight Simulator 2020 or 2024.**
- **Traffic models in your Community folder**: at least one of **FSLTL** (package `fsltl-traffic-base`, free), **AIG AI Traffic** (`aig-*` packages, installed by AIG AI Manager) or **FS Traffic** by Just Flight. All of them together work too: which set comes first is chosen in Settings.
- **An internet connection**, for aircraft data, weather and the map.
- **WebView2 Runtime** (a Windows component used for the app window). It is built into Windows 11 and almost always already installed on Windows 10. Without it, the window opens in your browser.

You don't need to install Node.js: everything required is already in the archive.

---

## Installation

1. Download the program archive.
2. Unpack the archive into any folder, for example:
   ```
   C:\LiveTraffic-MSFS
   ```
   > **Do not unpack it into the Community folder.** This is a separate program, not an MSFS package.
3. Make sure at least one traffic model set is installed in your Community folder: FSLTL (`fsltl-traffic-base`), AIG AI Traffic or FS Traffic.

### Updating

Unpack the new version over the old one. Your settings (`config.json`) and the collected data (the `cache` folder) are kept.

---

## Starting and first use

1. Double-click `start.bat`. A black console window (a text window) opens.
   You can start it before or after MSFS: the program waits for the simulator.
2. The console asks which window to open:
   - **1**: a browser tab;
   - **2**: a separate app window;
   - **3**: no window.

   If you press nothing for 10 seconds, or press Enter, your last choice is used.
3. Load into a flight in MSFS.
4. Wait about a minute. A countdown runs at the top of the map while the program collects aircraft data.
5. After the countdown, aircraft start appearing in the simulator.

**How to tell it's working:**
- the map in the program window shows aircraft. **Yellow** ones are already in the simulator, **grey** ones are only in the data so far;
- next to the counter you see "+N buffering": these aircraft will appear soon;
- the window header shows the priority airport ("Priority: ICAO");
- you can see the aircraft in MSFS itself.

**Good to know:**
- The app window remembers its size and position.
- If you close the window, the program keeps running. To open the window again, type **w** in the console and press **Enter**.
- You can always open the window in a browser too:
  ```
  http://127.0.0.1:42901/
  ```
- **To quit:** press **Ctrl+C** in the console. All the program's aircraft are removed from the simulator and the window closes by itself.

### Starting without the window question

You can choose the window right away:
```
start.bat app
```
Instead of `app` you can use `browser` or `none` (no window).

### Pin to the taskbar

The program folder contains **`LiveTraffic MSFS.exe`** - it starts the same as `start.bat` (same arguments `app`,
`browser`, `none`), but unlike a batch file it can be pinned: right-click it → **Pin to taskbar** or **Pin to Start**
(on Windows 11 first **Show more options**). The console and the program window show under that same icon. The
console always opens in the classic console window, even if Windows Terminal is the default terminal: a Terminal tab
would be a separate icon. Don't move the exe out of the program folder - it looks for `start.bat` and the `app`
folder next to itself.

### Start with the simulator

In the program window: **Settings → Start with the simulator**. The program is added to the `EXE.xml` of every
MSFS found (2020 / 2024, Steam and MS Store), and the simulator starts it when it starts, with the window that is
open now (app or browser). Turning it off removes the entry; other programs in `EXE.xml` are left alone, and a copy
`EXE.xml.livetraffic.bak` is saved before the first change. If the program is already running, a second copy exits
at once. After moving the program folder, turn the switch off and on again.

### Testing without the simulator

`dry-run.bat` tests the program without MSFS: it loads data, builds take-offs and landings on runways from the open OurAirports database and runs all checks. You can add coordinates (latitude and longitude) and the window type:
```
dry-run.bat 50.03 8.57 app
```

---

## The program window

- **Map.** Yellow aircraft are already in the simulator, grey ones are only in the data, red is the one you selected. The dashed circle is the area in which aircraft appear in the simulator. Runways, taxiways and stands of loaded airports are shown.
- **Stands on the map.** Blue are free, grey are occupied, red are released by you. Light silhouettes are parked aircraft.
- **Search** at the top: by callsign, type or registration.
- **Flight card** opens on the left when you click an aircraft. It shows the flight phase, altitude, speed, heading, the MSFS model and how it was chosen, the take-off or landing runway, and the offset from the taxiway centreline. The "Queue" line shows how far behind the aircraft is because of waiting on the ground.
- **Buttons at the bottom of the card:**
  - **"Hide"** removes the aircraft from the simulator but keeps it on the map. Press again to bring it back.
  - **"Delete"** removes the aircraft and won't show it until the program restarts.

  Hidden and deleted aircraft are listed at the top of the "Traffic" panel, where you can restore them.
- **To select an aircraft**, click it on the map, use the list or search, or press **"Nearest"** (the aircraft closest to you in the simulator).
- **Bottom bar:**
  - traffic list;
  - settings;
  - log;
  - light or dark map;
  - airports;
  - callsigns;
  - **"My stand"** releases the stand closest to your aircraft;
  - **"Mark"** marks a glitch you've spotted (see [Found a bug](#found-a-bug));
  - **"Pause"** removes the aircraft and stops creating new ones for now;
  - **"Remove all"**;
  - **"Logs"** opens the log folder.

### Keeping a stand free

Click a stand on the map and choose **"Release the stand"**. For the stand next to your aircraft there is the **"My stand"** button. A released stand will have neither parked nor live aircraft. To undo, click the stand again or use the settings.

### Language

The window and the console menu are available in English and Russian. Switch in the window: **Settings → Language** (applies at once, the page reloads). Log files are always in English.

---

## Settings

Most settings can be changed right in the program window, on the settings tab. They are saved to `config.json`. Most apply at once; those marked "after restart" apply after restarting the program.

You can also edit `config.json` by hand. Only put the settings you want to change there. The full list with default values is in `config.default.json`.

### Main

| Setting | Default | What it does |
|---|---|---|
| `displayRadiusNm` | 40 | Radius in which aircraft appear, in nautical miles |
| `maxAircraft` | 60 | Maximum number of aircraft (the nearest are shown) |
| `bufferDelaySec` | 60 | Display delay in seconds. Higher is smoother, lower is closer to real time. On the ground the data often drops out for 40–90 s |
| `taxiSnap` | 0.8 | "Taxiway snapping": 0 follows the data exactly, 1 sticks strictly to the taxiway centreline |
| `priorityAirport` | true | Show aircraft at the airport you're at first |
| `ignoreCallsigns` | `[]` | Callsigns not to show, e.g. your own flight when flying on an online network |
| `groundVehicles.mode` | `"vehicles"` | Airport vehicles with ADS-B (follow-me, fire trucks, tugs; category C1/C2 or type `GND`): `vehicles` - shown with default MSFS vehicles, `hide` - not shown, `aircraft` - as aircraft (old behaviour). Towers and obstacles (`TWR`, C3-C7) are never shown |
| `groundVehicles.maxDistanceNm` | `3` | Vehicles are shown only within this distance of you |
| `groundVehicles.models` | - | Your own vehicle models: `{ "emergency": [...], "tug": [...], "bus": [...], "truck": [...], "service": [...] }` (SimObject titles) |
| `ui.window` | `"ask"` | Which window to open: `"ask"` (ask on start), `"app"` (app window), `"browser"`, `"none"` (no window) |
| `ui.lang` | `"auto"` | Language: `"en"`, `"ru"` or `"auto"` (the window follows the browser, the console follows Windows) |

### Parked aircraft

| Setting | Default | What it does |
|---|---|---|
| `static.enabled` | true | Turn parked aircraft on |
| `static.density` | 0.7 | Share of stands to fill (0.7 = 70%) |
| `static.max` | 80 | Maximum number of parked aircraft |
| `static.ga` | true | Light aircraft on general aviation ramps |
| `static.cargo` | true | Freighters on cargo ramps |
| `static.coldDark` | true | Cold & dark: engines off, all lights off. If the sim AI starts the engines again, the program shuts them down |
| `static.flipHeading` | false | Turn parked aircraft by 180° if in your scenery they stand tail-in to the terminal |
| `static.gateRules` | — | Your own terminal rules: which airlines park at which gates. An airport here replaces the bundled rules of `resources\gate-rules.json` (`"EGLL": null` turns the bundled ones off). Format: see "At which terminals" below |
| `static.learnGates` | true | Remember at which stands airlines really park, and put their parked aircraft only in those parts of the airport (after 5 sightings) |
| `static.fleetFile` | — | Your own "airline + type per airport" file instead of the bundled `resources\fleet-static.json`. Format: `{"ICAO": [{"airline": "DAL", "model": "B763", "pie": 0.05}, ...]}`. Empty means the bundled one |

### Traffic behaviour

| Setting | Default | What it does |
|---|---|---|
| `procedures` | true | Take-offs and landings on the runway |
| `groundSeparation.enabled` | true | Ground traffic waits behind you and other aircraft |
| `groundSeparation.gapFactor` | 0.6 | Gap to the aircraft ahead, in lengths of its own aircraft (at least 8 m) |
| `groundSeparation.catchUpRate` | 1.15 | How much faster than real the aircraft taxis to make up the delay |
| `forcedLanding.enabled` | true | Land the aircraft even if the data stops on approach |
| `forcedLanding.triggerAglFt` | 1000 | Height above the runway (ft) at which this kicks in |
| `forcedLanding.thresholdDistM` | 300 | …or distance to the runway threshold (m) |
| `forcedLanding.stopHoldSec` | 60 | Seconds the aircraft stands after stopping before it disappears |
| `startEngines` / `setSystems` | true | Start engines automatically; control gear, flaps and lights |
| `tailNumber` | `callsign` | What the sim gets as the aircraft's ATC ID (shown on TCAS of add-on aircraft such as the iniBuilds A350, and on labels): `callsign` - airline flights by callsign (BAW247), others by registration; `registration` - always the registration. Liveries with a painted-on registration print it too |

### Models and liveries

| Setting | Default | What it does |
|---|---|---|
| `liveries.allowBlank` | false | Allow white/blank liveries. Without this, light aircraft (C172, PA28, BE35…) don't appear: FSLTL only has them in white |
| `communityFolder` | — | The Community folder. Empty: found automatically (UserCfg.opt and usual folders on all drives). If it is not found, choose it in **Settings → Aircraft models → Browse…**; applies without restart |
| `modelSources` | all `true` | Model sets to use: `fsltl`, `aig` (AIG AI Traffic), `fstraffic` (FS Traffic, Just Flight) - found in Community by folder name; `msfs` - the simulator's own aircraft and liveries (MSFS 2024 only, listed by the simulator) |
| `modelPriority` | `["fsltl", "aig", "fstraffic", "msfs"]` | When several sets have the livery, the first one in this list is used |
| `simConnectProtocol` | `"auto"` | `auto`: MSFS 2024 is spoken to in its SunRise protocol (needed for its own aircraft), MSFS 2020 in KittyHawk. `kittyhawk` - always the old protocol (no default aircraft) |
| `modelFolders` | `[]` | Extra folders with model sets outside Community (a package folder or a folder of packages) |
| `modelPackages` | `["fsltl-traffic-base"]` | Community packages that are always read, even if the name matches no known set |
| `liveries.liveUpdate` | true | Update type and livery on the fly: when the type arrives later, the model is matched again and the aircraft re-created. Turn off on a weak PC: the model chosen at spawn stays, airline statistics update every 30 s |
| `classFallbackTypes` | see the file | Which types replace aircraft that have no model (per aircraft class) |
| `extraTitles` | `{}` | Your own models: `{"EC45": ["Airbus H145 ..."]}`. The key is the ICAO type code, the value is the `title` from the model's aircraft.cfg |

### Data sources

| Setting | Default | What it does |
|---|---|---|
| `sources.*.enabled` / `intervalSec` | adsb.fi every 6 s, adsb.lol every 15 s | Which services to query and how often |
| `sources.opensky.clientId` / `clientSecret` | — | Your OpenSky login details. Without them OpenSky allows very few requests |
| `aircraftDbCsv` | — | Path to the OpenSky aircraft database (CSV file). Only needed for OpenSky, which doesn't report the aircraft type. The `aircraft-database-complete-*.csv` file from LiveTraffic works |

### Fine-tuning

| Setting | Default | What it does |
|---|---|---|
| `groundOffsetFt` | 0 | Ground height correction in feet if aircraft "float" above or "sink" into the ground |
| `pitchSign` / `bankSign` | -1 / -1 | Direction of pitch (nose up/down) and bank. If aircraft bank the wrong way, change to 1 |
| `ui.port` | 42901 | Port number used to open the window in a browser |
| `debug` | false | Verbose console output |

---

## Common problems

**"Community folder not found" / "No aircraft will be shown"**
The program could not find the Community folder itself. Click **Choose the Community folder** in the window (or **Settings → Aircraft models → Browse…**) and pick the folder that holds `fsltl-traffic-base` / `aig-*` / FS Traffic. No restart needed.

**Aircraft don't appear right after loading**
That's normal. The program first collects data for about a minute (the `bufferDelaySec` setting). A countdown runs at the top of the map meanwhile.

**Every aircraft appears twice**
Most likely the FSLTL injector is running at the same time. Close it: two traffic programs should not run together.

**No light aircraft (Cessna 172, Piper PA28, etc.)**
FSLTL only has these models in a white livery, and white liveries are off by default. To show them, set `liveries.allowBlank: true`.

**No helicopters**
FSLTL has no helicopter models, so they are not shown by default. To enable them, add your own model via `extraTitles` or add the `"H"` class to `classFallbackTypes`.

**Aircraft float above the ground, sink into it, or bank the wrong way**
For height, adjust `groundOffsetFt`. If bank or pitch is reversed, change `bankSign` or `pitchSign` to 1.

**The app window doesn't open**
WebView2 Runtime may be missing. In that case the window opens in your browser. You can also always open it at `http://127.0.0.1:42901/`. If you simply closed the window, type **w** in the console and press **Enter**.

---

## Found a bug

Each run saves its logs to a separate folder:
```
logs\<date_time>\
```
The last 10 runs are kept. Open the folder quickly with the **"Logs"** button in the program window.

**How to report a glitch:**
1. As soon as you notice something odd, press **"Mark"** in the program window (or Enter in the console).
2. Briefly describe what you saw. The program records a full snapshot of all aircraft at that moment.
3. Zip that run's folder from `logs`.
4. Send the archive together with your description.

---

## For developers

### Running from source

The release includes a portable Node (`runtime\node.exe`). Running from source needs [Node.js](https://nodejs.org) 18+ (tested on 24).

### How it works in detail

1. Every few seconds the program requests the aircraft around you from **adsb.fi** and **adsb.lol** (no keys needed). **OpenSky** can be enabled optionally.
2. Positions are collected in a buffer. An aircraft is shown with a `bufferDelaySec` delay, so the moment being shown almost always lies **between two real points**. A smooth curve (Hermite spline) is built between them from the heading and speed at each point; altitude follows the vertical speed. Outliers (MLAT noise, jumps) are dropped. MLAT is used only if the aircraft has no ADS-B, and only from one source. **Each aircraft uses one source**: the best one available for it (adsb.fi → adsb.lol → OpenSky); the others only fill gaps. Sources stamp different times (OpenSky lags 2–7 s), and when mixed, airborne aircraft "jerked" back and forth. A point that lies behind the previous one along the track while airborne is also dropped. If there was no data for a long time, the new segment starts from the currently shown position so the aircraft does not jump; remaining gaps are smoothed out over ~2 s.
3. **Take-offs and landings are built on the runway**, not from the transponder "airborne" flag (which switches anywhere):
   - *take-off*: line-up, take-off roll with constant acceleration on the centreline, rotation at the Vr of its aircraft class, lift-off where the real climb "extends" down to the ground;
   - *landing*: 3° glide path converging on the centreline, flare, touchdown in the touchdown zone (~150–450 m past the threshold depending on class), roll-out braking to where the data shows the aircraft leaving the runway;
   - *forced landing*: if data stops on approach (ADS-B coverage near the ground often drops), an aircraft on a straight-in that has descended to `forcedLanding.triggerAglFt` (default 1000 ft) or come closer than `forcedLanding.thresholdDistM` (300 m) to the threshold still lands: glide path, touchdown, roll-out, **taxi off the runway to the nearest taxiway and stop**. After `forcedLanding.stopHoldSec` (60 s) it is removed if no new data arrives. Without an MSFS taxiway layout (OurAirports only) it stops on the runway. If data of the real landing arrives later, the normal landing from that data is used.

   Runways, taxiways and stands are taken **from MSFS itself** (SimConnect Facilities API, i.e. from your scenery). Until they are loaded, runways come from the open OurAirports database.
4. **Taxiing on taxiways.** The route between points follows the shortest path on the MSFS taxiway layout. A standing aircraft is placed exactly on the scenery stand; pushback is shown in reverse, the nose does not swing around.
5. The aircraft is created in MSFS via SimConnect (`AICreateNonATCAircraft`) with a model from the **FSLTL Traffic Base** package. **White and blank liveries are not used:** variants inside the model's own folder (FSLTL `*_ZZZZ`, `*_WHT_White-STUB`, `...-STUB`, which share a white texture), airline code ZZZZ, Asobo "Generic". If the airline has no livery for this type, a related type of the same airline is used, then a livery of another real airline. The built-in AI is disabled and the position is set every frame. Bank and pitch are computed from the track (pitch changes no faster than 4°/s); gear, flaps and lights follow the flight phase.
6. Barometric altitude is converted to true altitude using the **QNH from the METAR** of the nearest airport (aviationweather.gov). MSFS always reports 1013 hPa via SimConnect, so its value is not used.
7. **Airport priority.** If you are on the ground or below ~5000 ft, aircraft on the ground at the nearest airport are created first, then arrivals and departures (within 12 NM, below 5000 ft), then the rest by distance.
8. **Parked aircraft.** Free stands at the priority airport are filled with static aircraft. Gates first, then cargo, GA last; on overlapping ("double") stands only one aircraft. Live traffic wins: when a real aircraft taxis to a stand, the static one disappears. No static aircraft are placed where your aircraft is. Needs the airport layout from MSFS.
   - **Which airlines and types:** real "airline + type" pairs for this airport, from the bundled statistics file `resources\fleet-static.json` (a copy of FSLTL's `static.json`, ~7000 airports; another file can be set in `static.fleetFile`) and from the program's own live-traffic statistics, collected per airport in `cache\fleet\<ICAO>.json` (retired types and defunct airlines do not show up there). Fictional, historical and white liveries are not used.
   - **At which terminals, and what size.** Filters, strongest first:
     1. *Size:* A380, B747-8 (and An-124/225) only on stands with a radius of 38 m or more (code F). Never relaxed.
     2. *Your rules* from `static.gateRules`.
     3. *Airline codes of the scenery's stands* (if MSFS provides them; IATA codes are converted to ICAO): a stand with codes takes only those airlines, and an airline with codes parks only at its stands and near them (350 m).
     4. *Bundled rules* `resources\gate-rules.json` (currently Heathrow: T2 Star Alliance and others, T3 oneworld/Virgin/Delta/Emirates/Air France-KLM, T4 Qatar/Korean and others, T5 only British Airways, Iberia and American). For airlines that have stand codes in the scenery the bundled rules do not apply: the scenery's codes are newer (iniBuilds EGLL, for example, codes 223 of its 248 stands).
     5. *Learned* (`static.learnGates`): an airline seen parked at the airport 5+ times parks only within 350 m of those stands.

     If no installed livery passes, 5 is relaxed first, then 4. 1-3 are never relaxed: the stand stays empty instead. Within the filters, the airlines of the stand and its neighbours are still preferred. The reason for each choice is in `statics.jsonl` (`model.how`, e.g. `terminal T2` or `statistics, relaxed: ...`), and when the airport loads, the list of stands with their zones (`ev: "zones"`).

     Rule format (the same in `config.json` -> `static.gateRules`):
     ```json
     "EGLL": { "zones": [
       { "name": "T5", "airlines": ["BAW", "IBE"], "strict": true,
         "polygon": [[51.468, -0.496], [51.476, -0.496], [51.476, -0.472], [51.468, -0.472]] },
       { "name": "T4", "airlines": ["AFR", "KLM", "QTR"], "stands": ["401-470"] }
     ] }
     ```
     A stand's zone is found by number (`stands`, the number at the end of the stand's name) or name (`labelPattern`, a regular expression), else by area: `polygon` of `[lat, lon]` points or `circle: [lat, lon, radius_m]`; the first matching zone wins. An airline listed in a zone parks only in its zones; `strict`: only the zone's airlines park there; `shared`: open to everyone (remote stands); `types` / `excludeTypes`: types allowed / not allowed. Airlines not listed in any zone, and stands outside the zones, are not restricted.
9. **Traffic sees you on the ground.** Aircraft look ahead along their track (~20 s), brake smoothly and stop behind. Spacing: half the lengths of both aircraft plus `groundSeparation.gapFactor` of their own length (default 0.6, at least 8 m). The real track is unchanged; the aircraft is just replayed later. The delay is made up where it is not visible: quickly while the real aircraft was standing still (holding point, stand), and slightly faster than real while taxiing (`catchUpRate`, 1.15×). There is no waiting limit. If two traffic aircraft block each other, the one with less delay goes first; an aircraft waiting for other traffic for more than 2 minutes ignores it for 30 s (never you). In the air and when landing from the air, traffic still does not avoid you.

### Log files

| File | Contents |
|---|---|
| `main.log` | the normal log (all levels) |
| `session.json` | program, Node, MSFS and SimConnect versions, settings (secrets hidden), model list |
| `positions.jsonl` | every received position: source, ADS-B or MLAT, age, accepted or dropped (and why) |
| `sim.jsonl` | all communication with the simulator: creation (model, start position), object IDs, control handover, removal, SimConnect exceptions, terrain data, your aircraft position, QNH |
| `separation.jsonl` | ground queue: who lined up behind whom and when it moved on, delay, mutual blocking |
| `flights.jsonl` | once a second per aircraft: position, altitude before and after ground clamping, phase, interpolation segment, taxiway snapping, take-off/landing events, gear/flaps/lights, what the simulator reports |
| `procedures.jsonl` | every computed take-off and landing: runway, lift-off/touchdown point, acceleration/braking, how far the data deviated from the glide path |
| `airports.jsonl` | loaded airports: runways, number of points/stands/paths, taxiway layout axis check |
| `statics.jsonl` | parked aircraft: airport stands, creation (model, stand, heading), removal and reason, stand releases |
| `anomalies.jsonl` | automatically detected problems: jumps, smoothed gaps, sharp pitch, nose up on the ground, spinning in place, far from a taxiway, aircraft below ground, source and METAR errors, models not found, frame drops, failures |
| `marks.jsonl` | your marks (a snapshot of all aircraft, including position buffers) |

---

## Licences

- Project code: MIT.
- `resources/related.txt` and `resources/Doc8643.txt` are taken from [LiveTraffic](https://github.com/TwinFan/LiveTraffic) (MIT, © B. Hoppe), see `resources/LICENSE-LiveTraffic.txt`.
- Data: [adsb.fi](https://adsb.fi) and [adsb.lol](https://adsb.lol), open data for non-commercial use. [OpenSky Network](https://opensky-network.org) under its terms. Runways: [OurAirports](https://ourairports.com) (public domain). METAR: [aviationweather.gov](https://aviationweather.gov). Map tiles: Esri.
- FSLTL models are used as an installed package and are not distributed with the program.
