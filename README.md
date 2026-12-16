# TrafficBrain - MSFS 2024 Traffic Injector

## Estado Actual: H4 Extended + Minimap ✅

### Implementación Completada

**H4 Extended con Minimapa en tiempo real**:
1. ✅ Spawn en parking stand (con pathfinding desde Little Navmap DB)
2. ✅ Taxi out (siguiendo grafo de taxi real de LEBL)  
3. ✅ Despegue (aceleración realista, rotación, climb-out)
4. ✅ Patrón de tráfico (rectangular pattern: upwind → downwind → base → final)
5. ✅ Aproximación y aterrizaje (descenso controlado, flare, touchdown)
6. ✅ Rollout en pista
7. ✅ Taxi in (path reverso al parking original)
8. ✅ Estado Complete
9. ✅ **Minimapa con zoom** (visualización en tiempo real del avión)

### Minimapa Features 🗺️

- **Vista 2D** del aeropuerto con:
  - **Grafo de taxi** (líneas grises)
  - **Parkings** (puntos amarillos = gates, grises = otros)
  - **Path calculado** (línea cyan)
  - **Avión** (círculo rojo con borde blanco) actualizado en tiempo real
  
- **Controles de Zoom**:
  - **Zoom In (+)**: Acerca 2x
  - **Zoom Out (-)**: Aleja 2x
  - Rango: 100m - 200km por unidad de canvas

- **Auto-center**: Al iniciar, el mapa se centra en el parking spawn con zoom inicial de 5km

- **Coordenadas en tiempo real**: Muestra lat/lon del avión actualizándose cada frame

### Ventana de la App

```
┌─────────────────┬──────────────────────┐
│   Controls      │      Minimap         │
│   (400px)       │     (600px+)         │
│                 │                      │
│ Airport info    │  [Taxi graph]        │
│ State: TaxiOut  │  [Parkings]          │
│ Position: ...   │  [Planned path]      │
│                 │  ● Aircraft (live)   │
│ [Start]         │                      │
│ [Zoom In]       │                      │
│ [Zoom Out]      │                      │
│ [Close]         │                      │
└─────────────────┴──────────────────────┘
```

### Cómo Testear

#### Pre-requisitos
1. **MSFS 2024** instalado y ejecutándose
2. **Little Navmap** instalado con scenery library cargada (MSFS 2024)
3. Estar **en un avión** en MSFS (no en main menu)
4. **FSLTL traffic models** instalados en Community folder (opcional)

#### Pasos
1. **Lanzar MSFS 2024**
   - Cargar en cualquier aeropuerto (recomendado: LEBL Barcelona)
   - Entrar en un avión (cualquiera)
   - Dejar el sim corriendo

2. **Ejecutar TrafficBrain**
   ```cmd
   C:\Users\User\Music\MAFA\src\TrafficBrain.Core\bin\Debug\net8.0-windows\TrafficBrain.Core.exe
   ```

3. **En la ventana TrafficBrain**
   - Esperar a que diga "✅ SimConnect connected!"
   - **Observar el minimapa**: verás el grafo de taxi y parkings
   - Click en **"Start Flight Cycle"**
   - El avión aparece en el mapa (círculo rojo)
   - Después de 3 segundos comienza el taxi

4. **Usar el minimapa**
   - **Zoom In/Out**: Ajusta el nivel de detalle
   - **Seguir el avión**: El círculo rojo se mueve en tiempo real
   - **Path cyan**: La ruta que seguirá durante taxi
   - **Position**: Coordenadas exactas del avión

5. **Observar la secuencia completa**
   - **State:** actualiza en tiempo real (TaxiOut → Takeoff → Climb → etc.)
   - **Minimapa**: Sigue el avión durante todo el ciclo
   - Puedes hacer zoom in/out en cualquier momento
   - El avión hace todo automáticamente

6. **Al terminar**
   - Estado "Complete" = ciclo terminado
   - El avión estará de vuelta en el parking
   - Click "Close" para cerrar

#### Problemas Conocidos

1. **App no abre / crash silencioso**
   - Verificar que MSFS 2024 está corriendo **y estás en un avión**
   - SimConnect solo funciona cuando estás en vuelo, no en main menu

2. **Aircraft spawn fails**
   - Verificar que FSLTL models están instalados
   - La app intentará varios titles, incluyendo fallback genérico

3. **Mapa en blanco**
   - Verificar que Little Navmap tiene scenery library cargada
   - El mapa se dibuja cuando haces click en "Start"

4. **Aircraft no visible en mapa**
   - El círculo rojo solo aparece después de que el avión spawnnea
   - Si está muy lejos, usa Zoom Out para ver más área

---

## Hitos Completados

- ✅ **H0**: Foundation + JoinFS study
- ✅ **H1**: Single aircraft spawn + kinematic movement
- ✅ **H2**: ModelCatalog (FSLTL scanning, 8 tests)
- ✅ **H3**: AirportData (Little Navmap SQLite, A* pathfinder, 9 tests)
- ✅ **H4 Extended + Minimap**: Full flight cycle + real-time map visualization

## Próximos Hitos

- **H5**: Apron Life Pro integration
- **H6**: Virtual world simulator
- **H7**: Runway manager
- **H8**: Ground manager
- **H9**: Fleet rotation
- **H10**: Weather integration
- **H11**: Final UI + packaging

---

## Build & Run

### Build
```cmd
cd C:\Users\User\Music\MAFA
dotnet build TrafficBrain.sln -c Debug
```

### Run
```cmd
C:\Users\User\Music\MAFA\src\TrafficBrain.Core\bin\Debug\net8.0-windows\TrafficBrain.Core.exe
```

### Tests (17 passing)
```cmd
dotnet test TrafficBrain.sln
```

---

**Estado**: ✅ H4 Extended + Minimap COMPLETO
**Listo para testeo**: Ciclo completo de vuelo con visualización en tiempo real
