// Реестр задач по расписанию + cron-планирование — аналог C# Worker и CronExecuter.
//
// Сервер присылает только изменения (MergeJobs): новые задачи добавляются,
// существующие обновляются, помеченные Delete — удаляются. Разовые задачи
// (Repeater) не входят в реестр расписаний. При наличии deliveryId они
// сохраняются во входящей очереди. Реестр расписаний переживает перезапуск
// (TaskInfo.json). Каждая задача планируется таймером на момент
// следующего срабатывания cron-выражения; по срабатыванию задача уходит
// в очередь диспетчера, и сразу планируется следующий запуск.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"maps"
	"os"
	"slices"
	"sync"
	"time"

	"github.com/robfig/cron/v3"
)

// tasksFileName — файл с сохранённым реестром задач по расписанию.
const tasksFileName = "TaskInfo.json"

// cronStandard разбирает классические 5-польные cron-выражения.
var cronStandard = cron.NewParser(
	cron.Minute | cron.Hour | cron.Dom | cron.Month | cron.Dow)

// cronWithSeconds разбирает 6-польные выражения с секундами.
var cronWithSeconds = cron.NewParser(
	cron.Second | cron.Minute | cron.Hour | cron.Dom | cron.Month | cron.Dow)

// scheduledTask — одна задача по расписанию с её таймером.
type scheduledTask struct {
	task  *TaskInfo
	timer *time.Timer
}

// Enqueuer — приёмник задач на выполнение (реализуется диспетчером;
// в тестах подменяется заглушкой).
type Enqueuer interface {
	Enqueue(task *TaskInfo)
}

// TaskRegistry — реестр задач по расписанию.
type TaskRegistry struct {
	dirty          bool
	file           string
	mu             sync.Mutex
	tasks          map[string]*scheduledTask
	dispatcher     Enqueuer
	registry       *RunRegistry
	cancels        *RunCancelRegistry // чтобы оборвать выполнение удалённой задачи
	inbox          *ResultStore
	commandWake    chan struct{}
	pendingBlocked bool
}

// NewTaskRegistry создаёт пустой реестр.
func NewTaskRegistry(file string, dispatcher Enqueuer, registry *RunRegistry, cancels *RunCancelRegistry, inbox *ResultStore) *TaskRegistry {
	return &TaskRegistry{file: file, tasks: map[string]*scheduledTask{}, dispatcher: dispatcher,
		registry: registry, cancels: cancels, inbox: inbox, commandWake: make(chan struct{}, 1)}
}

// Load восстанавливает реестр из TaskInfo.json после перезапуска.
func (r *TaskRegistry) Load() {
	data, err := os.ReadFile(r.file)
	if err != nil {
		return // файла нет — чистая проба, задачи дошлёт сверка сервера
	}
	var saved []TaskInfo
	if err := json.Unmarshal(data, &saved); err != nil {
		logRegistry.Error("Не удалось загрузить реестр задач", "файл", r.file, "ошибка", err)
		return
	}
	r.MergeJobs(saved)
	logRegistry.Info("Реестр задач восстановлен с диска", "файл", r.file, "задач", len(saved))
}

// MergeJobs применяет инкрементальные изменения задач (добавить/обновить/удалить).
func (r *TaskRegistry) MergeJobs(jobs []TaskInfo) error {
	r.mu.Lock()
	defer r.mu.Unlock()

	if r.pendingBlocked {
		return errors.New("ожидает очистка входящих команд")
	}
	if r.inbox != nil {
		if err := r.inbox.acceptCommands(jobs); err != nil {
			return err
		}
	}
	changed := false
	for i := range jobs {
		changed = r.mergeOne(&jobs[i]) || changed
	}
	if changed || r.dirty {
		err := r.persist()
		r.dirty = err != nil
		return err
	}
	return nil
}

// mergeOne применяет одну задачу; вызывается под mu. Возвращает «реестр изменился».
func (r *TaskRegistry) mergeOne(item *TaskInfo) bool {
	// Удаление обрывает всё выполнение, включая очередь и ожидание ресурсов.
	// Разовые задачи отменяем по тому же идентификатору, что и плановые.
	stopped := 0
	if item.Delete {
		stopped = r.cancels.CancelTask(item.Id)
		r.registry.Remove(item.Id)
	}

	// Разовые команды с квитанциями уже приняты на диск. Диспетчер возьмёт
	// их, как только позволит очередь. Старый формат передаём сразу.
	if item.Type == TypeRepeater {
		if !item.Delete && item.DeliveryId != "" {
			select {
			case r.commandWake <- struct{}{}:
			default:
			}
		} else if !item.Delete {
			r.dispatcher.Enqueue(item)
		} else if stopped > 0 {
			logRegistry.Info("Разовая задача удалена — выполнение прервано",
				"задача", item.Id, "название", item.Title, "оборвано_запусков", stopped)
		}
		return false
	}

	// Задача по расписанию, помеченная на удаление.
	if item.Delete {
		entry, ok := r.tasks[item.Id]
		if !ok {
			// В реестре её уже нет, но выполнение мы прервали — это главное.
			return false
		}
		if entry.timer != nil {
			entry.timer.Stop()
		}
		delete(r.tasks, item.Id)
		logRegistry.Info("Задача удалена", "задача", item.Id, "название", item.Title,
			"оборвано_запусков", stopped)
		return true
	}

	// У каждого обновления свой entry: остановленный таймер может уже
	// ждать mutex, поэтому callback должен проверить версию расписания.
	previous := r.tasks[item.Id]
	if previous != nil && previous.timer != nil {
		previous.timer.Stop()
	}
	entry := &scheduledTask{task: item}
	r.tasks[item.Id] = entry
	r.scheduleNext(entry)
	logRegistry.Debug("Расписание задачи применено", "задача", item.Id, "название", item.Title,
		"режим", item.Mode, "узел", item.EndNode, "расписание", item.CronExpression)
	return true
}

