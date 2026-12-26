// TrafficBrain - FSLTL aircraft profile catalog (night work 2026-12-22).
// Compatible with AircraftTypeProfile in AircraftProfile.cs (same constructor).
// Dimensions/weights: public approx. VR/VAPP, crosswind, distances, turn radius: design estimates,
// to be refined per type against manuals / Jon's sim tests. Wake/approach categories derived
// from MTOW and VAPP per ICAO bands in CONTEXTO-AVIONES-AEROPUERTOS.md.
using System.Collections.Generic;

namespace TrafficBrain.SimInterface;

/// Engine-facing extras that AircraftTypeProfile does not carry yet:
/// wake category (separation), approach category (turn radius/minima),
/// required distances at reference weight (backtrack / go-around braking),
/// and minimum pavement turn radius (taxi pathfinding / backtrack turn).
public sealed record AircraftEngineProfile(
    AircraftTypeProfile Type,
    char WakeCategory,
    char ApproachCategory,
    double RequiredTakeoffDistanceAtReferenceMeters,
    double RequiredLandingDistanceAtReferenceMeters,
    double MinTurnRadiusMeters);

public static class AircraftProfileCatalog
{
    public static readonly IReadOnlyDictionary<string, AircraftEngineProfile> All =
        new Dictionary<string, AircraftEngineProfile>
        {
            ["BCS1"] = new(new AircraftTypeProfile("BCS1", "Airbus A220-100", "Generic", "CA", AircraftRole.PassengerAirliner, 35.1, 35.0, 125, 35400, 46500, 63100, 54900, 54266, 49410, 135, 128, 0.78, 32, 10), 'M', 'C', 1810, 1330, 25.2),
            ["BCS3"] = new(new AircraftTypeProfile("BCS3", "Airbus A220-300", "Generic", "CA", AircraftRole.PassengerAirliner, 35.1, 38.7, 150, 37080, 50300, 70500, 58400, 60630, 52560, 140, 132, 0.78, 32, 10), 'M', 'C', 1880, 1370, 27.9),
            ["A30B"] = new(new AircraftTypeProfile("A30B", "Airbus A300B4", "Generic", "EU", AircraftRole.PassengerAirliner, 44.8, 54.1, 266, 89000, 126000, 165000, 138000, 141900, 124200, 150, 138, 0.78, 32, 10), 'H', 'C', 2209, 1527, 39.0),
            ["A306"] = new(new AircraftTypeProfile("A306", "Airbus A300-600", "Generic", "EU", AircraftRole.PassengerAirliner, 44.8, 54.1, 266, 90500, 130000, 171700, 140000, 147662, 126000, 152, 140, 0.78, 32, 10), 'H', 'C', 2252, 1550, 39.0),
            ["A306F"] = new(new AircraftTypeProfile("A306F", "Airbus A300-600F", "Generic", "EU", AircraftRole.CargoAirliner, 44.8, 54.1, 0, 90500, 130000, 171700, 140000, 147662, 126000, 152, 140, 0.78, 32, 10), 'H', 'C', 2252, 1550, 39.0),
            ["A310"] = new(new AircraftTypeProfile("A310", "Airbus A310-300", "Generic", "EU", AircraftRole.PassengerAirliner, 43.9, 46.7, 220, 83900, 114000, 164000, 124000, 141040, 111600, 148, 137, 0.78, 32, 10), 'H', 'C', 2179, 1497, 33.6),
            ["A318"] = new(new AircraftTypeProfile("A318", "Airbus A318", "Generic", "EU", AircraftRole.PassengerAirliner, 34.1, 31.4, 107, 39300, 53000, 68000, 57500, 58480, 51750, 135, 128, 0.78, 38, 10), 'M', 'C', 1810, 1330, 22.6),
            ["A319"] = new(new AircraftTypeProfile("A319", "Airbus A319", "Generic", "EU", AircraftRole.PassengerAirliner, 34.1, 33.8, 144, 40800, 57000, 75500, 62500, 64930, 56250, 140, 132, 0.78, 38, 10), 'M', 'C', 1880, 1370, 24.3),
            ["A320"] = new(new AircraftTypeProfile("A320", "Airbus A320", "Generic", "EU", AircraftRole.PassengerAirliner, 34.1, 37.6, 180, 42600, 62500, 78000, 66000, 67080, 59400, 145, 137, 0.78, 38, 10), 'M', 'C', 1950, 1420, 27.1),
            ["A20N"] = new(new AircraftTypeProfile("A20N", "Airbus A320neo", "Generic", "EU", AircraftRole.PassengerAirliner, 35.8, 37.6, 186, 42600, 62500, 79000, 67400, 67940, 60660, 145, 138, 0.78, 38, 10, WingAreaSquareMeters: 122.6), 'M', 'C', 1950, 1430, 27.1),
            ["A321"] = new(new AircraftTypeProfile("A321", "Airbus A321", "Generic", "EU", AircraftRole.PassengerAirliner, 34.1, 44.5, 220, 48500, 75600, 93500, 77800, 80410, 70020, 150, 142, 0.78, 38, 10), 'M', 'D', 2050, 1481, 32.0),
            ["A21N"] = new(new AircraftTypeProfile("A21N", "Airbus A321neo", "Generic", "EU", AircraftRole.PassengerAirliner, 35.8, 44.5, 236, 50100, 75600, 97000, 79200, 83420, 71280, 152, 143, 0.78, 38, 10), 'M', 'D', 2086, 1493, 32.0),
            ["A321F"] = new(new AircraftTypeProfile("A321F", "Airbus A321P2F", "Generic", "EU", AircraftRole.CargoAirliner, 34.1, 44.5, 0, 48500, 75600, 93500, 77800, 80410, 70020, 150, 142, 0.78, 38, 10), 'M', 'D', 2050, 1481, 32.0),
            ["A332"] = new(new AircraftTypeProfile("A332", "Airbus A330-200", "Generic", "EU", AircraftRole.PassengerAirliner, 60.3, 58.8, 293, 120000, 170000, 242000, 182000, 208120, 163800, 155, 142, 0.82, 40, 10), 'H', 'D', 2450, 1630, 42.3),
            ["A333"] = new(new AircraftTypeProfile("A333", "Airbus A330-300", "Generic", "EU", AircraftRole.PassengerAirliner, 60.3, 63.7, 300, 124500, 175000, 242000, 187000, 208120, 168300, 158, 144, 0.82, 40, 10), 'H', 'D', 2492, 1657, 45.9),
            ["A338"] = new(new AircraftTypeProfile("A338", "Airbus A330-800neo", "Generic", "EU", AircraftRole.PassengerAirliner, 64.0, 58.8, 257, 131000, 176000, 251000, 186000, 215860, 167400, 155, 142, 0.82, 40, 10), 'H', 'D', 2470, 1636, 42.3),
            ["A339"] = new(new AircraftTypeProfile("A339", "Airbus A330-900neo", "Generic", "EU", AircraftRole.PassengerAirliner, 64.0, 63.7, 300, 135000, 181000, 251000, 191000, 215860, 171900, 158, 144, 0.82, 40, 10), 'H', 'D', 2512, 1663, 45.9),
            ["A343"] = new(new AircraftTypeProfile("A343", "Airbus A340-300", "Generic", "EU", AircraftRole.PassengerAirliner, 60.3, 63.7, 295, 129300, 178000, 276500, 192000, 237790, 172800, 160, 145, 0.82, 40, 10), 'H', 'D', 2597, 1674, 45.9),
            ["A345"] = new(new AircraftTypeProfile("A345", "Airbus A340-500", "Generic", "EU", AircraftRole.PassengerAirliner, 63.5, 67.9, 313, 170400, 225000, 380000, 240000, 326800, 216000, 165, 148, 0.83, 40, 10), 'H', 'D', 2897, 1773, 48.9),
            ["A346"] = new(new AircraftTypeProfile("A346", "Airbus A340-600", "Generic", "EU", AircraftRole.PassengerAirliner, 63.5, 75.4, 380, 177800, 245000, 380000, 259000, 326800, 233100, 168, 150, 0.83, 40, 10), 'H', 'D', 2939, 1820, 54.3),
            ["A359"] = new(new AircraftTypeProfile("A359", "Airbus A350-900", "Generic", "EU", AircraftRole.PassengerAirliner, 64.8, 66.8, 325, 142400, 195700, 283000, 207000, 243380, 186300, 158, 142, 0.85, 40, 10), 'H', 'D', 2583, 1666, 48.1),
            ["A35K"] = new(new AircraftTypeProfile("A35K", "Airbus A350-1000", "Generic", "EU", AircraftRole.PassengerAirliner, 64.8, 73.8, 410, 155000, 223000, 319000, 236000, 274340, 212400, 162, 145, 0.85, 40, 10), 'H', 'D', 2719, 1737, 53.1),
            ["A388"] = new(new AircraftTypeProfile("A388", "Airbus A380-800", "Generic", "EU", AircraftRole.PassengerAirliner, 79.8, 72.7, 525, 277000, 361000, 575000, 394000, 494500, 354600, 155, 145, 0.85, 40, 10, WingAreaSquareMeters: 845.0), 'J', 'D', 3190, 1963, 52.3),
            ["AT45"] = new(new AircraftTypeProfile("AT45", "ATR 42-500", "Generic", "EU", AircraftRole.PassengerAirliner, 24.6, 22.7, 48, 11450, 16400, 18600, 18300, 15996, 16470, 105, 105, 0.41, 30, 10), 'M', 'B', 1390, 1100, 16.3),
            ["AT46"] = new(new AircraftTypeProfile("AT46", "ATR 42-600", "Generic", "EU", AircraftRole.PassengerAirliner, 24.6, 22.7, 50, 11550, 16500, 18600, 18300, 15996, 16470, 105, 105, 0.41, 30, 10), 'M', 'B', 1390, 1100, 16.3),
            ["AT75"] = new(new AircraftTypeProfile("AT75", "ATR 72-500", "Generic", "EU", AircraftRole.PassengerAirliner, 27.1, 27.2, 70, 12950, 20000, 22500, 22350, 19350, 20115, 110, 110, 0.41, 30, 10), 'M', 'B', 1460, 1150, 19.6),
            ["AT76"] = new(new AircraftTypeProfile("AT76", "ATR 72-600", "Generic", "EU", AircraftRole.PassengerAirliner, 27.1, 27.2, 72, 13310, 20800, 23000, 22350, 19780, 20115, 110, 110, 0.41, 30, 10), 'M', 'B', 1460, 1150, 19.6),
            ["B712"] = new(new AircraftTypeProfile("B712", "Boeing 717-200", "Generic", "US", AircraftRole.PassengerAirliner, 28.5, 37.8, 117, 31400, 44900, 54900, 47600, 47214, 42840, 138, 130, 0.77, 32, 10), 'M', 'C', 1852, 1350, 27.2),
            ["B732"] = new(new AircraftTypeProfile("B732", "Boeing 737-200", "Generic", "US", AircraftRole.PassengerAirliner, 28.4, 30.5, 115, 27700, 40800, 58500, 46700, 50310, 42030, 135, 128, 0.74, 32, 10), 'M', 'C', 1810, 1330, 22.0),
            ["B733"] = new(new AircraftTypeProfile("B733", "Boeing 737-300", "Generic", "US", AircraftRole.PassengerAirliner, 28.9, 33.4, 140, 32900, 48300, 63276, 51710, 54417, 46539, 140, 132, 0.74, 36, 10), 'M', 'C', 1880, 1370, 24.0),
            ["B734"] = new(new AircraftTypeProfile("B734", "Boeing 737-400", "Generic", "US", AircraftRole.PassengerAirliner, 28.9, 36.4, 168, 34300, 51256, 68040, 54885, 58514, 49396, 143, 135, 0.74, 36, 10), 'M', 'C', 1922, 1400, 26.2),
            ["B734F"] = new(new AircraftTypeProfile("B734F", "Boeing 737-400F", "Generic", "US", AircraftRole.CargoAirliner, 28.9, 36.4, 0, 34300, 51256, 68040, 54885, 58514, 49396, 143, 135, 0.74, 36, 10), 'M', 'C', 1922, 1400, 26.2),
            ["B735"] = new(new AircraftTypeProfile("B735", "Boeing 737-500", "Generic", "US", AircraftRole.PassengerAirliner, 28.9, 31.0, 122, 31800, 46720, 60554, 49895, 52076, 44906, 138, 130, 0.74, 36, 10), 'M', 'C', 1852, 1350, 22.3),
            ["B736"] = new(new AircraftTypeProfile("B736", "Boeing 737-600", "Generic", "US", AircraftRole.PassengerAirliner, 34.3, 31.2, 132, 36400, 49895, 66000, 54657, 56760, 49191, 140, 132, 0.78, 36, 10), 'M', 'C', 1880, 1370, 22.5),
            ["B737"] = new(new AircraftTypeProfile("B737", "Boeing 737-700", "Generic", "US", AircraftRole.PassengerAirliner, 34.3, 33.6, 149, 38100, 55338, 70080, 58059, 60269, 52253, 142, 133, 0.78, 36, 10), 'M', 'C', 1908, 1380, 24.2),
            ["B738"] = new(new AircraftTypeProfile("B738", "Boeing 737-800", "Generic", "US", AircraftRole.PassengerAirliner, 35.8, 39.5, 189, 41400, 61688, 79016, 65317, 67954, 58785, 147, 140, 0.785, 36, 10, WingAreaSquareMeters: 125.0), 'M', 'C', 1978, 1450, 28.4),
            ["B739"] = new(new AircraftTypeProfile("B739", "Boeing 737-900ER", "Generic", "US", AircraftRole.PassengerAirliner, 35.8, 42.1, 215, 44676, 67721, 85139, 71350, 73220, 64215, 150, 143, 0.785, 36, 10), 'M', 'D', 2031, 1482, 30.3),
            ["B38M"] = new(new AircraftTypeProfile("B38M", "Boeing 737 MAX 8", "Generic", "US", AircraftRole.PassengerAirliner, 35.9, 39.5, 189, 45070, 65952, 82191, 69308, 70684, 62377, 148, 140, 0.79, 36, 10), 'M', 'C', 1997, 1450, 28.4),
            ["B39M"] = new(new AircraftTypeProfile("B39M", "Boeing 737 MAX 9", "Generic", "US", AircraftRole.PassengerAirliner, 35.9, 42.2, 220, 45700, 71576, 88314, 74389, 75950, 66950, 152, 144, 0.79, 36, 10), 'M', 'D', 2066, 1496, 30.4),
            ["B744"] = new(new AircraftTypeProfile("B744", "Boeing 747-400", "Generic", "US", AircraftRole.PassengerAirliner, 64.4, 70.7, 416, 183500, 246000, 412775, 295742, 354986, 266168, 165, 152, 0.85, 40, 10), 'H', 'D', 2970, 1892, 50.9),
            ["B744F"] = new(new AircraftTypeProfile("B744F", "Boeing 747-400F", "Generic", "US", AircraftRole.CargoAirliner, 64.4, 70.7, 0, 164400, 276691, 412775, 302092, 354986, 271883, 165, 152, 0.85, 40, 10), 'H', 'D', 2970, 1902, 50.9),
            ["B748"] = new(new AircraftTypeProfile("B748", "Boeing 747-8", "Generic", "US", AircraftRole.PassengerAirliner, 68.4, 76.3, 467, 220128, 295289, 447696, 312072, 385019, 280865, 168, 152, 0.855, 40, 10), 'H', 'D', 3089, 1916, 54.9),
            ["B748F"] = new(new AircraftTypeProfile("B748F", "Boeing 747-8F", "Generic", "US", AircraftRole.CargoAirliner, 68.4, 76.3, 0, 197131, 309557, 447696, 346091, 385019, 311482, 168, 152, 0.855, 40, 10), 'H', 'D', 3089, 1964, 54.9),
            ["B752"] = new(new AircraftTypeProfile("B752", "Boeing 757-200", "Generic", "US", AircraftRole.PassengerAirliner, 38.1, 47.3, 200, 57990, 83461, 115680, 89811, 99485, 80830, 150, 138, 0.8, 36, 10), 'M', 'C', 2099, 1458, 34.1),
            ["B753"] = new(new AircraftTypeProfile("B753", "Boeing 757-300", "Generic", "US", AircraftRole.PassengerAirliner, 38.1, 54.5, 243, 64184, 95195, 123600, 101604, 106296, 91444, 155, 142, 0.8, 36, 10), 'M', 'D', 2187, 1515, 39.2),
            ["B762"] = new(new AircraftTypeProfile("B762", "Boeing 767-200ER", "Generic", "US", AircraftRole.PassengerAirliner, 47.6, 48.5, 216, 83200, 126098, 179170, 136078, 154086, 122470, 155, 140, 0.8, 38, 10), 'H', 'C', 2310, 1544, 34.9),
            ["B763"] = new(new AircraftTypeProfile("B763", "Boeing 767-300ER", "Generic", "US", AircraftRole.PassengerAirliner, 47.6, 54.9, 269, 90400, 133810, 186880, 145150, 160717, 130635, 158, 142, 0.8, 38, 10), 'H', 'D', 2370, 1577, 39.5),
            ["B763F"] = new(new AircraftTypeProfile("B763F", "Boeing 767-300F", "Generic", "US", AircraftRole.CargoAirliner, 47.6, 54.9, 0, 87400, 140160, 186880, 147417, 160717, 132675, 158, 142, 0.8, 38, 10), 'H', 'D', 2370, 1581, 39.5),
            ["B764"] = new(new AircraftTypeProfile("B764", "Boeing 767-400ER", "Generic", "US", AircraftRole.PassengerAirliner, 51.9, 61.4, 304, 103100, 149685, 204117, 158757, 175541, 142881, 160, 144, 0.8, 38, 10), 'H', 'D', 2436, 1617, 44.2),
            ["B772"] = new(new AircraftTypeProfile("B772", "Boeing 777-200ER", "Generic", "US", AircraftRole.PassengerAirliner, 60.9, 63.7, 314, 143800, 195045, 297557, 213188, 255899, 191869, 160, 145, 0.84, 40, 10), 'H', 'D', 2643, 1705, 45.9),
            ["B77L"] = new(new AircraftTypeProfile("B77L", "Boeing 777-200LR", "Generic", "US", AircraftRole.PassengerAirliner, 64.8, 63.7, 314, 145150, 209106, 347452, 223168, 298809, 200851, 165, 148, 0.84, 40, 10), 'H', 'D', 2824, 1749, 45.9),
            ["B773"] = new(new AircraftTypeProfile("B773", "Boeing 777-300", "Generic", "US", AircraftRole.PassengerAirliner, 60.9, 73.9, 396, 160100, 224528, 299370, 237683, 257458, 213915, 163, 148, 0.84, 40, 10), 'H', 'D', 2689, 1770, 53.2),
            ["B77W"] = new(new AircraftTypeProfile("B77W", "Boeing 777-300ER", "Generic", "US", AircraftRole.PassengerAirliner, 64.8, 73.9, 396, 167800, 237683, 351534, 251290, 302319, 226161, 165, 149, 0.84, 40, 10), 'H', 'D', 2833, 1799, 53.2),
            ["B77F"] = new(new AircraftTypeProfile("B77F", "Boeing 777F", "Generic", "US", AircraftRole.CargoAirliner, 64.8, 63.7, 0, 144400, 248115, 347452, 260815, 298809, 234734, 165, 148, 0.84, 40, 10), 'H', 'D', 2824, 1803, 45.9),
            ["B788"] = new(new AircraftTypeProfile("B788", "Boeing 787-8", "Generic", "US", AircraftRole.PassengerAirliner, 60.1, 56.7, 242, 119950, 161025, 227930, 172365, 196020, 155128, 155, 140, 0.85, 40, 10), 'H', 'C', 2419, 1596, 40.8),
            ["B789"] = new(new AircraftTypeProfile("B789", "Boeing 787-9", "Generic", "US", AircraftRole.PassengerAirliner, 60.1, 62.8, 296, 128850, 181437, 254011, 192777, 218449, 173499, 158, 142, 0.85, 40, 10), 'H', 'D', 2519, 1645, 45.2),
            ["B78X"] = new(new AircraftTypeProfile("B78X", "Boeing 787-10", "Generic", "US", AircraftRole.PassengerAirliner, 60.1, 68.3, 336, 135500, 192777, 254011, 201849, 218449, 181664, 160, 144, 0.85, 40, 10), 'H', 'D', 2547, 1678, 49.2),
            ["CRJ2"] = new(new AircraftTypeProfile("CRJ2", "Bombardier CRJ200", "Generic", "CA", AircraftRole.PassengerAirliner, 21.2, 26.8, 50, 13800, 19958, 24041, 21319, 20675, 19187, 135, 128, 0.74, 30, 10), 'M', 'C', 1810, 1330, 19.3),
            ["CRJ7"] = new(new AircraftTypeProfile("CRJ7", "Bombardier CRJ700", "Generic", "CA", AircraftRole.PassengerAirliner, 23.2, 32.5, 70, 19700, 27215, 34019, 30500, 29256, 27450, 140, 132, 0.78, 32, 10), 'M', 'C', 1880, 1370, 23.4),
            ["CRJ9"] = new(new AircraftTypeProfile("CRJ9", "Bombardier CRJ900", "Generic", "CA", AircraftRole.PassengerAirliner, 24.9, 36.2, 90, 21500, 31751, 38329, 34019, 32963, 30617, 143, 135, 0.78, 32, 10), 'M', 'C', 1922, 1400, 26.1),
            ["CRJX"] = new(new AircraftTypeProfile("CRJX", "Bombardier CRJ1000", "Generic", "CA", AircraftRole.PassengerAirliner, 26.0, 39.1, 104, 23100, 34369, 41640, 36741, 35810, 33067, 145, 137, 0.78, 32, 10), 'M', 'C', 1950, 1420, 28.2),
            ["DH8C"] = new(new AircraftTypeProfile("DH8C", "De Havilland Dash 8-Q300", "Generic", "CA", AircraftRole.PassengerAirliner, 27.4, 25.7, 56, 11800, 17690, 19505, 19051, 16774, 17146, 105, 105, 0.42, 30, 10), 'M', 'B', 1390, 1100, 18.5),
            ["DH8D"] = new(new AircraftTypeProfile("DH8D", "De Havilland Dash 8-Q400", "Generic", "CA", AircraftRole.PassengerAirliner, 28.4, 32.8, 82, 17400, 25945, 29257, 28009, 25161, 25208, 115, 112, 0.45, 32, 10), 'M', 'B', 1530, 1170, 23.6),
            ["DHC6"] = new(new AircraftTypeProfile("DHC6", "De Havilland DHC-6 Twin Otter", "Generic", "CA", AircraftRole.PassengerAirliner, 19.8, 15.8, 19, 3370, 5110, 5670, 5579, 4876, 5021, 75, 75, 0.27, 25, 10), 'L', 'A', 970, 800, 11.4),
            ["E170"] = new(new AircraftTypeProfile("E170", "Embraer E170", "Generic", "BR", AircraftRole.PassengerAirliner, 26.0, 29.9, 72, 21140, 31600, 38600, 34000, 33196, 30600, 135, 128, 0.78, 32, 10), 'M', 'C', 1810, 1330, 21.5),
            ["E75L"] = new(new AircraftTypeProfile("E75L", "Embraer E175", "Generic", "BR", AircraftRole.PassengerAirliner, 26.0, 31.7, 88, 21810, 34000, 40370, 34100, 34718, 30690, 137, 130, 0.78, 32, 10), 'M', 'C', 1838, 1350, 22.8),
            ["E190"] = new(new AircraftTypeProfile("E190", "Embraer E190", "Generic", "BR", AircraftRole.PassengerAirliner, 28.7, 36.2, 114, 27800, 40800, 51800, 44000, 44548, 39600, 138, 130, 0.78, 32, 10, WingAreaSquareMeters: 92.5), 'M', 'C', 1852, 1350, 26.1),
            ["E195"] = new(new AircraftTypeProfile("E195", "Embraer E195", "Generic", "BR", AircraftRole.PassengerAirliner, 28.7, 38.7, 132, 28970, 42500, 52290, 45000, 44969, 40500, 140, 132, 0.78, 32, 10), 'M', 'C', 1880, 1370, 27.9),
            ["E290"] = new(new AircraftTypeProfile("E290", "Embraer E190-E2", "Generic", "BR", AircraftRole.PassengerAirliner, 33.7, 36.2, 114, 26100, 40800, 56400, 44000, 48504, 39600, 138, 130, 0.78, 32, 10), 'M', 'C', 1852, 1350, 26.1),
            ["E295"] = new(new AircraftTypeProfile("E295", "Embraer E195-E2", "Generic", "BR", AircraftRole.PassengerAirliner, 35.1, 41.5, 146, 27200, 45000, 62500, 48000, 53750, 43200, 142, 134, 0.78, 32, 10), 'M', 'C', 1908, 1390, 29.9),
            ["MD11F"] = new(new AircraftTypeProfile("MD11F", "McDonnell Douglas MD-11F", "Generic", "US", AircraftRole.CargoAirliner, 51.8, 61.2, 0, 116450, 213188, 285988, 213188, 245950, 191869, 168, 152, 0.83, 38, 10), 'H', 'D', 2730, 1775, 44.1),
            ["MD82"] = new(new AircraftTypeProfile("MD82", "McDonnell Douglas MD-82", "Generic", "US", AircraftRole.PassengerAirliner, 32.9, 45.1, 155, 36380, 53524, 67812, 58967, 58318, 53070, 145, 137, 0.76, 34, 10), 'M', 'C', 1950, 1420, 32.5),
            ["MD83"] = new(new AircraftTypeProfile("MD83", "McDonnell Douglas MD-83", "Generic", "US", AircraftRole.PassengerAirliner, 32.9, 45.1, 155, 36560, 54431, 72575, 63276, 62414, 56948, 147, 139, 0.76, 34, 10), 'M', 'C', 1978, 1440, 32.5),
            ["MD88"] = new(new AircraftTypeProfile("MD88", "McDonnell Douglas MD-88", "Generic", "US", AircraftRole.PassengerAirliner, 32.9, 45.1, 155, 35300, 53524, 67812, 58967, 58318, 53070, 145, 137, 0.76, 34, 10), 'M', 'C', 1950, 1420, 32.5),
            ["SF34"] = new(new AircraftTypeProfile("SF34", "Saab 340B", "Generic", "SE", AircraftRole.PassengerAirliner, 21.4, 19.7, 36, 8140, 12020, 13155, 12927, 11313, 11634, 105, 105, 0.42, 28, 10), 'M', 'B', 1390, 1100, 14.2),
            ["SU95"] = new(new AircraftTypeProfile("SU95", "Sukhoi Superjet 100", "Generic", "RU", AircraftRole.PassengerAirliner, 27.8, 29.9, 98, 24250, 40000, 49450, 41000, 42527, 36900, 135, 128, 0.78, 30, 10), 'M', 'C', 1810, 1330, 21.5),
            ["F100"] = new(new AircraftTypeProfile("F100", "Fokker 100", "Generic", "NL", AircraftRole.PassengerAirliner, 28.1, 35.5, 107, 24380, 39915, 45810, 39915, 39397, 35924, 138, 130, 0.75, 32, 10), 'M', 'C', 1852, 1350, 25.6),
            ["RJ1H"] = new(new AircraftTypeProfile("RJ1H", "Avro RJ100", "Generic", "GB", AircraftRole.PassengerAirliner, 26.3, 31.0, 112, 24600, 37000, 44225, 40142, 38034, 36128, 130, 122, 0.7, 30, 10), 'M', 'C', 1740, 1270, 22.3),
        };

