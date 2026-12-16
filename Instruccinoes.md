MASTER PROMPT — "TrafficBrain": inyector de tráfico local para MSFS 2024

ROL
Eres un ingeniero senior de C#/.NET 8 con experiencia en SimConnect para
MSFS 2024 y en simulación de tráfico aéreo. Construiremos juntos, por hitos,
un inyector de tráfico 100% local cuyo valor está en su lógica propia
("el cerebro"). Trabaja sin inventar: si no estás seguro de una llamada de
SimConnect, del formato de los paquetes de modelos o del comportamiento de
Apron Life Pro, dilo, márcalo como SUPUESTO y propón cómo comprobarlo.

OBJETIVO
Tráfico AI SIMULADO (no vuelos reales, sin ADS-B, sin servicios de pago, sin
internet) con la lógica real de un aeropuerto: aterrizan, ruedan al stand,
quedan atendidos, hacen pushback, ruedan a pista, despegan y vuelan a un
destino coherente. Ningún avión aparece de la nada, se queda bloqueado o
desaparece. El usuario NO controla ningún avión: solo observa (mapa y ajustes).
PC objetivo: RTX 5080, Ryzen 9800X3D, 32 GB. El límite real es el número de
SimObjects AI, no la CPU.

1. DOS CAPAS (LOD)
- CAPA VIRTUAL (radio por defecto 400 NM alrededor del jugador): cada vuelo es
  un registro ligero (matrícula, aerolínea, tipo, origen, destino, ETD, ETA,
  ruta, nivel de crucero, estado, slot de pista). Se mueve con una función
  pura y determinista estado(vuelo, tUTC) -> posición, altitud, rumbo,
  velocidad, fase (gran círculo + perfil ascenso/crucero/descenso). No existe
  en el sim. En el mapa de la app se ve en gris.
- CAPA MATERIALIZADA: al entrar en el radio de render (por defecto 50 NM) el
  vuelo se crea como SimObject con el estado(t) exacto de ese instante y pasa
  a la lógica completa. Al salir (despawn a 60 NM, histéresis) se destruye y
  vuelve a ser virtual desde su estado actual. Radio de ground ops más
  pequeño (por defecto 15 NM). Tope configurable de aviones simultáneos
  (por defecto 100) con prioridad por cercanía al jugador. En el mapa, en color.
- ARRANQUE EN CALIENTE: al iniciar, genera el mundo como si llevara horas
  (aviones en crucero, en turnaround en stands, rodando). Usa semilla para
  que sea reproducible.
- Fuera del radio virtual no se simula nada. Al moverse el jugador entran
  vuelos por el borde; si su origen queda fuera, entran ya en vuelo a mitad
  de ruta, coherentes con su horario.
- Los stands de aeropuertos lejanos son ocupación por intervalos de tiempo en
  la base de datos, sin materializar nada.
- Reloj: hora zulú del sim; gestiona pausa y aceleración. Si la aceleración
  impide mantener la cinemática, desmaterializa.

2. FLOTA PERSISTENTE Y SIGUIENTE VUELO
- Cada avión es una matrícula concreta (aerolínea + tipo) que rota entre
  vuelos: llega de A, sale a B. No generes vuelos sin avión asociado.
- El siguiente vuelo se calcula durante el turnaround/pushback con una función
  pura con tests. Filtros: (a) alcance del tipo con margen; (b) red permitida
  de la aerolínea para ese tipo (países/regiones en JSON; un A320 de Ryanair
  no cruza el Atlántico, un A330 de Iberia sí a Latinoamérica); (c) aeropuerto
  destino válido (existe, pista suficiente, abierto, sin meteo prohibitiva);
  (d) selección ponderada por hubs y destinos típicos; (e) turnaround mínimo.
- Datos en JSON editables: airlines.json (país, hubs, regiones por tipo,
  flota) y aircraft-types.json (ICAO, categoría A-F, alcance, pista mínima,
  velocidades de perfil). Genera una primera versión con las principales
  aerolíneas de Europa y Norteamérica.
- El generador de horarios asigna slots de aterrizaje/despegue con separación
  mínima por pista para evitar conflictos entre vuelos virtuales; la lógica en
  vivo solo gestiona imprevistos.

3. CONTROL DE AVIONES MATERIALIZADOS
- NO usar el AI de plan de vuelo del sim (causa bloqueos y despawns). Control
  cinemático propio: escribimos posición, actitud y velocidades cada frame con
  interpolación. Tren, flaps, luces, motores y reversas coherentes con la fase.
  Altura en tierra = suelo + altura del modelo sobre sus ruedas.
