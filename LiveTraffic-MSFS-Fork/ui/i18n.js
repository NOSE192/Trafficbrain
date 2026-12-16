'use strict';
// UI language. The Russian text is the key; EN maps it to English. The server writes config ui.lang
// (ru / en / auto) into <html data-lang>, "auto" follows the browser language.
// t('Стоянка {0} освобождена', label) - {0}, {1}... are filled from the arguments.

const EN = {
  // header / search
  'Найти рейс, самолёт или регистрацию': 'Find a flight, aircraft or registration',
  'Данные': 'Data',
  'в симуляторе': 'in the sim',
  'в радиусе': 'in range',
  '{0} из {1}': '{0} of {1}',
  '+{0} в буфере': '+{0} buffering',
  'Приоритет: {0}': 'Priority: {0}',
  ' · проверка без MSFS': ' · dry run without MSFS',
  'Без MSFS': 'No MSFS',
  'Ожидание MSFS': 'Waiting for MSFS',
  'Программа не отвечает': 'Program not responding',
  'Ничего не найдено': 'Nothing found',

  // flight card
  'Закрыть': 'Close',
  'Данные полёта': 'Flight data',
  'Самолёт': 'Aircraft',
  'Аэропорт': 'Airport',
  'Следить': 'Follow',
  'Слежу': 'Following',
  'Метка': 'Mark',
  'На карте': 'Show on map',
  'Управление самолётом': 'Aircraft control',
  'Убрать из симулятора, но оставить на карте. Вернуть — этой же кнопкой': 'Remove from the sim but keep on the map. Press again to bring it back',
  'Скрыть': 'Hide',
  'Показать': 'Show',
  'Удалить из симулятора и больше не показывать в этой сессии': 'Remove from the sim and do not show again this session',
  'Удалить': 'Delete',
  'Тип неизвестен': 'Unknown type',
  'подбор модели — только с MSFS': 'model matching needs MSFS',
  'не создан в симуляторе': 'not created in the sim',
  'Скрыт': 'Hidden',
  'В радиусе': 'In range',
  'В симуляторе': 'In the sim',
  'Только данные': 'Data only',
  'Взлёт': 'Take-off',
  'Посадка': 'Landing',
  'Принуд. посадка': 'Forced landing',
  '{0} · ВПП {1}': '{0} · RWY {1}',
  'Аэропорт {0} · приоритет': 'Airport {0} · priority',
  '{0} NM от вас': '{0} NM from you',
  'Высота': 'Altitude',
  'на земле': 'on ground',
  'Над землёй': 'Above ground',
  'Скорость': 'Speed',
  'км/ч': 'km/h',
  'Верт. скорость': 'Vert. speed',
  'Курс': 'Heading',
  'Возраст данных': 'Data age',
  '{0} с': '{0} s',
  'Очередь': 'Queue',
  'ждёт': 'waiting',
  'отставание от реального': 'behind real time',
  'Тип': 'Type',
  'Регистрация': 'Registration',
  'Код ICAO 24': 'ICAO 24 code',
  'Расстояние': 'Distance',
  'Модель в MSFS': 'Model in MSFS',
  'подбор: {0}': 'match: {0}',
  'ВПП {0}': 'RWY {0}',
  'по высоте': 'by height',
  'у торца ВПП': 'at the threshold',
  ', руление с полосы и остановка': ', taxi off the runway and stop',
  ', остановка на полосе (нет схемы рулёжек)': ', stop on the runway (no taxiway layout)',
  'Принудительная посадка': 'Forced landing',
  'ВПП {0} · сработала {1}{2}': 'RWY {0} · triggered {1}{2}',
  'Рулёжки {0}': 'Taxiways {0}',
  'отклонение от осевой {0} м · маршрут {1} м': 'centreline offset {0} m · route {1} m',
  ' · на стоянке': ' · at stand',
  'Нет данных': 'No data',
  'за вами': 'behind you',
  'полоса {0}: {1}': 'runway {0}: {1}',
  'вы на заходе': 'you are on final',
  'вы на полосе': 'you are on the runway',
  'за {0}': 'behind {0}',

  // phases
  'На стоянке': 'Parked',
  'Руление': 'Taxi',
  'Выталкивание': 'Pushback',
  'Разбег': 'Take-off roll',
  'Отрыв': 'Lift-off',
  'Набор высоты': 'Climb',
  'Эшелон': 'Cruise',
  'Снижение': 'Descent',
  'Пробег': 'Roll-out',
  'Заход': 'Approach',
  'Вылет': 'Departure',
  'Остановлен': 'Stopped',

  // traffic control
  'скрыт': 'hidden',
  'снова показывается': 'shown again',
  'удалён': 'deleted',
  'восстановлен': 'restored',
  'Не удалось: {0}': 'Failed: {0}',
  'Удалить {0} из симулятора? Его данные будут игнорироваться до перезапуска программы (вернуть можно в списке «Трафик»).':
    'Delete {0} from the sim? Its data will be ignored until the program restarts (it can be restored in the Traffic list).',
  'Позиция вашего самолёта неизвестна': 'Your aircraft position is unknown',
  'В симуляторе нет самолётов трафика': 'No traffic aircraft in the sim',
  ', нет данных': ', no data',
  'Вернуть': 'Restore',

  // parking
  'Перрон GA': 'GA ramp',
  'Перрон GA (малый)': 'GA ramp (small)',
  'Перрон GA (средний)': 'GA ramp (medium)',
  'Перрон GA (большой)': 'GA ramp (large)',
  'Грузовой перрон': 'Cargo ramp',
  'Военный грузовой': 'Military cargo',
  'Военный': 'Military',
  'Гейт (малый)': 'Gate (small)',
  'Гейт (средний)': 'Gate (medium)',
  'Гейт (тяжёлый)': 'Gate (heavy)',
  'Причал': 'Dock',
  'Заправка': 'Fuel',
  'Техника': 'Vehicles',
  'Гейт': 'Gate',
  'свободна': 'free',
  'припаркованный самолёт': 'parked aircraft',
  'живой самолёт': 'live aircraft',
  'ваш самолёт': 'your aircraft',
  'освобождена вами': 'released by you',
  'Стоянка': 'Stand',
  ' · радиус {0} м': ' · radius {0} m',
  'Сейчас:': 'Now:',
  'Вернуть стоянку трафику': 'Give the stand back to traffic',
  'Освободить стоянку': 'Release the stand',
  'Стоянка {0} освобождена': 'Stand {0} released',
  'Стоянка {0} снова доступна': 'Stand {0} available again',
  'Стоянка {0} ({1}) освобождена': 'Stand {0} ({1}) released',
  '(припаркован)': '(parked)',
  'Нет освобождённых стоянок. Освободить можно кликом по стоянке на карте или кнопкой «Моя стоянка».':
    'No released stands. Release one by clicking a stand on the map or with the "My stand" button.',
  'нужен MSFS': 'MSFS is needed',
  'нет схемы аэропорта': 'no airport layout',
  'рядом нет стоянки (80 м)': 'no stand nearby (80 m)',
  'Моя стоянка: {0}': 'My stand: {0}',
  'На земле в аэропорту приоритета': 'On the ground at the priority airport',
  'Заход или вылет в аэропорту приоритета': 'Arriving at or departing the priority airport',

  // drawer / list
  'Трафик': 'Traffic',
  'Настройки': 'Settings',
  'Журнал': 'Log',
  'Скрытые и удалённые': 'Hidden and deleted',
  'Рейс': 'Flight',
  'Фаза': 'Phase',
  'Скор.': 'Speed',
  'Сохранить': 'Save',

  // map / toolbar
  'Приблизить': 'Zoom in',
  'Отдалить': 'Zoom out',
  'К моему самолёту': 'To my aircraft',
  'Карта': 'Map',
  'Тёмная': 'Dark',
  'Светлая': 'Light',
  'Аэропорты': 'Airports',
  'Позывные': 'Callsigns',
  'Выбрать ближайший к вам самолёт в симуляторе (чтобы скрыть или удалить его)': 'Select the traffic aircraft closest to you (to hide or delete it)',
  'Ближайший': 'Nearest',
  'Убрать трафик со стоянки, где стоит мой самолёт': 'Clear traffic from the stand my aircraft is on',
  'Моя стоянка': 'My stand',
  'Пауза': 'Pause',
  'Продолжить': 'Resume',
  'Удалить все': 'Remove all',
  'Логи': 'Logs',
  'Удалить из симулятора все созданные самолёты? Они появятся снова, если не включена пауза.':
    'Remove all created aircraft from the sim? They will come back unless paused.',

  // mark dialog
  'Метка в лог': 'Mark in the log',
  'Коротко опишите, что увидели — это попадёт в лог вместе со снимком всех самолётов.':
    'Briefly describe what you saw. It goes into the log together with a snapshot of all aircraft.',
  'Например: DLH4AB прыгнул на рулении': 'E.g. DLH4AB jumped while taxiing',
  'Отмена': 'Cancel',
  'Сохранить метку': 'Save mark',
  'Метка #{0} сохранена': 'Mark #{0} saved',

  // buffering
  'Загрузка данных ADS-B…': 'Loading ADS-B data…',
  'Ждём первый ответ от источников': 'Waiting for the first response from the sources',
  'Источники ADS-B не отвечают': 'ADS-B sources are not responding',
  'Рядом нет самолётов': 'No aircraft nearby',
  'Источники отвечают, но в радиусе {0} nm никого нет: здесь нет покрытия ADS-B (океан, малонаселённые районы)':
    'The sources respond, but there is nobody within {0} nm: no ADS-B coverage here (ocean, remote areas)',
  '{0}: не отвечает ({1}) · выключен на {2} мин': '{0}: not responding ({1}) · switched off for {2} min',
  '{0}: {1} · повтор через {2} с': '{0}: {1} · retry in {2} s',
  '{0}: ждём ответ': '{0}: waiting for a response',
  '{0}: {1} самолётов': '{0}: {1} aircraft',
  'выкл': 'off',
  'Буферизация · {0} с': 'Buffering · {0} s',
  '{0} {1} с задержкой {2} с — так движение получается плавным': '{0} {1} with a {2} s delay, so the motion is smooth',
  'самолёт появится': 'aircraft will appear',
  'самолёта появятся': 'aircraft will appear',
  'самолётов появятся': 'aircraft will appear',

  // settings
  'Язык': 'Language',
  'Авто (как в браузере)': 'Auto (browser language)',
  'Освобождённые стоянки': 'Released stands',
  'после перезапуска': 'after restart',
  'Изменений нет': 'No changes',
  'Сохранено. Часть настроек — после перезапуска.': 'Saved. Some settings apply after a restart.',
  'Сохранено и применено': 'Saved and applied',
  'с': 's',
  'м': 'm',
  'Показ': 'Display',
  'Радиус показа': 'Display radius',
  'Максимум самолётов': 'Maximum aircraft',
  'Задержка показа': 'Display delay',
  'Больше — плавнее и меньше «додумывания» на земле; меньше — ближе к реальному времени.':
    'Higher is smoother with less guessing on the ground; lower is closer to real time.',
  'Привязка к рулёжкам': 'Taxiway snapping',
  'живые данные': 'live data',
  'строго по осевой': 'strictly on centreline',
  'Маршрут всегда идёт по схеме рулёжек из MSFS; ползунок задаёт, насколько самолёт прижимается к осевой.':
    'The route always follows the MSFS taxiway layout; the slider sets how tightly the aircraft hugs the centreline.',
  'Трафик видит мой самолёт и друг друга на земле': 'Traffic sees my aircraft and each other on the ground',
  'Самолёты на земле не проезжают сквозь вас и другой трафик: тормозят и ждут позади (очередь на вылет). Реальная траектория не меняется — самолёт просто воспроизводится позже; отставание потом нагоняется там, где это не видно.':
    'Aircraft on the ground do not drive through you or other traffic: they brake and wait behind (departure queue). The real track is unchanged, the aircraft is just replayed later; the delay is made up later where it is not visible.',
  'Дистанция в очереди': 'Queue spacing',
  '× длины ВС': '× aircraft length',
  'От хвоста впереди стоящего до носа — в длинах своего самолёта (не меньше 8 м).':
    'From the tail of the aircraft ahead to the nose, in own aircraft lengths (at least 8 m).',
  'Нагон отставания на рулении': 'Catch-up while taxiing',
  'Насколько быстрее реального рулит самолёт, пока не наверстает время, потерянное в очереди. Пока он стоит, время нагоняется быстрее само.':
    'How much faster than real the aircraft taxis until it makes up the time lost in the queue. While it stands still, time is made up faster on its own.',
  'Взлёт и посадка по полосе': 'Runway take-off and landing',
  'Разбег, подъём носа, касание в зоне приземления, пробег.': 'Take-off roll, rotation, touchdown in the touchdown zone, roll-out.',
  'Если данные обрываются на заходе, самолёт всё равно садится: глиссада, касание, пробег, руление с полосы и остановка.':
    'If data stops on approach, the aircraft still lands: glide path, touchdown, roll-out, taxi off the runway and stop.',
  'Высота срабатывания': 'Trigger height',
  'Над полосой, на прямой к ВПП.': 'Above the runway, on a straight-in to the runway.',
  'Или расстояние до торца ВПП': 'Or distance to the threshold',
  'Стоять после остановки': 'Stand still after stopping',
  'Потом самолёт удаляется, если по нему не пришли новые данные.': 'Then the aircraft is removed unless new data has arrived.',
  'Приоритет аэропорта, где я нахожусь': 'Prioritise the airport I am at',
  'Сначала создаются самолёты на земле этого аэропорта, затем заходящие и вылетающие (до 12 NM, ниже 5000 ft), потом остальные.':
    'Aircraft on the ground at this airport are created first, then arrivals and departures (within 12 NM, below 5000 ft), then the rest.',
  'Припаркованные самолёты': 'Parked aircraft',
  'Заполнять стоянки аэропорта приоритета и назначения': 'Fill stands at the priority and destination airports',
  'Заполнять аэропорт назначения заранее, NM': 'Fill the destination airport in advance, NM',
  'На снижении стоянки аэропорта впереди по курсу заполняются с этого расстояния, чтобы к посадке самолёты уже стояли. Не дальше радиуса показа трафика.':
    'While descending, the stands of the airport ahead are filled from this distance, so the aircraft are already there when you land. Not beyond the traffic display radius.',
  'Аэропорт назначения (ICAO, необязательно)': 'Destination airport (ICAO, optional)',
  'Если указан, в полёте заполняется именно он, как только окажется в радиусе. Пусто - определяется автоматически по курсу и снижению.':
    'If set, this airport is filled in flight as soon as it is in range. Empty: detected automatically from heading and descent.',
  'Статичные самолёты на свободных стоянках. Нужна схема аэропорта из MSFS. Живой трафик всегда главнее.':
    'Static aircraft on free stands. Needs the airport layout from MSFS. Live traffic always takes precedence.',
  'Заполненность стоянок': 'Stand occupancy',
  'пусто': 'empty',
  'все стоянки': 'all stands',
  'Максимум припаркованных': 'Maximum parked',
  'Лёгкие самолёты на перронах GA': 'Light aircraft on GA ramps',
  'Грузовые на грузовых перронах': 'Freighters on cargo ramps',
  'Развернуть припаркованные на 180°': 'Turn parked aircraft by 180°',
  'Если в каком-то сценарии они стоят хвостом к терминалу.': 'If in some scenery they stand tail-in to the terminal.',
  'Файл статистики авиакомпаний и типов (необязательно)': 'Airline and type statistics file (optional)',
  'JSON: {"ICAO": [{"airline": "DAL", "model": "B763", "pie": 0.05}, ...]}. Читается с диска, не копируется. Без файла статистика копится из живого трафика.':
    'JSON: {"ICAO": [{"airline": "DAL", "model": "B763", "pie": 0.05}, ...]}. Read from disk, not copied. Without a file, statistics are collected from live traffic.',
  'Источники данных': 'Data sources',
  'Интервал adsb.fi': 'adsb.fi interval',
  'Интервал adsb.lol': 'adsb.lol interval',
  'Самолёты в симуляторе': 'Aircraft in the sim',
  'Разрешить белые (пустые) ливреи': 'Allow white (blank) liveries',
  'Выключено: только ливреи авиакомпаний с текстурами. Лёгкие самолёты FSLTL есть только белыми — они тогда не появляются. Уже созданные самолёты не меняются.':
    'Off: only textured airline liveries. FSLTL light aircraft exist only in white, so they will not appear. Aircraft already created are not changed.',
  'Запускать двигатели': 'Start engines',
  'Шасси, закрылки и огни': 'Gear, flaps and lights',
  'Не показывать позывные': 'Hide callsigns',
  'Опознавательный номер (TCAS, метки)': 'Identification (TCAS, labels)',
  'Позывной рейса авиакомпании': 'Airline flight callsign',
  'Регистрация': 'Registration',
  'Позывной: рейсы авиакомпаний показываются как BAW247, остальные — по регистрации. На ливреях с нарисованной регистрацией тогда тоже будет позывной. Применяется сразу.':
    'Callsign: airline flights show as BAW247, all others by registration. Liveries with a painted-on registration then show the callsign too. Applies immediately.',
  'Через запятую — например, свой рейс при полёте в онлайне.': 'Comma-separated, e.g. your own flight when flying online.',
  'Наземные машины с ADS-B': 'Ground vehicles with ADS-B',
  'Показывать машинами': 'Show as vehicles',
  'Не показывать': 'Do not show',
  'Как самолёты (старое поведение)': 'As aircraft (old behaviour)',
  'Машины аэропорта (follow-me, пожарные, тягачи) узнаются по категории ADS-B или типу GND. Вышки и препятствия не показываются никогда.':
    'Airport vehicles (follow-me, fire trucks, tugs) are recognised by the ADS-B category or the type GND. Towers and obstacles are never shown.',
  'Машины не дальше': 'Vehicles within',
  'Коррекция': 'Correction',
  'Поправка высоты на земле': 'Ground height offset',
  'Если самолёты на земле висят (минус) или проваливаются (плюс).': 'If aircraft on the ground float (minus) or sink (plus).',
  'Знак тангажа': 'Pitch sign',
  'Знак крена': 'Bank sign',
  '-1 (обычно)': '-1 (usual)',
  'Диагностика': 'Diagnostics',
  'Подробный вывод в консоль': 'Verbose console output',
  'Запускать вместе с симулятором': 'Start with the simulator',
  'Программа добавляется в EXE.xml симулятора: MSFS сам запускает её при старте. Применяется сразу.': 'The program is added to the simulator’s EXE.xml, so MSFS starts it when it starts. Applies at once.',
  'MSFS не найден (нет UserCfg.opt ни в одной из папок Steam / MS Store).': 'MSFS not found (no UserCfg.opt in any of the Steam / MS Store folders).',
  'Не найден LiveTraffic MSFS.exe в папке программы.': 'LiveTraffic MSFS.exe not found in the program folder.',
  'указан другой экземпляр программы: {0}': 'points to another copy of the program: {0}',
  'включено': 'on',
  'выключено': 'off',

  // models, Community folder
  'Модели самолётов': 'Aircraft models',
  'Если ливрея есть в нескольких наборах, брать из': 'When several model sets have the livery, use',
  'Наборы ищутся в папке Community по имени: fsltl-traffic-base, aig-*, *fstraffic*. Применяется сразу, без перезапуска.':
    'Model sets are found in the Community folder by name: fsltl-traffic-base, aig-*, *fstraffic*. Applies at once, no restart.',
  'Обновлять тип и ливрею на лету': 'Update type and livery on the fly',
  'Когда источник позже сообщает тип самолёта, модель подбирается заново и самолёт пересоздаётся; статистика авиакомпаний копится каждую секунду. Выключите для экономии ресурсов: модель остаётся той, что выбрана при появлении.':
    'When a source reports the aircraft type later, the model is matched again and the aircraft re-created; airline statistics are collected every second. Turn off to save resources: the model chosen at spawn stays.',
  'Двигатели выключены, все огни погашены. Если ИИ симулятора снова запустит двигатели, они будут заглушены.':
    'Engines off, all lights off. If the sim AI starts the engines again, they are shut down again.',
  'Папка Community не найдена автоматически.': 'The Community folder was not found automatically.',
  'Указанная папка Community не существует.': 'The Community folder set does not exist.',
  'В папке Community нет моделей трафика (FSLTL, AIG или FS Traffic). В MSFS 2024 будут использованы стандартные самолёты симулятора.':
    'No traffic models in the Community folder (FSLTL, AIG or FS Traffic). In MSFS 2024 the simulator’s own aircraft are used.',
  'Стандартные самолёты MSFS': 'MSFS default aircraft',
  'Только MSFS 2024: самолёты и ливреи авиакомпаний самого симулятора, когда в наборах выше нужной ливреи нет. Список берётся у симулятора при подключении.':
    'MSFS 2024 only: the simulator’s own aircraft and airline liveries, when the sets above have no fitting livery. The list comes from the simulator when connecting.',
  'Найдена автоматически: {0}': 'Found automatically: {0}',
  'Используется: {0}': 'In use: {0}',
  'выключен': 'off',
  '{0} ливрей': '{0} liveries',
  'Папка не подходит: {0}': 'Unsuitable folder: {0}',
  'В папке {0} не найдено ни FSLTL, ни AIG, ни FS Traffic. Всё равно использовать её?': 'No FSLTL, AIG or FS Traffic found in {0}. Use it anyway?',
  'Папка Community': 'Community folder',
  'Автоматически': 'Automatic',
  'Обзор…': 'Browse…',
  'Пусто — искать автоматически. Если программа не находит папку, выберите её вручную.': 'Empty: found automatically. If the program cannot find the folder, choose it here.',
  'Не удалось: {0}': 'Failed: {0}',
  'Самолёты не будут показаны': 'No aircraft will be shown',
  'Выбрать папку Community': 'Choose the Community folder',
};

const LANG = (() => {
  const c = document.documentElement.dataset.lang;
  if (c === 'ru' || c === 'en') return c;
  return /^ru\b/i.test(navigator.language || '') ? 'ru' : 'en';
})();
document.documentElement.lang = LANG;

function t(s, ...args) {
  if (s == null) return s;
  const r = LANG === 'en' ? EN[s] ?? s : s;
  return args.length ? r.replace(/\{(\d)\}/g, (m, i) => args[i] ?? m) : r;
}

/** Translates the static page: text nodes and placeholder / title / aria-label attributes. */
(function translatePage() {
  if (LANG !== 'en') return;
  const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
  for (let n = walker.nextNode(); n; n = walker.nextNode()) {
    const s = n.nodeValue.trim();
    if (s && EN[s]) n.nodeValue = n.nodeValue.replace(s, EN[s]);
  }
  for (const attr of ['placeholder', 'title', 'aria-label']) {
    document.querySelectorAll(`[${attr}]`).forEach(el => { el.setAttribute(attr, t(el.getAttribute(attr))); });
  }
})();
