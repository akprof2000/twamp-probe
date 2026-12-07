// SPI TWamp Probe — проба системы SPI TWamp.
//
// Работает с сервером SPI.Twamp.Server: те же эндпоинты
// api/probeinterface (CheckIn, SetJobs, TaskIds, TaskStatus, CheckData,
// ConfirmData), тот же контракт JSON, та же механика ACK-доставки результатов,
// инкрементального слияния задач и cron-планирования. Конфигурация — тот же
// appsettings.json. Один статический бинарник, снаружи нужны только
// измерительные утилиты (twping / python3+twampy / ping).
package main

import (
	"cmp"
	"context"
	"crypto/sha256"
	"encoding/json"
	"fmt"
	"net"
	"net/http"
	"os"
	"path/filepath"
	"slices"
	"strconv"
	"strings"
	"time"
)

// probeVersion отображается в списке проб на сервере (поле Version в CheckIn).
// Релизные сборки прошивают версию тега через ldflags:
//
//	go build -ldflags "-X main.probeVersion=1.2.0-go"
var probeVersion = "1.2.0-go-dev"

// Логгеры компонентов: имя компонента попадает в каждую запись журнала,
// поэтому по строке сразу видно, какая часть пробы её написала.
var (
	logMain       = Component("main")
	logHTTP       = Component("http")
	logDispatcher = Component("dispatcher")
	logRegistry   = Component("registry")
	logResults    = Component("results")
	logRunner     = Component("runner")
	logWatchdog   = Component("watchdog")
)

