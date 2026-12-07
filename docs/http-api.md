[← К обзору проекта (README)](../README.md) · [Вся документация](README.md)

---

## HTTP API

Конфигуратор публикует API интерфейса под `/api/userinterface`, API каталога под `/api/collector` и API плана HA под `/api/ha`. У пробы маршруты под `/api/probeinterface`, у съёмника — от корня его HTTP-адреса.

### Доступ

Если задан `Auth:ApiKey`, конфигуратор требует `X-Api-Key` для всех путей `/api`, а проба и съёмник проверяют его на входе для всего своего HTTP API. Отсутствующий или неверный ключ даёт `401`. Ключ общий, с ним доступны и чтение, и изменения. У ordered-методов `collectorroute`, `collectorlease` и `/peer/*` ключ обязателен даже при выключенной общей проверке. Без настроенного ключа они возвращают `403`. Для чтения и подтверждения результатов на пробе с ревизией ordered-назначения дополнительно нужна действующая аренда `X-Twamp-Lease`. [Конфигуратор](../SPI.Twamp.Server/Program.cs) · [Проба](../go-probe/collectorlease.go) · [Съёмник](../SPI.Twamp.Collector/Program.cs).

### Сервер — управление задачами

| Метод | Путь | Назначение |
|---|---|---|
| GET | `/api/userinterface/tasks` | все задачи |
| GET | `/api/userinterface/tasks/{requestInfo}` | задачи одной пробы |
| POST | `/api/userinterface/tasks` | создать/обновить задачу (JSON `TaskInfo`) |
| DELETE | `/api/userinterface/tasks/{id}` | удалить задачу (пометить удалённой — можно восстановить) |
| POST | `/api/userinterface/tasks/{id}/restore` | восстановить задачу с пометкой удаления |
| DELETE | `/api/userinterface/tasks/{id}/purge` | стереть определение и сохранить команду снятия с пробы и маркер против восстановления |
| DELETE | `/api/userinterface/tasks?IPAddress=…` | удалить все задачи пробы |
| GET | `/api/userinterface/taskspage?skip&take&title&probe&node&type&mode&status&outcome&error` | страница задач и счётчики `total`, `activeTotal`, `deletedTotal` по всей выборке |
| POST | `/api/userinterface/tasksbulk?action=delete\|restore&…фильтры` | применить действие ко всей выборке, ответ `affected` |

`taskspage` по умолчанию показывает активные задачи, размер страницы от 1 до 500, порядок по названию без учёта регистра. `status=deleted` выбирает удалённые, `status=all` — все. `title`, `probe`, `node` и `error` ищут буквальную подстроку без учёта регистра. `type`, `mode` и `outcome` сравниваются целиком. `outcome=none` включает задачи без последнего результата. Для старых результатов без `outcome` фильтр использует `error` или `Success` по признаку ошибки. [Обработчики задач](../SPI.Twamp.Server/Controllers/TasksController.cs).

Чтобы повторно отправить определение расписания, сохраняйте исходный ID. Новый `POST /tasks` для `Repeater` создаёт новую команду запуска даже при том же ID задачи. При потере ответа проверьте результаты и состояние задачи перед новым запросом. [Доставка задач](../SPI.Twamp.Server/Application/TaskService.cs).

### Сервер — пробы и мониторинг

| Метод | Путь | Назначение |
|---|---|---|
| POST | `/api/userinterface/checkin?client=http://проба:8443` | опросить пробу (регистрация) |
| GET | `/api/userinterface/listnotidentifyclients` | пробы, ожидающие подтверждения |
| POST | `/api/userinterface/setinfoclient` | подтвердить пробу (запускает опрос) |
| GET | `/api/userinterface/listclients` | подтверждённые пробы |
| DELETE | `/api/userinterface/clients?requestInfo=…&deleteTasks=…` | удалить пробу: остановить опрос, убрать из списка; `deleteTasks=true` — удалить и её задачи |
| DELETE | `/api/userinterface/unidentified?requestInfo=…` | отклонить неопознанную пробу (пустой адрес — вычистить битые записи) |
| GET | `/api/userinterface/probestatus` | статус связи, версия, число задач по каждой пробе |
| GET | `/api/userinterface/clickhousestatus?collectorId=…` | состояние ClickHouse и буфера выбранного съёмника |
| GET | `/api/userinterface/exchange` | очереди и последние подтверждения зарегистрированных проб и съёмников, ошибки по каждому узлу отдельно |
| GET | `/api/userinterface/probetaskstatus?probe=…&skip&take&title&outcome` | живой статус выполнения задач на пробе с фильтрами и пагинацией |
| GET | `/api/userinterface/probestate?probe=…` | состояние пробы: каким путём идут замеры (встроенный зонд или внешняя утилита), сколько их сейчас и каков предел, пул локальных портов, очередь недоставленных результатов |
| GET | `/api/userinterface/lastresults` | последние результаты по задачам (момент + признак ошибки) |
| GET | `/api/userinterface/waitchanges?version=N` | длинный опрос изменений (до 25 с): ответ сразу при изменении задач/результатов/проб |

