# Changelog

## 5.0.0 - 2026-10-28

- TCAS of add-on aircraft (iniBuilds A350 and others) and the labels now show airline flights by their callsign (BAW247) instead of the registration (G-XWBA). Other traffic keeps its registration. A callsign that comes in after the aircraft appeared, or changes, is passed on without creating the aircraft again. To get the registration back, set `tailNumber` to `registration` (Settings → Aircraft in the sim). Liveries with a painted-on registration print the callsign as well.
- Aircraft standing on the ground away from a gate (holding point, queue, airports without taxiway data) no longer creep around with the jitter of their position reports; they stay where they stopped until they really move off.
- Taxiing aircraft turn their nose smoothly through corners instead of in 15° steps.
- Fewer aircraft disappearing and reappearing when the limit (`maxAircraft`) is reached: an aircraft already shown is only replaced by one that is clearly closer.
- Fixed: traffic could freeze with "RangeError: Illegal offset" in the log when the simulator sent incomplete data for an aircraft model. The bad answer is now skipped (one warning per request) and traffic keeps running.

## 4.0.0 - 2026-10-14

Landing gear, flaps and lights
- Arriving aircraft lower their gear again. Aircraft created far out at high speed never put the gear down; now they do, and if the gear still gets stuck, the program fixes it instead of letting the aircraft land on its belly.
- Gear and flaps come out like on a real airliner: flaps in stages on the approach, gear about 6 NM before touchdown. After take-off the gear goes up with a positive climb and the flaps come in step by step.
- Ground spoilers on the landing roll, flaps up after leaving the runway, take-off flaps set while taxiing out.

Smoother landings
- No more dropping out of the sky just before touchdown: the final follows the real glide path and ends in a proper flare.
- No more sudden U-turn on the runway when the signal is lost during the roll-out; the aircraft goes straight on to the nearest exit.
- Aircraft no longer jump when a landing is re-planned on final.
- Aircraft on the ground no longer dip their nose.

Engine sound (tebs Traffic Audio)
- Engine sound plugins now hear the take-off: engine power follows what the aircraft does (taxi, take-off, climb, approach, landing roll) instead of staying at idle.
- On the take-off and landing roll the simulator now knows the aircraft is moving, so the plugin no longer plays it as idling. If the nose dips on the runway, set `groundRollVelocityKt` to 0 in config.json.

Parked aircraft
- Airlines park only the types they really fly to that airport: no more Korean Air A220s at Frankfurt.
- Rare types no longer fill a whole row of gates; each type gets as many stands as its share of the airport's traffic.
- Regional jets rarely take big narrow-body stands, and narrow-bodies rarely take A380-size stands.

The simulator's own aircraft as traffic (MSFS 2024)
- New model set **MSFS**: the default aircraft and airline liveries of MSFS 2024, used when FSLTL, AIG or FS Traffic have no fitting livery, or on their own if none of them is installed.
- Business jets and general aviation aircraft of MSFS 2024 are used too.
- No more wrong colours: an airline without a livery gets a neutral house livery instead of another airline's paint (Virgin Atlantic no longer flies in Iberia colours).
- After you change the model sets, aircraft already shown switch to the right model.

Easier to use
- The program window now opens reliably, also from a ZIP unpacked with Windows Explorer; if it cannot, the browser opens instead.
- Starting the program while it is already running brings up the running copy instead of doing nothing.
- If the UI port is taken or reserved by Windows, the next free one is used.
- "Start with the simulator" moves to the new version by itself when you update.

## 3.6.0 - 2026-10-14

Landing gear, flaps and lights
- **Arriving aircraft lowered their gear again.** An aircraft created far out at 240-300 kt kept that speed
  in the simulator for as long as it existed (we move it, the sim does not), so later the sim saw it far
  above its gear speed and never lowered the gear - on every model set, and the longer it had flown the
  more likely. Seen in the logs: 0 of ~40 such arrivals per session got their gear down; created at 230 kt
  or less, they all did. Now an aircraft is created at no more than 200 kt and its speed in the sim follows
  the displayed ground speed. If the gear still does not move, its position is set directly and the lever
  cycled; still not down 25 s after the command, the aircraft is created once more (a new object lowers its
  gear at once) instead of landing on its belly. Logged in `sim.jsonl`: `gear-diag` (speed the sim sees,
  gear damage, hydraulics), `gear-stuck`, `gear-ok`.