func main() {
	// Служебные подкоманды — до всего остального: они работают с файлами по
	// путям, которые дал вызывающий, и ни служба, ни журнал им не нужны.
	if len(os.Args) > 1 && os.Args[1] == "--merge-config" {
		os.Exit(runConfigMerge(os.Args[2:]))
	}

	// Служба Windows стартует в System32 — сначала переходим к своим файлам,
	// иначе не найдётся даже appsettings.json.
	prepareServiceEnvironment()

	// Конфигурация читается до настройки журнала (в ней его параметры),
	// поэтому об ошибке на этом шаге сообщаем напрямую в stderr.
	cfg, err := LoadConfig("appsettings.json")
	if err != nil {
		fmt.Fprintln(os.Stderr, "Ошибка конфигурации:", err)
		os.Exit(1)
	}

	closeLog, err := SetupLogging(cfg.Log)
	if err != nil {
		fmt.Fprintln(os.Stderr, "Не удалось настроить журнал:", err)
		os.Exit(1)
	}
	defer closeLog()

	// Логгеры компонентов созданы до SetupLogging и держат прежний обработчик —
	// пересоздаём их поверх настроенного журнала.
	initComponentLoggers()

	// Число одновременных замеров задаёт только настройка: проба поднимает под
	// неё свои лимиты (мягкий RLIMIT_NPROC и предел потоков Go), а если система
	// к такому числу не готова — предупреждает, но значение не меняет. Отказ
	// ядра виден сразу и правится настройкой системы; молча работать вполсилы
	// хуже.
	if warning := prepareLimits(cfg.MaxParallel); warning != "" {
		logMain.Warn("Система может не выдержать настроенное число замеров",
			"настроено", cfg.MaxParallel, "причина", warning)
	}

	logMain.Info("Проба запускается",
		"версия", probeVersion,
		"адрес", cfg.ListenAddr,
		"воркеров", cfg.MaxParallel,
		"очередь_задач", cfg.QueueCapacity,
		"размер_пачки", cfg.ResultBatchSize,
		"уровень_журнала", cfg.Log.Level,
		"журнал", filepath.Join(cfg.Log.Dir, cfg.Log.FileName))

	// Остановка приходит по-разному: сигналом на Unix и командой диспетчера
	// служб на Windows. Платформенная обёртка прячет эту разницу.
	ctx, stop := shutdownContext()
	defer stop()
	// Пока проба обрывает зонды и сохраняет результаты, службе Windows рано
	// сообщать диспетчеру, что она остановлена.
	defer markProbeFinished()

	results, err := OpenResultStore(".", cfg.ResultBatchSize)
	if err != nil {
		logMain.Error("Не удалось открыть очередь результатов", "ошибка", err)
		os.Exit(1)
	}
	go results.runCompaction(ctx, int64(cfg.ResultCompactMinMiB)<<20)
	runReg := NewRunRegistry()
	cancels := NewRunCancelRegistry()
	// Локальные порты зондов проба раздаёт сама: два замера не возьмут один и
	// тот же, а когда свободных нет — замер ждёт, а не падает с ошибкой ядра.
	ports, err := ParsePortPool(cfg.PortRange)
	if err != nil {
		logMain.Error("Диапазон портов задан неверно — порт будет выбирать ядро",
			"настройка", cfg.PortRange, "ошибка", err)
	}
	defer ports.Close()
	if from, to := ports.Range(); from > 0 {
		// Пул общий для всех режимов: twping и twampy берут номера отсюда и за
		// порты друг с другом не конкурируют. Номера считаются по каждому
		// локальному адресу отдельно, поэтому ёмкость кратна их числу.
		addresses := localAddressCount()
		logMain.Info("Порты зондов раздаёт проба — общий пул для TWamp и TWampy",
			"диапазон", fmt.Sprintf("%d-%d", from, to), "на_адрес", to-from+1,
			"адресов", addresses, "всего", (to-from+1)*addresses,
			"карантин", portQuarantine)

		// Настройка, которая заведомо не сходится, обнаруживалась только по
		// россыпи «address already in use» в журнале — и выглядела как проблема
		// сети, а не как арифметика портов.
		if budget := checkPortBudget(cfg.MaxParallel, from, to,
			addresses, ephemeralPortsPerAddr()); budget != "" {
			logMain.Warn("Портов может не хватить на настроенное число замеров",
				"подробности", budget)
		}
		// Не «предупреждение», а описание расклада: перекрытие в поставляемых
		// настройках сделано намеренно. Уровень оставлен предупреждающим, чтобы
		// строка была видна и при Logging:Level = Warn — когда начнутся
		// коллизии, объяснение уже будет в журнале.
		if overlap := checkPortRangeOverlap(from, to); overlap != "" {
			logMain.Warn("Пул портов перекрывается с эфемерным диапазоном ядра",
				"подробности", overlap)
		}
	} else {
		logMain.Info("Порты зондов выбирает ядро (Probe:PortRange не задан)")
	}

	runner := NewProbeRunner(cfg, results, runReg, ports)
	// Предел одновременных запусков: настройка задаёт потолок, память — фактическое
	// значение. Стартуем с малого и разгоняемся, а не запускаем всё разом.
	limiter := NewAdaptiveLimiter(cfg.MaxParallel, cfg.MinParallel, cfg.StartParallel)
	defer limiter.Close()
	go RunMemoryGuard(ctx, limiter, MemoryGuardConfig{
		HighPercent: cfg.MemoryHighPercent,
		LowPercent:  cfg.MemoryLowPercent,
		Interval:    time.Duration(cfg.MemoryCheckSec) * time.Second,
	})

	dispatcher := NewDispatcher(ctx, cfg.MaxParallel, cfg.QueueCapacity, runner, runReg, limiter, cancels, results)
	tasks := NewTaskRegistry(tasksFileName, dispatcher, runReg, cancels, results)

	// Сторож связи: молчание сервера дольше Probe:ServerTimeoutHours означает,
	// что пробу удалили, — задачи останавливаются, расписание снимается.
	tracker := NewContactTracker()

	api := &apiServer{cfg: cfg, results: results, tasks: tasks, runReg: runReg,
		tracker: tracker, limiter: limiter, ports: ports}
	if err := api.loadRoute(); err != nil {
		logMain.Error("Ошибка чтения назначений съёмников", "ошибка", err)
		os.Exit(1)
	}
	go api.logDeliveryState(ctx)
	if api.lease.route.Revision != 0 && len(api.lease.route.Members) == 0 {
		if _, err := tasks.ClearAll(); err != nil {
			logMain.Error("Не удалось очистить задачи снятой с назначения пробы", "ошибка", err)
			os.Exit(1)
		}
	} else {
		if err := results.recoverCommands(); err != nil {
			logMain.Error("Не удалось восстановить разовые команды", "ошибка", err)
			os.Exit(1)
		}
		tasks.Load()
	}
	go tasks.runCommands(ctx)
	tracker.autonomous.Store(len(api.lease.route.Members) > 0)
	go RunWatchdog(ctx, cfg.ServerTimeoutHours, tracker, tasks)
	server := &http.Server{Addr: cfg.ListenAddr, Handler: api.routes()}

	go func() {
		logHTTP.Info("HTTP-сервер слушает", "адрес", cfg.ListenAddr,
			"аутентификация", cfg.ApiKey != "")
		if err := server.ListenAndServe(); err != nil && err != http.ErrServerClosed {
			logHTTP.Error("HTTP-сервер остановлен с ошибкой", "ошибка", err)
			closeLog()
			os.Exit(1)
		}
	}()

	<-ctx.Done()
	logMain.Info("Получен сигнал остановки — завершаем работу")
	shutdownCtx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()
	_ = server.Shutdown(shutdownCtx) // новых задач с сервера больше не принимаем

	// Зонды — это отдельные процессы. Если просто выйти, они осиротеют и
	// продолжат работать: замер «twping -c 300» живёт минутами, и после
	// перезапуска службы такие процессы копятся, занимая память и порты.
	// Поэтому обрываем их явно и дожидаемся, пока ядро их снимет.
	limiter.Close() // ожидающие воркеры расходятся, новые запуски не стартуют
	if stopped := cancels.CancelAll(); stopped > 0 {
		logMain.Info("Прерываем запущенные зонды", "запусков", stopped)
	}
	waitForRuns(limiter, shutdownWait)

	results.Close()

	logMain.Info("Проба остановлена")
}