func (r *TaskRegistry) runCommands(ctx context.Context) {
	retry := time.NewTicker(time.Second)
	defer retry.Stop()
	for ctx.Err() == nil {
		if err := r.enqueuePending(); err != nil {
			logRegistry.Error("Не удалось поставить принятое задание в очередь", "ошибка", err)
		}
		select {
		case <-ctx.Done():
			return
		case <-r.commandWake:
		case <-retry.C:
		}
	}
}

func (r *TaskRegistry) enqueuePending() error {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.pendingBlocked {
		if err := r.inbox.discardCommands(); err != nil {
			return err
		}
		r.pendingBlocked = false
	}
	tasks, err := r.inbox.pendingCommands()
	if err != nil {
		return err
	}
	for i := range tasks {
		r.dispatcher.Enqueue(&tasks[i])
	}
	return nil
}

// scheduleNext планирует следующий запуск задачи; вызывается под mu.
func (r *TaskRegistry) scheduleNext(entry *scheduledTask) {
	task := entry.task

	parser := cronStandard
	if task.CronWithSeconds {
		parser = cronWithSeconds
	}
	schedule, err := parser.Parse(task.CronExpression)
	if err != nil {
		logRegistry.Error("Некорректное cron-выражение — задача не будет запускаться",
			"задача", task.Id, "название", task.Title, "выражение", task.CronExpression, "ошибка", err)
		r.registry.SetNextRun(task.Id, task.Title, string(task.Mode), nil)
		return
	}

	now := time.Now()
	after := now
	if task.Start.After(now) {
		// cron.Next ищет строго следующее срабатывание. Граница Start включительна.
		after = task.Start.In(now.Location()).Add(-time.Nanosecond)
	}
	next := schedule.Next(after)
	if next.IsZero() || !task.End.IsZero() && next.After(task.End.Time) {
		r.registry.SetNextRun(task.Id, task.Title, string(task.Mode), nil)
		return
	}

	// Фиксируем план в реестре статусов — оператор видит, когда следующий запуск.
	r.registry.SetNextRun(task.Id, task.Title, string(task.Mode), &next)

	entry.timer = time.AfterFunc(time.Until(next), func() { r.fire(entry) })
}

func (r *TaskRegistry) fire(entry *scheduledTask) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if r.tasks[entry.task.Id] != entry {
		return
	}
	r.dispatcher.Enqueue(entry.task)
	r.scheduleNext(entry)
}

// KnownTaskIds возвращает идентификаторы задач по расписанию (для сверки сервером).
func (r *TaskRegistry) KnownTaskIds() []string {
	r.mu.Lock()
	defer r.mu.Unlock()
	// Итератор ключей + сборка в срез — Go 1.23. Пустой результат обязан быть
	// «[]», а не «null»: сервер разворачивает ответ в HashSet без проверки на null.
	ids := slices.Collect(maps.Keys(r.tasks))
	if ids == nil {
		ids = []string{}
	}
	return ids
}

// AllTasks возвращает полные определения задач по расписанию, которые держит проба.
// Сервер забирает их для восстановления своей БД после потери данных.
func (r *TaskRegistry) AllTasks() []TaskInfo {
	r.mu.Lock()
	defer r.mu.Unlock()
	all := make([]TaskInfo, 0, len(r.tasks))
	for _, entry := range r.tasks {
		all = append(all, *entry.task)
	}
	return all
}

// ClearAll останавливает и удаляет ВСЕ задачи по расписанию вместе с файлом реестра.
// Используется сторожем связи: сервер молчит дольше таймаута — проба считает себя
// удалённой. Возвращает число остановленных задач и ошибку дисковой очистки.
func (r *TaskRegistry) ClearAll() (int, error) {
	r.mu.Lock()
	defer r.mu.Unlock()

	count := len(r.tasks)
	var inboxErr error
	if r.inbox != nil {
		inboxErr = r.inbox.discardCommands()
		r.pendingBlocked = inboxErr != nil
	}
	if stopped := r.cancels.CancelAll(); stopped > 0 {
		logRegistry.Info("Оборваны запуски", "запусков", stopped)
	}
	for id, entry := range r.tasks {
		if entry.timer != nil {
			entry.timer.Stop()
		}
		delete(r.tasks, id)
		r.registry.Remove(id)
	}
	removeErr := os.Remove(r.file)
	if errors.Is(removeErr, os.ErrNotExist) {
		removeErr = nil
	}
	r.dirty = removeErr != nil
	return count, errors.Join(inboxErr, removeErr)
}

// persist сохраняет реестр на диск; вызывается под mu.
func (r *TaskRegistry) persist() error {
	all := make([]TaskInfo, 0, len(r.tasks))
	for _, entry := range r.tasks {
		all = append(all, *entry.task)
	}
	data, err := json.Marshal(all)
	if err != nil {
		logRegistry.Error("Не удалось сериализовать реестр задач", "ошибка", err)
		return err
	}
	tmp := r.file + ".tmp"
	f, err := os.OpenFile(tmp, os.O_CREATE|os.O_TRUNC|os.O_WRONLY, 0o644)
	if err != nil {
		return err
	}
	if _, err = f.Write(data); err == nil {
		err = f.Sync()
	}
	closeErr := f.Close()
	if err != nil {
		return err
	}
	if closeErr != nil {
		return closeErr
	}
	return os.Rename(tmp, r.file)
}
