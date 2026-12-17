# Fase 3 — accidentes: motor listo, sin tocar lo que estás probando

`AccidentEngine.cs` es un archivo aparte para `src/TrafficBrain.SimInterface/`.
No toca `AircraftManager.cs` ni `flight.js`: la máquina de estados sigue
mandando y el motor solo emite una **directiva** (bajar a X ft, desviarse,
go-around, hold, rechazar despegue…). LiveTraffic solo lo pinta.

## Respuestas a las preguntas de tu plan

- **¿C# o Node?** C#. La emergencia cambia la ruta, y la ruta la decide la
  máquina de estados. Si Node modificara `flight.js` para emergencias,
  romperías tu propia regla de no tocar el sistema de movimiento.
- **¿Distribución?** Tasa por hora de vuelo convertida con `1-exp(-rate·dt)`:
  independiente del framerate. Tirar un dado por frame haría la frecuencia
  dependiente de los FPS.
- **¿Varias a la vez?** Sí, independientes, con tope configurable (3 por
  defecto) para que un mal minuto no convierta el aeropuerto en una escena
  de emergencias. Cada avión resuelto entra en cooldown de 30 min.
- **¿Resolución?** Automática cuando la respuesta termina (aterrizó tras el
  desvío, acabó el hold) y manual con `Resolve()` para probar.
- **Probar sin esperar horas:** `Inject(id, EmergencyType.EngineFailure, …)`
  fuerza una ya. Con `Seed` fijo, el escenario es reproducible.
- Squawk real: 7700 general, 7600 radio.

## Integración (cuando la fase 2 esté confirmada, no antes)

1. Copia `AccidentEngine.cs` a `src/TrafficBrain.SimInterface/`.
2. En el snapshot JSON añade el campo opcional `emergency`
   (`EmergencyInfo` ya lleva los nombres camelCase de tu esquema).
3. Donde hoy construyes el snapshot, una llamada por avión y tick:

```csharp
var emergency = _accidents.Tick(id, _state.ToString(), _currentAlt, dt);
if (emergency is not null) ApplyDirective(emergency.Directive);
```

`ApplyDirective` es el único código nuevo en el manager: reasigna
altitud/velocidad objetivo y banderas de desvío/go-around usando la
cinemática que ya tienes. Ojo con `RejectTakeoff`: el motor lo pide,
pero el manager debe comprobar V1 — por encima de V1 se continúa y se
vuelve, no se rechaza.

## Estado

Sin compilar (sigo sin dotnet): llaves balanceadas y sin dependencias
fuera de `System.Text.Json`. Desactivado por defecto
(`Enabled = false`); `Inject()` funciona igualmente para probar.