// shutdownWait — сколько ждать завершения зондов при остановке пробы.
const shutdownWait = 10 * time.Second

// waitForRuns дожидается, пока прерванные зонды действительно завершатся.
// Сигнал послан мгновенно, но снятие процессов ядром занимает время, и выйти
// раньше — значит снова оставить сирот.
func waitForRuns(limiter *AdaptiveLimiter, timeout time.Duration) {
	deadline := time.Now().Add(timeout)
	for {
		left := limiter.InFlight()
		if left == 0 {
			return
		}
		if time.Now().After(deadline) {
			logMain.Warn("Часть зондов не завершилась за отведённое время",
				"осталось", left, "ждали", timeout)
			return
		}
		time.Sleep(50 * time.Millisecond)
	}
}

// initComponentLoggers пересоздаёт логгеры компонентов после настройки журнала.
func initComponentLoggers() {
	logMain = Component("main")
	logHTTP = Component("http")
	logDispatcher = Component("dispatcher")
	logRegistry = Component("registry")
	logResults = Component("results")
	logRunner = Component("runner")
	logWatchdog = Component("watchdog")
}

// apiServer — HTTP-обработчики эндпоинтов api/probeinterface.
// Remember the exact transition so a lost response cannot acknowledge unrelated edits.
type scheduleWrite struct{ before, after, changes string }

type apiServer struct {
	lastScheduleWrite scheduleWrite
	loggedAckOwner    string
	hasLoggedAck      bool
	lease             collectorLease
	cfg               *Config
	results           *ResultStore
	tasks             *TaskRegistry
	runReg            *RunRegistry
	tracker           *ContactTracker
	limiter           *AdaptiveLimiter // текущий предел и число идущих замеров
	ports             *PortPool        // состояние пула локальных портов
}