Действия `checkin`, `probetaskstatus` и `probestate` возвращают `502` при недоступности пробы и `504` при превышении `Probe:HttpTimeoutSec`. `clickhousestatus` возвращает `503` при недоступности съёмника. При включённом HA ручное подтверждение или удаление пробы через `setinfoclient` и `clients` возвращает `409`. Эти изменения публикуются через HA-план. [Пробы](../SPI.Twamp.Server/Controllers/ProbesController.cs) · [ClickHouse](../SPI.Twamp.Server/Controllers/StorageController.cs) · [Обмен](../SPI.Twamp.Server/Controllers/ExchangeController.cs).

### Сервер — массовая заливка и отчёты

| Метод | Путь | Назначение |
|---|---|---|
| POST | `/api/userinterface/uploadtemplates?name=…` | загрузить набор шаблонов (multipart, поле `file`; имя по умолчанию — имя файла) |
| GET | `/api/userinterface/templatesets` | список наборов (имя + число шаблонов) |
| GET | `/api/userinterface/templates` | все шаблоны всех наборов |
| DELETE | `/api/userinterface/templates?set=…` | удалить набор шаблонов |
| POST | `/api/userinterface/uploadrouters?set=…` | файл маршрутизаторов → **создать** задачи (набор × строки; без `set` — все наборы) |
| POST | `/api/userinterface/previewrouters?set=…` | то же, но вернуть CSV **без создания** |
| POST | `/api/userinterface/uploadcsv?separator=…&formatDateTime=…` | загрузить готовый CSV задач (multipart, поле `file`) |
| GET | `/api/userinterface/downloadfile?collectorId=…&separator=…&decimalSeparator=…` | потоковый CSV результатов из буфера выбранного съёмника |

Повтор загрузки шаблонов с тем же `name` заменяет этот набор целиком. `previewrouters` формирует CSV без изменения задач. При повторном `uploadrouters` идентичность задачи определяют адрес пробы, IP назначения, имена набора, шаблона и устройства. При неоднозначной привязке исторического ID импорт возвращает `409`. У разового задания повторный импорт может запланировать новый запуск. `uploadcsv` создаёт новые ID, в том числе при загрузке CSV из предварительного просмотра. Перед повтором после потери ответа проверьте список задач. [Импорт](../SPI.Twamp.Server/Controllers/ProvisioningController.cs) · [CSV](../SPI.Twamp.Server/Application/ReportService.cs).

У `downloadfile` и `/report` разделитель `separator` по умолчанию `;`. Можно передать один символ, включая табуляцию (`%09`), пробел (`%20`) и вертикальную черту (`%7C`). Двойная кавычка, CR, LF и несколько символов дают `400` до начала потока. Если `decimalSeparator` совпадает с разделителем столбцов, числовое поле с таким символом заключается в кавычки. [Выгрузка конфигуратора](../SPI.Twamp.Server/Controllers/ProvisioningController.cs) · [Выгрузка съёмника](../SPI.Twamp.Collector/Program.cs).

### Конфигуратор — каталог и упорядоченные назначения

| Метод | Путь | Назначение |
|---|---|---|
| GET | `/api/userinterface/collectors` | зарегистрированные съёмники |
| POST | `/api/userinterface/collectors` | зарегистрировать по JSON `{ "url": "…" }`, проверив `GET /identity` съёмника |
| DELETE | `/api/userinterface/collectors/{id}` | удалить свободный съёмник, `409` при использовании в назначении |
| GET | `/api/userinterface/collector-routes` | локальные назначения, их ревизии и состояние применения |
| POST | `/api/userinterface/collector-routes` | применить порядок из JSON `{ "probe": "…", "members": ["id"], "revision": 0 }`, где `revision` — версия, которую читал оператор |
| POST | `/api/userinterface/collector-routes/import` | по JSON `{ "url": "…" }` открыть конфигурацию со съёмника и восстановить локальные назначения и расписания |
| GET | `/api/collector/catalog?collectorId=…` | обычные пробы указанного съёмника, при HA каталог пуст |
| POST | `/api/collector/titles` | по JSON-массиву UUID вернуть словарь названий известных задач |

