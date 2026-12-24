# Airline logos (Test 170)

One 256x256 PNG per ICAO operator code, stored as base64 text
(`<ICAO> <base64>` per line) in `logos.b64.txt`, embedded as a
resource and decoded to a local cache on first use, shown in
the timetable and flight card to identify the operator. 113 of the
114 operators in `airlinetypes.json` have a real name logo; `ACR`
(Aerocenter) has no verifiable logo and keeps the generated tile.

## Sources (downloaded 2026-12-24, normalized locally)

- 94 logos: Flyt Wingsuit full-logo PNGs
  (`cdn.jsdelivr.net/npm/flyt-wingsuit-logo@1/logos/full/<slug>.png`,
  index `data/by-icao.json` from github.com/leonardomoreira/flyt-wingsuit).
- 4 logos (FJO, JDI, PAV, SAZ): github.com/imgmongelli/airlines-logos-dataset
  `images/<ICAO>.png`.
- 15 logos from the operator's own website or official channels:
  AME (Ejército del Aire y del Espacio, defensa.gob.es), EAX
  (easbcn.com), ELI (eliojet.com), FFN (flyandfun.es), FYS
  (europeanflyers.com), INI (initium-aviation.com), MAF
  (misterair.ro), QFY (pilot-expo.com), RIS (aeris.es), ROG
  (CESDA), SVW (globaljet.aero), ULC (Albinati, via
  planespotters.net), UNI (eurami.org), VOR (fcs.aero), WFA
  (worldaviationato.com).

Each logo was trimmed, centred on a white tile (dark tile for the
two white-on-transparent marks, ELI and SVW) and resized to
256x256. No logo was redrawn or altered beyond scaling/background.

## Rights

Airline names and logos are trademarks of their respective owners.
Neither Flyt Wingsuit nor the dataset grants any licence in the
underlying marks (Flyt's disclaimer says so explicitly; the
dataset's MIT licence covers its repository, not the trademarks).
These files are bundled only so the timetable can identify each
operator, like an airport departure board. If TrafficBrain is ever
distributed commercially, replace this folder with licensed assets
or remove it: the app falls back to generated tiles automatically
when a logo file is missing.