// routes собирает маршруты. ASP.NET сопоставляет пути регистронезависимо,
// поэтому путь приводится к нижнему регистру перед выбором обработчика.
func (a *apiServer) routes() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("POST /api/probeinterface/checkin", a.checkIn)
	mux.HandleFunc("POST /api/probeinterface/setjobs", a.setJobs)
	mux.HandleFunc("GET /api/probeinterface/taskids", a.taskIds)
	mux.HandleFunc("GET /api/probeinterface/tasks", a.tasksFull)
	mux.HandleFunc("GET /api/probeinterface/taskstatus", a.taskStatus)
	mux.HandleFunc("GET /api/probeinterface/probestate", a.probeState)
	mux.HandleFunc("GET /api/probeinterface/checkdata", a.checkData)
	mux.HandleFunc("POST /api/probeinterface/confirmdata", a.confirmData)
	mux.HandleFunc("GET /api/probeinterface/collectorlease", a.leaseRequest)
	mux.HandleFunc("POST /api/probeinterface/collectorlease", a.leaseRequest)
	mux.HandleFunc("POST /api/probeinterface/collectorroute", a.configureRoute)
	mux.HandleFunc("GET /api/probeinterface/collectorroute", a.configureRoute)

	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		r.URL.Path = strings.ToLower(r.URL.Path)

		// Аутентификация по общему ключу — включается, когда задан Auth:ApiKey.
		if a.cfg.ApiKey != "" && r.Header.Get("X-Api-Key") != a.cfg.ApiKey {
			http.Error(w, "Недопустимый ключ API", http.StatusUnauthorized)
			return
		}
		if r.URL.Path != "/api/probeinterface/probestate" {
			a.tracker.Mark()
		}
		mux.ServeHTTP(w, r)
	})
}

// writeJSON сериализует ответ в JSON (camelCase — как ожидает сервер).
func writeJSON(w http.ResponseWriter, value any) {
	w.Header().Set("Content-Type", "application/json; charset=utf-8")
	_ = json.NewEncoder(w).Encode(value)
}

// queryParam читает параметр строки запроса без учёта регистра имени:
// ASP.NET сопоставляет query-параметры регистронезависимо, и сервер шлёт,
// например, «RequestInfo=…» — Go-проба обязана понимать любой регистр.
func queryParam(r *http.Request, name string) string {
	for key, values := range r.URL.Query() {
		if strings.EqualFold(key, name) && len(values) > 0 {
			return values[0]
		}
	}
	return ""
}

// checkIn возвращает паспорт пробы: адреса, имя хоста, версию.
func (a *apiServer) checkIn(w http.ResponseWriter, r *http.Request) {
	requestInfo := queryParam(r, "requestInfo")
	logHTTP.Debug("Запрошен паспорт пробы", "версия_пробы", probeVersion)

	ip, mac, ifaceName := firstInterface()
	host, _ := os.Hostname()
	writeJSON(w, Identify{
		IPAddress:   ip,
		HostName:    host,
		MacAddress:  mac,
		Title:       ifaceName,
		Description: ifaceName,
		RequestInfo: requestInfo,
		Version:     probeVersion,
	})
}

// setJobs принимает изменившиеся задачи и сливает их в реестр.
func (a *apiServer) setJobs(w http.ResponseWriter, r *http.Request) {
	var jobs []TaskInfo
	if err := json.NewDecoder(r.Body).Decode(&jobs); err != nil {
		http.Error(w, "Некорректное тело запроса: "+err.Error(), http.StatusBadRequest)
		return
	}
	for i := range jobs {
		job := &jobs[i]
		if job.Type != TypeRepeater || job.Delete {
			job.DeliveryId = ""
		} else if job.DeliveryId != "" {
			job.DeliveryId = normalizeDeliveryID(job.DeliveryId)
			if job.DeliveryId == "" {
				http.Error(w, "Некорректный deliveryId", http.StatusBadRequest)
				return
			}
		}
	}
	a.lease.mu.Lock()
	defer a.lease.mu.Unlock()
	versioned := r.Header.Get("X-Twamp-Route-Revision") != "" || r.Header.Get("If-Match") != ""
	if len(a.lease.route.Members) == 0 && (versioned || a.lease.route.Revision != 0 && slices.ContainsFunc(jobs, func(job TaskInfo) bool { return !job.Delete })) {
		http.Error(w, "assignment removed; reopen configuration from a collector", http.StatusConflict)
		return
	}
	ordered := len(a.lease.route.Members) > 0 && (versioned || slices.ContainsFunc(jobs, func(job TaskInfo) bool { return job.Type != TypeRepeater }))
	var write scheduleWrite
	if ordered {
		tag := scheduleTag(a.tasks.AllTasks())
		write = scheduleWrite{before: r.Header.Get("If-Match"), changes: scheduleTag(slices.Clone(jobs))}
		if r.Header.Get("X-Twamp-Route-Revision") != strconv.FormatInt(a.lease.route.Revision, 10) || write.before == "" {
			http.Error(w, "schedule changed; reopen configuration from a collector", http.StatusConflict)
			return
		}
		if write.before != tag {
			write.after = tag
			if a.lastScheduleWrite != write {
				http.Error(w, "schedule changed; reopen configuration from a collector", http.StatusConflict)
				return
			}
			jobs = nil // Retry persistence without starting the same jobs twice.
		}
	}
	err := a.tasks.MergeJobs(jobs)
	if ordered {
		write.after = scheduleTag(a.tasks.AllTasks())
		a.lastScheduleWrite = write
		w.Header().Set("ETag", write.after)
	}
	if err != nil {
		logHTTP.Error("Не удалось сохранить изменения расписания", "изменений", len(jobs), "ошибка", err)
		http.Error(w, "Не удалось сохранить расписание", http.StatusServiceUnavailable)
		return
	}
	if len(jobs) > 0 {
		logHTTP.Info("Изменения расписания сохранены", "изменений", len(jobs))
	}
	w.WriteHeader(http.StatusOK)
}