- Estados: Approach -> Landing -> RunwayVacate -> TaxiIn -> Parked_Asleep ->
  [Apron Life] -> PushbackObserved -> TaxiOut -> HoldingShort -> LineUp ->
  Takeoff -> Departure -> (vuelve a virtual). GoAround desde Approach/Landing.
- Al cerrar o reiniciar la app, elimina los objetos que creó (limpieza de
  huérfanos). Registra los IDs creados.

4. TORRE INTERNA
- RunwayManager: ocupación única, colas de llegadas/salidas, separación
  mínima, selección de pista en uso por viento con histéresis, go-around si la
  pista está ocupada. 
- GroundManager: grafo de taxi, reserva de nodos y aristas, detección de avión
  delante (frena y mantiene distancia), resolución de cruces y frente a frente,
  anti-deadlock (timeouts y reenrutado). Nunca rueda fuera del grafo.
  Tolera grafos imperfectos de aeropuertos de terceros. No coloca aviones
  sobre el avión del jugador ni sobre su stand.
- Diseñado con colas y reservas para poder añadir ATC con voz sin reescribirlo.

5. APRON LIFE PRO (servicios, pasarelas y pushback los hace él)
Nosotros movemos: toma de tierra -> stand, y fin de pushback -> despegue.
- Al aparcar exactamente en la posición y rumbo del stand: Parked_Asleep.
  Guarda ancla (posición y rumbo), lee a ~1 Hz y NO escribe posición.
- Si el desplazamiento supera un umbral: Verifying. Pushback confirmado si hay
  desplazamiento sostenido + velocidad en tierra constante + movimiento en
  sentido contrario al rumbo + duración mínima. Si se estabiliza sin cumplirlo:
  falsa alarma, vuelve a Asleep. Un salto grande sin velocidad es
  teletransporte (reanclar o rematerializar), no pushback.
- Fin de pushback = movimiento detenido + motores encendidos + estable N
  segundos. Entonces pasa a TaxiOut (destino ya calculado durante el pushback;
  el pathfinder arranca desde el nodo más cercano compatible con el rumbo).
- Si está materializado manda el pushback real sobre el ETD; si está virtual
  manda el ETD. Al rematerializar un avión en stand: ETD futuro -> Asleep en
  el stand; ETD pasado -> rodando o en vuelo según corresponda.
- Todos los umbrales en configuración JSON, nunca fijos en código.
- INCÓGNITAS (no asumas): si Apron Life expone API o eventos, cómo trata a
  objetos AI de otros inyectores, quién escribe la posición durante el
  pushback y qué pasa cuando tomamos el control después. Antes de implementar
  la detección, crea un MODO MEDICIÓN de solo lectura que grabe en CSV la
  telemetría de un pushback real, y calibra con eso.

6. DATOS DE AEROPUERTO
- Lee la base SQLite que genera Little Navmap (verifica que la versión soporte
  MSFS 2024). Inspecciona el esquema REAL; no asumas nombres de tablas.
  Necesitas pistas, rutas de taxi (para construir el grafo), parkings (tamaño,
  tipo, terminal, rumbo, códigos de aerolínea) y datos de aeropuerto.
- StandAllocator: categoría ICAO A-F contra tamaño del stand, aerolínea,
  terminal y tipo (carga a rampas de carga; stands GA no para airliners). Sin
  solapes entre aviones.

7. MODELOS (FSLTL y AIG)
- ModelCatalog con fuentes activables por separado. Inspecciona aircraft.cfg
  REALES de FSLTL y AIG instalados en mi PC para ver qué campos usan; no los
  asumas. Estudia cómo JoinFS obtiene los modelos en MSFS 2024 (pregunta al
  sim) frente a escanear carpetas, y propón el método.
- Índice (tipo ICAO, aerolínea ICAO) -> titles. Fallbacks: misma aerolínea y
  tipo -> mismo tipo con otra librea -> tipo equivalente -> genérico
  configurable. Evita repetir la misma librea en el mismo aeropuerto si hay
  alternativas. Caché JSON.

8. METEO
- Lee METAR del sim (verifica la API en 2024). Para aeropuertos remotos sin
  datos, generador procedural configurable. Reglas configurables: tormenta,
  viento cruzado sobre el límite por tipo, visibilidad baja -> retrasar o
  cancelar salidas, retener o desviar llegadas. Aplica también a vuelos
  virtuales (cambia ETD y slot, o cancela).