- Gear and flaps come out when real airliners do: flaps in stages by speed on the approach (1 / 2 / 3 /
  full) and never retracted again on the way down (before, every level-off took them in); gear about 6 NM
  before the planned touchdown, or below 2000 ft descending / 1200 ft. After take-off the gear goes up with a
  positive climb and the flaps in steps while accelerating; a go-around retracts them the same way.
- Ground spoilers on the landing roll; flaps up after vacating the runway. Departing aircraft taxi with
  their take-off flaps set.

Smoother movement
- A jump in the computed track when the display clock restarted (e.g. a landing re-planned on final) was
  not smoothed out and showed as a jump of 40-55 m; it now glides like every other correction.
- **No more dropping out of the sky just before touchdown.** The modelled final aimed at a fixed point on the
  runway; aircraft that the data showed a little below the glide path (40-100 ft were common) were lifted
  back onto it, floated level at about 70 ft and then sank at 700-900 ft/min with the nose up in the last
  seconds. Now on short final the touchdown follows the data's own glide path, and a real flare eases the
  sink rate from the approach's to about 150 ft/min at touchdown.
- Aircraft on the ground no longer dip their nose: the speed given to the sim (for the gear, see above) is
  sent in the air only; on the ground the sim worked the wheels and suspension against it every second.

Aircraft models
- A stand-in livery is no longer taken from the simulator's own (few) airline liveries: with only those,
  Virgin Atlantic flew in Iberia colours. An airline without a livery gets a neutral house livery of the
  default aircraft instead (or an airline livery of FSLTL / AIG / FS Traffic as before).
- After the model sets change in the settings, aircraft already shown whose model is gone, or whose own
  airline's livery is now available, are created again with the right one.
- The simulator's liveries are named by code ("A320_CEO_CONDORAIRLINES_BLUE", "MAX8_QATAR_AIRWAYS"): the
  airline is now found in such names (all 24 airlines among MSFS 2024's liveries), house liveries (_0,
  _OFFICIAL) count as neutral, and the type is right for all variants (737-300 to -900, 787-8, DHC-8
  series...). MSFS 2024's business jets and general aviation aircraft (Citations, Phenoms, King Airs,
  Cessnas, Cirrus, Diamonds...) are used too.

Windows
- **The program window did not open after an update for some users.** Unpacked with Windows Explorer from
  the downloaded ZIP, the files are marked as coming from the internet, and .NET Framework then refused to
  load the WebView2 DLLs: the window crashed at once - and that was taken for "closed by the user", so not
  even the browser opened. The window now loads them anyway, the mark is removed at start, and any start
  error of the window (crash, WebView2 profile folder locked or not writable) opens the browser instead.
  Errors are written to `app\data\window.log`.
- The window's data goes to `%LOCALAPPDATA%\LiveTraffic MSFS` when `app\data` cannot be written (program
  in Program Files, read-only folder); a damaged or locked WebView2 profile is replaced by a new one.
- UI port taken or reserved by Windows (Hyper-V / WSL / Docker reserve port ranges): the server did not
  start and no window opened at all. The next ports (up to 9 more) are tried now.
- Starting the program while it is already running (e.g. the simulator started it in the background)
  opened nothing: now the running copy shows its window (brought to the front). When it is another copy -
  usually the previous version that the simulator still starts - its window is opened and a message tells
  what to do; "Start with the simulator" is moved to the new version automatically when the entry pointed
  to an older or deleted copy.
- The window comes to the front when it opens; no message box blocks the browser fallback.

The simulator's own aircraft as traffic (MSFS 2024)
- New model set **MSFS** (Settings -> Aircraft models): the default aircraft and airline liveries of
  MSFS 2024, used when FSLTL / AIG / FS Traffic have no fitting livery (last in `modelPriority`), or alone
  when none of them is installed. MSFS 2024 keeps them in encrypted archives, so the simulator lists them
  itself (SimConnect `EnumerateSimObjectsAndLiveries`, saved to `cache\msfs-liveries.json`) and they are
  created with their livery (`AICreateNonATCAircraft_EX1`). The type comes from the aircraft title, the
  airline from the livery name (`resourcesirline-names.txt` and the names of the installed liveries).
  The AI ("passive") versions are preferred over the flyable aircraft. For this the program now talks to
  MSFS 2024 in its own protocol (SunRise); MSFS 2020 keeps the old one (`simConnectProtocol`).