При `409` на записи назначения перечитайте ревизию и действующую конфигурацию перед следующей правкой. При `502` назначение могло сохраниться локально и ждать подтверждения узлов, поэтому сначала проверьте `collector-routes` и реальное состояние пробы. В HA ручная регистрация съёмника возвращает `409`, а ordered-назначения управляются отдельно от HA-плана. [Каталог](../SPI.Twamp.Server/Controllers/CollectorCatalogController.cs) · [Публикация назначений](../SPI.Twamp.Server/Infrastructure/RoutePublisher.cs).

### Конфигуратор — HA

| Метод | Путь | Назначение |
|---|---|---|
| GET | `/api/ha/mode` | флаг включённого HA |
| GET | `/api/ha/state` | последние состояния съёмников, владение пробами и нагрузка |
| GET | `/api/ha` | план и ревизия в Keeper, зарегистрированные и обнаруженные пробы |
| GET | `/api/ha/identify?url=…` | проверить идентификатор, режим HA, машину, пространство Keeper и целевую таблицу съёмника |
| GET | `/api/ha/link?url=…&probe=…` | проверить доступность пробы со съёмника |
| POST | `/api/ha/preview` | рассчитать план по JSON `PlanDraft` и исходной версии |
| POST | `/api/ha/apply` | опубликовать просмотренный план с утверждённым распределением (`approved`) |

`mode` и `state` доступны и при выключенном HA, остальные методы HA тогда отвечают `404`. Просмотр и публикация возвращают `409`, если исходная версия устарела. При потере ответа на применение прочитайте текущий план и сравните его с утверждённым. [HA API](../SPI.Twamp.Server/Controllers/HaController.cs).

### Проба (конфигуратор управляет расписанием, съёмник забирает результаты)

| Метод | Путь | Назначение |
|---|---|---|
| POST | `/api/probeinterface/checkin?requestInfo=…` | идентификация пробы (адреса, версия) |
| POST | `/api/probeinterface/setjobs` | принять **изменившиеся** задачи (инкрементальное слияние) |
| GET | `/api/probeinterface/taskids` | идентификаторы задач, известных пробе (для сверки) |
| GET | `/api/probeinterface/tasks` | полные определения расписаний и заголовок `ETag` |
| GET | `/api/probeinterface/taskstatus?skip&take&title&outcome` | состояние выполнения задач (running, старт/финиш, следующий запуск, ошибка) |
| GET | `/api/probeinterface/probestate` | снимок состояния пробы: предел и число идущих замеров, режимы зондов, пул портов, очередь результатов |
| GET | `/api/probeinterface/checkdata` | длинный опрос до 30 с, пачка результатов с `batchId` |
| POST | `/api/probeinterface/confirmdata?batchId=…` | подтвердить запись именно этой пачки в ClickHouse, ответ `true` или `false` |
| GET | `/api/probeinterface/collectorroute` | текущее ordered-назначение `revision`, `members`, `peers`, `name` |
| POST | `/api/probeinterface/collectorroute` | заменить назначение, передав новую `revision` и прежнюю `expectedRevision` |
| GET | `/api/probeinterface/collectorlease` | ревизия, для которой можно запросить право сбора |
| POST | `/api/probeinterface/collectorlease` | `acquire`, `renew` или `release` по полям `action`, `collector`, `instance`, `revision`; для продления и освобождения также `token` |

При доставке разового задания (`type: "Repeater"`) конфигуратор 1.30.0 передаёт в `setjobs` поле `deliveryId` с UUID команды. Повторная передача той же команды использует прежний UUID. Для нового запуска той же задачи создаётся новый UUID. На пробе 1.30.0 подтверждение приёма означает, что команда сохранена на диске. Если проба перезапустилась во время выполнения разовой команды, ранее записанные результаты сохраняются. Для незавершённой команды проба формирует результат с сообщением о прерывании. При обновлении сначала установите новую версию проб, затем конфигуратора. Прежние пробы не распознают `deliveryId` и при потере ответа могут повторить запуск.

В ordered-режиме изменения расписаний требуют `If-Match` из `GET /tasks` и `X-Twamp-Route-Revision` с текущей ревизией назначения. Оба пути здесь относительно `/api/probeinterface`. Расхождение ревизии, устаревший `ETag` или запись после снятия назначения могут дать `409`. При потере ответа сравните текущее расписание с намерением. Точный повтор последнего принятого versioned-запроса может вернуть квитанцию в том же процессе пробы. После перезапуска для сверки перечитайте расписание и `ETag`. [Запись расписаний](../go-probe/main.go).