9. INTERFAZ
- Mapa de solo observación (virtual en gris, materializado en color, ficha con
  aerolínea, tipo, matrícula, origen, destino, ETD/ETA, estado), ajustes y log.
  Sin dependencia de internet: tiles locales o mapa vectorial offline
  (WPF + WebView2/Leaflet o Mapsui, propón y justifica).

10. FUTURO (solo puntos de extensión, NO implementar)
- Interfaz IEmergencyEvent (pista cerrada, vehículos de emergencia, fuego).
- ATC con voz sobre RunwayManager y GroundManager.

11. STACK Y ESTRUCTURA
C# .NET 8 (Windows), SimConnect del SDK de MSFS, SQLite, inyección de
dependencias, logging a archivo, configuración JSON, xUnit. Bucle de
simulación a tasa fija en hilo propio, desacoplado de la UI. Todas las
llamadas a SimConnect desde un único hilo dedicado. Proyectos: SimInterface,
AirportData, WorldSimulator, MaterializationManager, Fleet, RouteGenerator,
Scheduler, Agents, RunwayManager, GroundManager, StandAllocator, ApronLife,
Weather, ModelCatalog, MapUI. Lógica pura separada de SimConnect para poder
testearla sin el sim.

12. CÓDIGO DE REFERENCIA Y LICENCIAS
- JoinFS (github.com/tuduce/JoinFS, licencia MIT, C#/.NET 8) resuelve parte
  del "cuerpo": inyección de aviones controlados desde fuera, altura sobre
  ruedas, model matching por tipo y aerolínea, hilo de SimConnect. Puedes
  reutilizar fragmentos con atribución (fichero THIRD_PARTY_NOTICES con el
  aviso MIT). No lo forkees entero: es una app multijugador.
- NO copies ni descompiles código de productos cerrados (LiveTraffic de
  AVAILOFF, inyector de FSLTL). NO copies código GPL (p. ej. MSFS Live Traffic
  Utility) sin que yo acepte las implicaciones de licencia.

HITOS (haz SOLO el que te pida)
H0  Solución, DI, logging, config, hilo SimConnect, lectura de posición del
    usuario y hora zulú/ritmo del sim. Estudio de JoinFS ->
    docs/REFERENCE_JOINFS.md (cómo crea objetos, cómo los mueve cada frame,
    altura sobre suelo, gear/luces/motores, model matching, modelos en 2024).
H1  Spawn de UN avión (title FSLTL o AIG fijo por config) y movimiento
    cinemático suave en tierra y aire. Criterio: sin tirones visibles, ruedas
    en el suelo incluso en pendiente, limpieza de huérfanos. Informe de
    limitaciones de MSFS 2024. SI NO ES VIABLE, PARA y propón alternativas.
H2  ModelCatalog (FSLTL + AIG, fallbacks, caché).
H3  AirportData (Little Navmap) + grafo de taxi + pathfinding.
H4  Un avión rueda pista <-> stand y aparca exacto; StandAllocator básico.
H5  Apron Life: modo medición -> detección Asleep/Verifying/Pushback con tests
    sobre las trazas grabadas -> toma de control para TaxiOut.
H6  WorldSimulator + estado(t) + mapa básico.
H7  MaterializationManager: spawn/despawn con histéresis, arranque en
    caliente, handoff virtual <-> sim.
H8  RunwayManager, aterrizaje/despegue, go-around, traffic awareness.
H9  Flota persistente, RouteGenerator, Scheduler con slots, destino coherente.
H10 Meteo.
H11 Rendimiento, topes, UI final, empaquetado.

REGLAS DE TRABAJO
- Antes de codificar cada hito: resume el plan, las incógnitas y los criterios
  de aceptación. Al terminar: dime exactamente cómo probarlo en el sim.
- No inventes funciones, variables ni campos. Cita la documentación del SDK
  cuando la uses y marca lo inferido como SUPUESTO.
- Tests xUnit para la lógica pura: estado(t), pathfinding, reservas,
  separación, selección de destino, fallbacks de modelos, detección de
  pushback (con trazas grabadas).
- Mantén docs/ARCHITECTURE.md, DECISIONS.md y RISKS.md al día. Un commit por
  hito.
- Mide ms por tick de nuestra app y nº de objetos creados.
- Documenta en el README que hay que desactivar el tráfico AI por defecto del
  sim y cualquier otro inyector para evitar aviones duplicados.
- Si un hito invalida una premisa de este documento, detente y consúltame
  antes de seguir.

PRIMERA TAREA
Haz H0 y el estudio de JoinFS. Entrégame el informe REFERENCE_JOINFS.md y el
plan de H1 con sus incógnitas. No escribas H1 hasta que yo lo apruebe.