## 3.5.0 - 2026-10-10

Smoother, more natural movement
- Aircraft no longer jerk or stutter. The program used to freeze all traffic for a fraction of a second every few seconds while it recalculated take-offs and landings; this is now spread out so movement stays steady.
- Fixed small jitter in aircraft positions, especially at higher speeds.
- Corrections to an aircraft's position are now applied gently, without sudden changes of speed.
- Taxiing aircraft turn at a realistic rate and speed, and start and finish their turns smoothly.
- Speed along taxiways stays steady instead of surging each time a new report arrives.
- In flight, the nose attitude and bank no longer twitch with every position report (e.g. on a long descent with turns); they now change gradually.

When data is lost or poor
- If an aircraft in flight drops off the radar, it keeps turning and climbing or descending naturally, then levels off, instead of flying off in a straight line. Aircraft at cruising altitude stay visible longer.
- If a taxiing aircraft is lost, it keeps following its taxiway, slows down and stops on the centreline instead of stopping dead.
- Aircraft never drive onto a runway on a guess: they stop short of the holding point.

Take-offs and landings
- Fixed aircraft shooting hundreds of metres along the runway at the start of a take-off roll.
- Aircraft that lose their signal on the runway after landing now taxi off to the nearest exit ahead of them and stop there, instead of standing on the runway. They never turn back to an exit behind them.
- Landing gear is now checked after it is commanded and the command repeated if needed, so aircraft no longer land with the gear up (belly on the runway, sparks and smoke).

## 3.0.0 - 2026-10-10

### New
- **Parked aircraft at their own terminals, on stands of their size.** Before, the terminal was only a preference
  (and the scenery had no airline codes at most airports), so at Heathrow a Singapore Airlines A380 could stand at
  T3 and British Airways at T4. Now filters decide, strongest first:
  1. *Size*: A380, B747-8, An-124/225 only on code F stands (radius 38 m+, or no other stand within 83 m); never
     relaxed. Neighbouring stands keep the wingtip clearance of a code F aircraft (40 m half span, not 32 m).
  2. *Your rules*: `static.gateRules` in `config.json`.
  3. *Airline codes of the scenery's stands*: now a filter, not a weight (x20 / x0.05 before). A stand with codes
     takes only those airlines; an airline with codes parks only at its stands or within 350 m of them. IATA codes
     are converted to ICAO.
  4. *Bundled terminal rules*: new file `resources/gate-rules.json`, for now Heathrow T2-T5 (areas checked against
     the 248 stands of iniBuilds EGLL, airline lists matching its stand codes: Air France-KLM at T3, Etihad and
     Saudia at T2, T5 only BA, Iberia and American). Not used for airlines that have codes in the scenery, since
     those are newer.
  5. *Learned* (`static.learnGates`, on by default): an airline seen parked 5+ times at the airport parks only
     within 350 m of those stands.

  When no installed livery passes, 5 is relaxed first, then 4; 1-3 never are, and the stand stays empty instead.
  The fallback pick (no statistics for the stand) follows the same filters. A zone is defined by stand numbers
  (`stands`), a name pattern (`labelPattern`), a `polygon` or a `circle`, with the options `strict`, `shared`,
  `types` and `excludeTypes` (see README). Logged in `statics.jsonl`: the reason for each choice (`model.how`, e.g.
  `terminal T2` or `statistics, relaxed: ...`), the zone of every stand (`ev: "zones"`) and the scenery codes in
  use (`ev: "scenery-codes"`). The UI state shows the zone of each parked aircraft.
- Learned stands are now stored by position in `cache/fleet/<ICAO>.json` (`stands`), so they survive another
  scenery of the airport. The old index-based `gates` are converted the next time the airport is loaded.
