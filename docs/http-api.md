[← К обзору проекта (README)](../README.md) · [Вся документация](README.md)

---

## HTTP API

Все методы — под префиксом `api/userinterface` (сервер) и `api/probeinterface` (проба). При включённом ключе передавайте заголовок `X-Api-Key`.

### Сервер — управление задачами

| Метод | Путь | Назначение |
|---|---|---|
| GET | `/api/userinterface/tasks` | все задачи |
| GET | `/api/userinterface/tasks/{requestInfo}` | задачи одной пробы |
| POST | `/api/userinterface/tasks` | создать/обновить задачу (JSON `TaskInfo`) |
| DELETE | `/api/userinterface/tasks/{id}` | удалить задачу (пометить удалённой — можно восстановить) |
| DELETE | `/api/userinterface/tasks/{id}/purge` | полностью стереть задачу из БД (вторая ступень, необратимо) |
| DELETE | `/api/userinterface/tasks?IPAddress=…` | удалить все задачи пробы |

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
| GET | `/api/userinterface/clickhousestatus` | состояние переноса измерений в ClickHouse: связь с базой, очередь буфера, счётчики выгруженного |
| GET | `/api/userinterface/probetaskstatus?probe=…` | живой статус выполнения задач на пробе (запущена ли, следующий запуск, ошибка) |
| GET | `/api/userinterface/probestate?probe=…` | состояние пробы: каким путём идут замеры (встроенный зонд или внешняя утилита), сколько их сейчас и каков предел, пул локальных портов, очередь недоставленных результатов |
| GET | `/api/userinterface/lastresults` | последние результаты по задачам (момент + признак ошибки) |
| GET | `/api/userinterface/waitchanges?version=N` | длинный опрос изменений (до 25 с): ответ сразу при изменении задач/результатов/проб |
| GET | `/api/userinterface/taskspage?skip&take&title&probe&node&type&status&outcome&error` | страница задач с фильтрами по всем столбцам |
| POST | `/api/userinterface/tasksbulk?action=delete\|restore&…фильтры` | массовое удаление/восстановление всего отфильтрованного |
| POST | `/api/userinterface/tasks/{id}/restore` | восстановить удалённую задачу |

Действия, которые обращаются к пробе (`checkin`, `probetaskstatus`, `probestate`), при её недоступности отвечают текстом с причиной: `502` — соединение не удалось («Проба … недоступна: Connection refused»), `504` — проба не ответила за `Probe:HttpTimeoutSec`. Голого `500` в этих случаях больше нет.

### Сервер — массовая заливка и отчёты

| Метод | Путь | Назначение |
|---|---|---|
| POST | `/api/userinterface/uploadtemplates?name=…` | загрузить набор шаблонов (multipart, поле `file`; имя по умолчанию — имя файла) |
| GET | `/api/userinterface/templatesets` | список наборов (имя + число шаблонов) |
| GET | `/api/userinterface/templates` | все шаблоны всех наборов |
| DELETE | `/api/userinterface/templates?set=…` | удалить набор шаблонов |
| POST | `/api/userinterface/uploadrouters?set=…` | файл маршрутизаторов → **создать** задачи (набор × строки; без `set` — все наборы) |
| POST | `/api/userinterface/previewrouters?set=…` | то же, но вернуть CSV **без создания** |
| POST | `/api/userinterface/UploadCsv` | загрузить готовый CSV задач |
| GET | `/api/userinterface/downloadfile` | потоковая выгрузка CSV: результаты, ещё не перенесённые в ClickHouse (параметров периода нет) |

### Проба (конфигуратор управляет расписанием, съёмник забирает результаты)

| Метод | Путь | Назначение |
|---|---|---|
| POST | `/api/probeinterface/checkin?requestInfo=…` | идентификация пробы (адреса, версия) |
| POST | `/api/probeinterface/setjobs` | принять **изменившиеся** задачи (инкрементальное слияние) |
| GET | `/api/probeinterface/taskids` | идентификаторы задач, известных пробе (для сверки) |
| GET | `/api/probeinterface/tasks` | полные определения задач по расписанию (сервер забирает для восстановления БД после потери данных) |
| GET | `/api/probeinterface/taskstatus` | состояние выполнения задач (running, старт/финиш, следующий запуск, ошибка) |
| GET | `/api/probeinterface/probestate` | снимок состояния пробы: предел и число идущих замеров, режимы зондов, пул портов, очередь результатов |
| GET | `/api/probeinterface/checkdata` | длинный опрос: пачка результатов с `batchId` |
| POST | `/api/probeinterface/confirmdata?batchId=…` | после успешной вставки в ClickHouse съёмник передаёт `X-Twamp-Commit: clickhouse`; без заголовка ответ 428. Проба удаляет только совпадающую пачку |

При доставке разового задания (`type: "Repeater"`) конфигуратор 1.30.0 передаёт в `setjobs` поле `deliveryId` с UUID команды. Повторная передача той же команды использует прежний UUID. Для нового запуска той же задачи создаётся новый UUID. На пробе 1.30.0 подтверждение приёма означает, что команда сохранена на диске. Если проба перезапустилась во время выполнения разовой команды, ранее записанные результаты сохраняются. Для незавершённой команды проба формирует результат с сообщением о прерывании. При обновлении сначала установите новую версию проб, затем конфигуратора. Прежние пробы не распознают `deliveryId` и при потере ответа могут повторить запуск.

Для регистрации съёмника интерфейс вызывает `POST /api/userinterface/collectors` с полем `url`. Конфигуратор читает его `GET /identity` и запоминает адрес. `GET /api/userinterface/collectors` возвращает список. У пробы назначение хранится в `collectorId` при подтверждении через `SetInfoClient`.

Конфигуратор предоставляет съёмнику `GET /api/collector/catalog?collectorId=…` и `POST /api/collector/titles` для разрешения имён задач старых проб. На съёмнике доступны `GET /snapshot`, `GET /storage` и `GET /report`; веб-интерфейс обращается к ним через конфигуратор.

#### Снимок состояния пробы (`probestate`)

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

---

[← К обзору проекта (README)](../README.md) · [Вся документация](README.md)

---