// A stable tag survives a reboot and detects writes made by another configurator.
func scheduleTag(tasks []TaskInfo) string {
	slices.SortFunc(tasks, func(a, b TaskInfo) int { return cmp.Compare(a.Id, b.Id) })
	data, _ := json.Marshal(tasks)
	return fmt.Sprintf("\"%x\"", sha256.Sum256(data))
}

// taskIds возвращает идентификаторы задач по расписанию (для сверки).
func (a *apiServer) taskIds(w http.ResponseWriter, _ *http.Request) {
	writeJSON(w, a.tasks.KnownTaskIds())
}

// tasksFull возвращает полные определения задач по расписанию (для восстановления
// сервера после потери данных).
func (a *apiServer) tasksFull(w http.ResponseWriter, _ *http.Request) {
	tasks := a.tasks.AllTasks()
	if tasks == nil {
		tasks = []TaskInfo{}
	}
	w.Header().Set("ETag", scheduleTag(tasks))
	writeJSON(w, tasks)
}

// taskStatus возвращает состояние выполнения задач с фильтрами и пагинацией.
func (a *apiServer) taskStatus(w http.ResponseWriter, r *http.Request) {
	skip, _ := strconv.Atoi(queryParam(r, "skip"))
	take, err := strconv.Atoi(queryParam(r, "take"))
	if err != nil || take <= 0 {
		take = 100
	}
	take = min(take, 500) // встроенный min — Go 1.21
	title := queryParam(r, "title")
	outcome := queryParam(r, "outcome")

	all := a.runReg.GetAll()
	filtered := make([]TaskRunInfo, 0, len(all))
	for _, t := range all {
		if title != "" && !strings.Contains(strings.ToLower(t.Title), strings.ToLower(title)) {
			continue
		}
		if outcome != "" {
			isRunning := strings.EqualFold(outcome, "Running") && t.Running > 0
			if !isRunning && !strings.EqualFold(string(t.LastOutcome), outcome) {
				continue
			}
		}
		filtered = append(filtered, t)
	}

	// Сначала выполняющиеся и проблемные, затем по названию.
	// slices.SortFunc + cmp.Compare — Go 1.21.
	bad := func(o RunOutcome) int {
		if o == OutcomeExitCodeError || o == OutcomeStartFailed || o == OutcomeTimedOut {
			return 1
		}
		return 0
	}
	slices.SortFunc(filtered, func(x, y TaskRunInfo) int {
		if c := cmp.Compare(y.Running, x.Running); c != 0 {
			return c
		}
		if c := cmp.Compare(bad(y.LastOutcome), bad(x.LastOutcome)); c != 0 {
			return c
		}
		return strings.Compare(strings.ToLower(x.Title), strings.ToLower(y.Title))
	})

	skip = min(max(skip, 0), len(filtered)) // встроенные min/max — Go 1.21
	end := min(skip+take, len(filtered))
	writeJSON(w, map[string]any{"total": len(filtered), "items": filtered[skip:end]})
}