- **Start with the simulator** (Settings): adds "LiveTraffic MSFS.exe" to the `EXE.xml` of every installed MSFS
  (2020/2024, Steam and MS Store) so the simulator starts it; turning it off removes only that entry. A backup
  `EXE.xml.livetraffic.bak` is made before the first change.
- A second copy of the program exits at once when one is already running (it would inject every aircraft twice).

### Fixed
- **Airline codes of the scenery's stands were never read.** The request asked MSFS for `TAXI_PARKING_AIRLINE` /
  `CODE`, which the sim rejects (DATA_ERROR), so every airport had "0 parking spots with airline codes" and the
  scenery-codes filter for parked aircraft never applied. The field is `AIRLINE` / `NAME`; now e.g. iniBuilds OMDB
  gives 131 stands with codes (UAE; FDB, SEJ, AXB, WZZ) and the default EGLL its terminal airlines.
- **No A380 / B747-8 at airports whose scenery gives every stand the same small radius.** Code F aircraft were
  allowed only on stands with a radius of 38 m+, and iniBuilds OMDB has 32 m on all wide-body stands, so Emirates
  (whose most frequent type there is the A380) never got one. A heavy stand with no other stand closer than 83 m
  (room for an 80 m wingspan) now counts as code F too: at OMDB that is 37 stands, all of concourses A and D; the
  default EGLL, EDDF, LFPG, RCTP and KLAX get 8-15 more A380 stands each. The halves of a MARS stand do not count
  as neighbours of the big stand. The same check keeps a heavy gate with a radius under 26 m for wide-bodies
  (it was turned into a narrow-body gate) when its neighbours are at least 67 m away.
- **Parked airBaltic A220s, Finnair ATRs and JAL Dash 8s at Chicago.** Two causes:
  - Regional stands coded for a brand (UAL, AAL, DAL) got no regional liveries: those have the operator as their
    airline (SkyWest, Envoy, Republic) and the brand only in their parking codes. The livery's parking codes now
    count for the scenery's codes, and at a coded stand only a livery of that brand is taken (United Express CRJs
    at the United stands, American Eagle at the American ones).
  - The fallback pick then took any livery of an airline coded at the stand, even one that never flies to this
    airport. At gates it now takes only airlines that fly here (statistics, learned or live traffic); otherwise
    the stand stays empty.
- **Liveries in another airline's colours are no longer parked.** AIG wet-lease liveries such as "Lufthansa
  Airbus A220-300 - AirBaltic", "WestJet ... - Swoop" or "Qatar Airways ... - lsf Oman Air" have the airline of
  the title but the paint of the operator. They stay in use for live flights (the real aircraft looks like that),
  but not as parked airliners. Detected from the title variant naming the operator of `ui_variation`; "opb"
  liveries (brand colours) are not affected.

## 0.3.1 - 2026-10-09

### Fixed
- **Nose wheel in the air on the ground**: aircraft on the ground (parked and taxiing) were held exactly level,
  but most models rest slightly nose-down (`static_pitch` -0.1 to -1.7 deg in AIG and FSLTL), so with the main
  wheels on the ground the nose wheel floated up to half a metre above it. The resting pitch is now read from each
  model's `flight_model.cfg` and used on the ground.

## 0.3.0 - 2026-10-08

### New
- **`LiveTraffic MSFS.exe`** in the program folder: starts the program like `start.bat` (same arguments
  `app|browser|none`), but can be pinned to the taskbar / Start menu. It is also the program window (it replaces
  `app\LiveTrafficWindow.exe`), so the pinned icon, the console and the window are one taskbar icon. The console
  opens in the classic console window, not in Windows Terminal (a Terminal tab would be a separate icon).
- **Airport ground vehicles shown as vehicles**: follow-me cars, fire trucks, tugs and other vehicles that
  transmit ADS-B (category C1/C2, or type `GND` in the aircraft databases) are no longer drawn as aircraft. By
  default they appear as default MSFS ground vehicles (fire truck for emergency vehicles; tug, bus or truck when
  the callsign says so; airport cars otherwise), moved along their received track within 3 NM of you. Setting
  `groundVehicles.mode`: `vehicles` / `hide` / `aircraft` (Settings -> Aircraft in the sim). Towers and obstacles
  (`TWR`, C3-C7) are never shown. Replaces `ignoreGroundVehicles`.