Проба возвращает `412` на чтение и запись `collectorroute`, если включён `Probe:RequireQuorumAck`. При устаревшей ожидаемой ревизии или попытке записать другие данные под той же ревизией ответ `409`. Ошибка записи назначения или очистки задач с диска при снятии назначения даёт `503`. При потере ответа сначала прочитайте ревизию. Безопасен точный повтор той же ревизии с прежними данными. [Ревизии назначения](../go-probe/collectorlease.go).

Право сбора выдаётся участнику текущей ревизии на 15 секунд и продлевается тем же экземпляром и токеном. Чужая или просроченная аренда, неактуальная ревизия и попытка взять уже занятую аренду дают `409`. Если ответ на `acquire` потерян, дождитесь освобождения или истечения аренды. `checkdata` и `confirmdata` при ordered-назначении требуют `X-Twamp-Lease` и также возвращают `409` при утрате права сбора. [Аренда](../go-probe/collectorlease.go).

Повторный `checkdata` возвращает текущую неподтверждённую пачку. `confirmdata` требует `X-Twamp-Commit: clickhouse` после успешной вставки и `X-Twamp-Quorum: 2`, если на пробе включён `Probe:RequireQuorumAck`. Без этих подтверждений ответ `428`. Повтор с прежним `batchId` не удаляет новую пачку, а ответ `false` означает, что указанная пачка сейчас не подтверждена, например потому, что её уже снял первый запрос. [Отдача и подтверждение пачек](../go-probe/main.go) · [Очередь](../go-probe/resultstore.go).

### Съёмник

| Метод | Путь | Назначение |
|---|---|---|
| GET | `/identity` | ID и машина съёмника, режим HA, пространство и ID реестра Keeper, таблица назначения |
| GET | `/probe-link?url=…` | проверить, что съёмник видит пробу |
| GET | `/snapshot?instance=…&version=…` | состояния проб и последние результаты, либо `204`, если снимок тот же |
| GET | `/storage` | состояние ClickHouse и локального буфера результатов |
| GET | `/exchange` | состояние доставки и очередей по пробам |
| GET | `/report?separator=…&decimalSeparator=…` | потоковый CSV ещё не выгруженных результатов |
| GET | `/peer/presence?probe=…` | доступность пробы для участника ordered-назначения |
| GET | `/peer/catalog` | адреса проб из локальных ordered-назначений |
| POST | `/peer/route?recipient=…` | подготовить ревизию ordered-назначения для съёмника |

`/peer/route` возвращает `409` при неверном получателе, ревизии ниже подтверждённой или другом порядке участников под той же ревизией. Повтор той же ревизии и списка участников допустим. Подготовленную ревизию съёмник использует после подтверждения пробы. [Маршруты съёмника](../SPI.Twamp.Collector/Program.cs) · [Хранение ревизий](../SPI.Twamp.Collector/LocalRoutes.cs).

### Снимок состояния пробы (`probestate`)

Тот же ответ отдаёт `/api/userinterface/probestate` — сервер только проксирует
его пробе. Поля пула локальных портов:

| Поле | Что означает |
|---|---|
| `portRange` | диапазон пула (`Probe:PortRange`); пусто — порты выбирает ядро |
| `portsAddresses` | локальных адресов в обороте — номера считаются по каждому отдельно |
| `portsCapacity` | всего номеров: диапазон × число адресов |
| `portsFree` | готовы к выдаче, включая отлёживающиеся |
| `portsCooling` | из них отлёживаются после аренды; выдаются только под нагрузкой |
| `portsTaken` | в аренде у идущих замеров |
| `portsBanned` | в карантине: заняты посторонним процессом либо зондом, не отпустившим порт |
| `portsWaited` | сколько раз замеры ждали свободного порта |
| `portsHurried` | сколько раз порт выдан, не долежав срока — признак тесного пула |

Растущий `portsBanned` означает, что диапазон не зарезервирован в ядре;
растущий `portsHurried` — что пул мал для текущего числа замеров. Разбор обоих
случаев — в [parallelism.md](parallelism.md#что-делать-если-в-журнале-address-already-in-use).

Остальные поля: `version`, `running`, `limit`, `maxParallel`,
`twampEmbedded` / `twampyEmbedded` (каким путём идут замеры),
`queueCapacity`, `pendingResults`.

---

[← К обзору проекта (README)](../README.md) · [Вся документация](README.md)

---