// checkData выдаёт пачку результатов длинным опросом (до 30 секунд).
func (a *apiServer) checkData(w http.ResponseWriter, r *http.Request) {
	a.lease.mu.Lock()
	allowed := a.allowDelivery(w, r)
	a.lease.mu.Unlock()
	if !allowed {
		return
	}
	batch, err := a.results.readBatch(30 * time.Second)
	if err != nil {
		logResults.Error("Не удалось прочитать пачку из results.db", "ошибка", err)
		http.Error(w, err.Error(), http.StatusServiceUnavailable)
		return
	}
	a.lease.mu.Lock()
	allowed = a.allowDelivery(w, r)
	owner := a.lease.owner
	a.lease.mu.Unlock()
	if allowed {
		if len(batch.Items) > 0 {
			logResults.Debug("Пачка подготовлена к выдаче", "съёмник", owner, "пачка", batch.BatchId, "результатов", len(batch.Items))
		}
		writeJSON(w, batch)
	}
}

// confirmData подтверждает запись пачки сервером — проба удаляет её.
func (a *apiServer) confirmData(w http.ResponseWriter, r *http.Request) {
	a.lease.mu.Lock()
	defer a.lease.mu.Unlock()
	if !a.allowDelivery(w, r) {
		return
	}
	if r.Header.Get("X-Twamp-Commit") != "clickhouse" || (a.cfg.RequireQuorumAck && r.Header.Get("X-Twamp-Quorum") != "2") {
		http.Error(w, "ClickHouse commit required", http.StatusPreconditionRequired)
		return
	}
	batchId := queryParam(r, "batchId")
	collector := ""
	if a.lease.valid(r.Header.Get(leaseHeader), time.Now()) {
		collector = a.lease.owner
	}
	confirmed, err := a.results.confirm(strings.ToLower(batchId), collector)
	if err != nil {
		logResults.Error("Не удалось сохранить подтверждение в results.db", "съёмник", collector, "пачка", batchId, "ошибка", err)
		http.Error(w, err.Error(), http.StatusServiceUnavailable)
		return
	}
	if confirmed {
		if !a.hasLoggedAck || collector != a.loggedAckOwner {
			logResults.Info("Подтверждено получение данных съёмником", "съёмник", collector, "пачка", batchId)
			a.hasLoggedAck, a.loggedAckOwner = true, collector
		} else {
			logResults.Debug("Пачка подтверждена", "съёмник", collector, "пачка", batchId)
		}
	}
	writeJSON(w, confirmed)
}

// The queue is sampled even when there are no collectors calling the probe.
func (a *apiServer) logDeliveryState(ctx context.Context) {
	ticker := time.NewTicker(time.Minute)
	defer ticker.Stop()
	previousCount, previousBatch := -1, ""
	for {
		count, ack, err := a.results.deliveryState()
		a.lease.mu.Lock()
		owner := "нет"
		if a.lease.valid(a.lease.token, time.Now()) {
			owner = a.lease.owner
		}
		a.lease.mu.Unlock()
		if err != nil {
			logResults.Warn("Не удалось прочитать состояние очереди", "ошибка", err)
		} else {
			batch := ""
			fields := []any{"ожидают_подтверждения", count, "владелец", owner}
			if ack != nil {
				batch = ack.Batch
				fields = append(fields, "последняя_пачка", batch, "подтверждена", ack.At, "результатов_в_пачке", ack.Results)
			}
			if count > 0 && previousCount > 0 && batch == previousBatch {
				logResults.Warn("Очередь не получает подтверждений за минуту", fields...)
			} else if count != previousCount || batch != previousBatch {
				logResults.Info("Состояние очереди results.db", fields...)
			}
			previousCount, previousBatch = count, batch
		}
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
		}
	}
}

// firstInterface возвращает адрес, MAC и имя первого активного не-loopback интерфейса.
func firstInterface() (ip, mac, name string) {
	ip, mac, name = "0.0.0.0", "00:00:00:00:00:00", ""
	ifaces, err := net.Interfaces()
	if err != nil {
		return
	}
	for _, iface := range ifaces {
		if iface.Flags&net.FlagUp == 0 || iface.Flags&net.FlagLoopback != 0 {
			continue
		}
		addrs, err := iface.Addrs()
		if err != nil {
			continue
		}
		for _, addr := range addrs {
			ipNet, ok := addr.(*net.IPNet)
			if !ok || ipNet.IP.To4() == nil {
				continue
			}
			return ipNet.IP.String(), iface.HardwareAddr.String(), iface.Name
		}
	}
	return
}