### Fixed
- **Ground vehicles drawn as aircraft**: a vehicle is recognised once and stays one for the session. Before, only
  positions carrying category C* were dropped, so the same vehicle came back as an aircraft from a source that does
  not report the category (OpenSky), and vehicles/towers with only the type `GND`/`TWR` were always shown.
- **Parked aircraft with AIG: the same aircraft on every ramp** (e.g. 30 NetJets Citations at EGCC, Iberia
  A321s on the cargo ramps at LSZH). Business jet ramps now use every installed business jet type (AIG has
  Falcons, Gulfstreams, Globals...), not only LJ25/C25C/C56X. On cargo, GA and business jet ramps a livery is
  used at most twice when others are available, and never more than 4 times (the ramp stays empty instead).
  Gates are unchanged: a hub really is full of the home carrier.
- **Parked aircraft far from the jetway**: aircraft stood in the middle of the stand circle, which sceneries put
  anywhere from 5 to 50+ m behind the jetway (EGCC). At gates the jetway positions are now requested from the
  sim (SimConnect jetway data) and the aircraft is moved forward along the stand heading until its nose is 6 m
  behind the jetway rotunda, using the aircraft length (per type, else per size class). Gates without jetway data:
  nose 3 m short of the front edge of the stand circle. Never moved backwards; at most 45 m.
- **AIG freighters recognised**: "747-400F", "767-300ERF", "A330-300P2F", "- BDSF", "- BCF", "- PCF", "- SF"
  count as freighters (cargo ramps only, never passenger gates). Passenger liveries whose name only looked
  like a freighter ("Surf City", "UNCF") are no longer put on cargo ramps.

### Removed
- Desktop shortcut creation (`create-shortcut.bat`, Settings -> Start -> Desktop shortcut): pin
  `LiveTraffic MSFS.exe` instead.

## 0.2.0 - 2026-10-07

### New
- **Parked aircraft at the destination**: during the approach (descending, airport roughly ahead, within
  `static.approachNm`, default 40 NM) the stands of the destination are filled in advance, so they are there
  when you land - before, only the airport you were at got them, and the destination only a few km before
  touchdown. The destination can also be set by hand (`static.destination`, ICAO).
- **AIG AI Traffic and FS Traffic (Just Flight) models** besides FSLTL. Model sets are found in the Community
  folder by name and can be switched on/off; when several sets have the livery, the preferred one is used
  (Settings -> Aircraft models; `modelSources`, `modelPriority`, `modelFolders`). Applies without restart.
- **Choose the Community folder manually**: Settings -> Aircraft models -> Browse... (Windows folder dialog).
  The automatic search now also checks the usual install folders on all drives. If no folder or no models
  are found, the program keeps running and the window asks for the folder (red notice on the map).
- **Parked aircraft are cold & dark**: engines shut down (again if the sim AI restarts them), all lights off
  (`static.coldDark`, on by default).
- **"Update type and livery on the fly" switch** (`liveries.liveUpdate`): turn it off on weaker PCs - the
  model chosen at spawn stays, no re-matching / re-creating, airline statistics update every 30 s.
- **Desktop shortcut**: `create-shortcut.bat` (optionally `create-shortcut.bat app|browser|none`) or
  Settings -> Start -> Desktop shortcut.
- ADS-B sources: a source failing for 3 minutes while another works is switched off for 10 minutes; the
  window shows why a source fails (HTTP error, timeout) and why there is no traffic (no answer / no ADS-B
  coverage here).

### Fixed
- The player's aircraft on the map always pointed north (heading 000); it now follows the real heading.
- FS Traffic's white "Just Flight" house liveries are treated as blank and not used.

## 0.1.0 - first public release

- Live ADS-B traffic in MSFS 2020/2024 from adsb.fi, adsb.lol and (optionally) OpenSky.
- FSLTL models and liveries; airline-aware livery substitution, freighter liveries on cargo ramps.
- Runway take-offs and landings, taxiway snapping, ground separation, runway protection for the player.
- Parked aircraft at gates and cargo stands.
- Program window (browser tab or separate app) with map, flight cards and settings; Russian and English.
- Detailed session logs for bug reports (logs\<date_time>\).
- Portable Node.js included: unpack and run start.bat.