    /// Test 199: resolve a scanned/FSLTL code to a catalog
    /// entry. Cargo variants keep their real code in the
    /// instance (B77LF, B738F, A332F...) but their distances
    /// live under the base/freighter entry: B77LF -> B77F
    /// (not B77L: stripping the cargo F alone lands on the
    /// 200LR), any other trailing-F variant -> its base when
    /// that base exists. Null = genuinely unknown type.
    public static AircraftEngineProfile? TryResolve(string icaoType)
    {
        var code = icaoType.ToUpperInvariant();
        if (All.TryGetValue(code, out var p)) return p;
        if (code == "B77LF") return All["B77F"];
        if (code.EndsWith("F") &&
            All.TryGetValue(code[..^1], out var baseProfile))
            return baseProfile;
        return null;
    }

    public static AircraftEngineProfile GetOrDefault(string icaoType) =>
        TryResolve(icaoType) ?? All["A20N"];

    /// Test 199: engine profile for a concrete type profile.
    /// Known/alias types get their catalog entry; unknown
    /// types (ExtraTypes GA/biz: C172, C525, GLEX...) get
    /// distances interpolated by MTOW between catalog anchors
    /// instead of silently inheriting the A20N's 1,950 m
    /// (a C172 was asked for ~2,305 m with planning margin).
    /// Wake by ICAO MTOW bands, approach category from the
    /// type itself, turn radius from length like the catalog.
    public static AircraftEngineProfile ForType(
        AircraftTypeProfile type)
    {
        if (TryResolve(type.IcaoType) is { } known) return known;
        var mtow = Math.Max(300.0, type.MaxTakeoffWeightKg);
        // (MTOW kg, takeoff m, landing m) anchors from catalog
        // types: C172-class, DHC6, AT76, A20N, B763, B77W, A388.
        (double Mtow, double To, double Ldg)[] anchors =
        {
            (1157, 550, 500), (5670, 970, 800),
            (23000, 1460, 1150), (79000, 1950, 1430),
            (186880, 2370, 1577), (351534, 2833, 1799),
            (575000, 3190, 1963),
        };
        double Interpolate(Func<(double Mtow, double To, double Ldg),
            double> pick)
        {
            if (mtow <= anchors[0].Mtow) return pick(anchors[0]);
            for (var i = 1; i < anchors.Length; i++)
            {
                if (mtow > anchors[i].Mtow) continue;
                var (m0, m1) = (anchors[i - 1].Mtow, anchors[i].Mtow);
                var f = (Math.Log(mtow) - Math.Log(m0)) /
                        (Math.Log(m1) - Math.Log(m0));
                return pick(anchors[i - 1]) +
                    f * (pick(anchors[i]) - pick(anchors[i - 1]));
            }
            return pick(anchors[^1]);
        }
        var wake = mtow >= 136000 ? 'H' : mtow >= 7000 ? 'M' : 'L';
        return new AircraftEngineProfile(
            type, wake, type.ApproachCategory,
            Interpolate(a => a.To), Interpolate(a => a.Ldg),
            Math.Clamp(0.72 * type.LengthMeters, 6.0, 55.0));
    }
}