// ProbeState — текущее состояние пробы для веб-интерфейса сервера.
//
// Отвечает на вопросы, которые иначе видны только в журнале самой пробы:
// каким путём идут замеры (встроенный зонд или внешняя утилита), сколько их
// сейчас и упирается ли проба в предел или в порты.
type ProbeState struct {
	Version string `json:"version"`

	// Замеры: текущий предел, сколько идёт и потолок из настройки.
	Running     int `json:"running"`
	Limit       int `json:"limit"`
	MaxParallel int `json:"maxParallel"`

	// Каким путём выполняются режимы: true — встроенным зондом, без процесса.
	TwampEmbedded  bool `json:"twampEmbedded"`
	TwampyEmbedded bool `json:"twampyEmbedded"`

	// Пул локальных портов (диапазон пуст — порты выбирает ядро).
	PortRange string `json:"portRange"`
	PortsFree int    `json:"portsFree"`
	// Из свободных — те, что отлёживаются после аренды: их выдадут только под
	// нагрузкой. Растущее portsHurried означает, что отлежаться они не успевают.
	PortsCooling int `json:"portsCooling"`
	PortsTaken   int `json:"portsTaken"`
	PortsBanned  int `json:"portsBanned"`
	PortsWaited  int `json:"portsWaited"`
	PortsHurried int `json:"portsHurried"`
	// Номера считаются по каждому локальному адресу отдельно, поэтому ёмкость —
	// это диапазон, умноженный на число адресов, с которых шли замеры.
	PortsAddresses int `json:"portsAddresses"`
	PortsCapacity  int `json:"portsCapacity"`

	// Очереди.
	QueueCapacity  int        `json:"queueCapacity"`
	PendingResults int        `json:"pendingResults"`
	LastAck        *batchAck  `json:"lastAck,omitempty"`
	Owner          string     `json:"owner"`
	Ordered        bool       `json:"ordered"`
	TaskInfoBytes  *int64     `json:"taskInfoBytes"`
	ResultsDBBytes *int64     `json:"resultsDbBytes"`
	Disk           *diskSpace `json:"disk"`
}

// probeState отдаёт снимок состояния пробы.
func (a *apiServer) probeState(w http.ResponseWriter, r *http.Request) {
	state := ProbeState{
		Version:        probeVersion,
		Running:        a.limiter.InFlight(),
		Limit:          a.limiter.Limit(),
		MaxParallel:    a.cfg.MaxParallel,
		TwampEmbedded:  a.cfg.TwampEmbedded,
		TwampyEmbedded: a.cfg.TwampyEmbedded,
		QueueCapacity:  a.cfg.QueueCapacity,
		TaskInfoBytes:  fileBytes(a.tasks.file),
		ResultsDBBytes: fileBytes(a.results.path),
		Disk:           dataDisk(filepath.Dir(a.results.path)),
	}
	a.lease.mu.Lock()
	state.Ordered = len(a.lease.route.Members) > 0
	if a.lease.valid(a.lease.token, time.Now()) {
		state.Owner = a.lease.owner
	}
	a.lease.mu.Unlock()
	var err error
	state.PendingResults, state.LastAck, err = a.results.deliveryState()
	if err != nil {
		http.Error(w, "Не удалось прочитать состояние очереди", http.StatusServiceUnavailable)
		return
	}

	if from, to := a.ports.Range(); from > 0 {
		state.PortRange = fmt.Sprintf("%d-%d", from, to)
		pool := a.ports.Stats()
		state.PortsFree, state.PortsTaken = pool.Free, pool.Taken
		state.PortsBanned, state.PortsWaited = pool.Banned, pool.Waited
		state.PortsCooling, state.PortsHurried = pool.Cooling, pool.Hurried
		state.PortsAddresses, state.PortsCapacity = pool.Addresses, pool.Capacity
	}

	writeJSON(w, state)
}
