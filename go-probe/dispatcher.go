// Диспетчер зондов: очередь задач + фиксированный пул воркеров — аналог C# ProbeDispatcher.
// Одновременно выполняется не более MaxParallel зондов, сколько бы задач ни поступило.
package main

import (
	"context"
	"fmt"
	"runtime/debug"
	"sync"
)

// Executor — исполнитель задачи. Диспетчеру нужен ровно один метод, поэтому он
// зависит от интерфейса, а не от конкретного ProbeRunner: так поведение очереди
// проверяется тестами без запуска настоящих процессов зондов.
type Executor interface {
	RunForNodes(ctx context.Context, task *TaskInfo)
}

// Dispatcher — очередь задач и пул воркеров с ограниченной параллельностью.
type Dispatcher struct {
	queue    chan *queuedRun
	runner   Executor
	registry *RunRegistry
	limiter  *AdaptiveLimiter // фактический предел: сжимается, когда кончается память
	cancels  *RunCancelRegistry
	inbox    *ResultStore
	ctx      context.Context

	// Задачи, которые сейчас в очереди или выполняются. Нужен, чтобы не ставить
	// задачу повторно, пока не завершился её предыдущий запуск: замер вроде
	// «twping -c 300» живёт минутами, а расписание может сработать раньше — иначе
	// запуски копятся и съедают память.
	active sync.Map // ключ — идентификатор задачи
}

type queuedRun struct {
	task   *TaskInfo
	ctx    context.Context
	finish func()
}

// NewDispatcher создаёт диспетчер и поднимает пул воркеров.
// queueCapacity — ёмкость очереди задач (Probe:QueueCapacity); это не та же
// величина, что размер выдаваемой съёмнику пачки (Probe:ResultBatchSize).
func NewDispatcher(ctx context.Context, workers, queueCapacity int, runner Executor,
	registry *RunRegistry, limiter *AdaptiveLimiter, cancels *RunCancelRegistry, inbox *ResultStore) *Dispatcher {

	if queueCapacity < 1 {
		queueCapacity = 1
	}
	d := &Dispatcher{
		// Ёмкость с запасом на массовую заливку: постановка задач не блокирует приём HTTP.
		queue:    make(chan *queuedRun, queueCapacity),
		runner:   runner,
		registry: registry,
		limiter:  limiter,
		cancels:  cancels,
		inbox:    inbox,
		ctx:      ctx,
	}
	for range workers { // range по числу — Go 1.22
		go d.workerLoop()
	}
	logDispatcher.Info("Пул воркеров запущен",
		"воркеров", workers, "ёмкость_очереди_задач", cap(d.queue))
	return d
}

// Enqueue ставит задачу в очередь на выполнение (не блокируя отправителя).
// Пока предыдущий запуск не завершился, новый не ставится в очередь.
// Команды с квитанцией остаются на диске до следующей попытки постановки.
func (d *Dispatcher) Enqueue(task *TaskInfo) {
	if d.ctx.Err() != nil {
		return
	}
	if _, busy := d.active.LoadOrStore(task.Id, struct{}{}); busy {
		if task.DeliveryId == "" {
			logDispatcher.Warn("Предыдущий запуск ещё не завершён — задача пропущена",
				"задача", task.Id, "название", task.Title, "узел", task.EndNode)
		}
		return
	}

	ctx, finish := d.cancels.Start(d.ctx, task.Id)
	select {
	case d.queue <- &queuedRun{task: task, ctx: ctx, finish: finish}:
	default:
		finish()
		d.active.Delete(task.Id) // в очередь не попала — держать пометку незачем
		if task.DeliveryId == "" {
			logDispatcher.Error("Очередь переполнена — задача пропущена",
				"задача", task.Id, "название", task.Title, "ёмкость_очереди_задач", cap(d.queue))
		}
	}
}

// runTask выполняет одну задачу и освобождает всё, что она заняла.
//
// Паника внутри зонда не должна уносить с собой службу. Замер идёт в общем
// процессе — и во встроенном режиме это код измерительной библиотеки, и в
// внешнем это разбор чужого вывода; ошибка в любом из них убила бы пробу
// целиком вместе с недоставленными результатами и всеми остальными задачами.
// Поэтому паника здесь превращается в запись в журнале: одна задача пропала,
// остальные продолжают работать.
func (d *Dispatcher) runTask(run *queuedRun) {
	task, ctx := run.task, run.ctx
	defer d.active.Delete(task.Id)
	defer run.finish()
	if !d.limiter.Acquire(ctx) {
		return
	}
	defer d.limiter.Release()

	if task.DeliveryId != "" {
		claimed, err := d.inbox.claimCommand(ctx, task.DeliveryId)
		if err != nil {
			logDispatcher.Error("Не удалось начать выполнение принятой команды", "задача", task.Id, "ошибка", err)
		}
		if !claimed {
			return
		}
	}
	if !d.registry.MarkStarted(ctx, task) {
		return
	}
	defer d.registry.MarkFinished(task.Id)
	defer func() {
		incomplete := "Разовая команда завершилась без всех результатов"
		if reason := recover(); reason != nil {
			logDispatcher.Error("Задача упала с паникой — остальные продолжают работу",
				"задача", task.Id, "название", task.Title, "узел", task.EndNode,
				"режим", task.Mode, "причина", reason,
				"стек", string(debug.Stack()))
			incomplete = fmt.Sprintf("Внутренняя ошибка зонда: %v", reason)
			d.registry.ReportOutcome(ctx, task.Id, OutcomeExitCodeError, nil, incomplete)
		}
		if task.DeliveryId != "" && ctx.Err() == nil {
			if err := d.inbox.finishCommand(task.DeliveryId, incomplete); err != nil {
				logDispatcher.Error("Не удалось сохранить завершение разовой команды", "задача", task.Id, "ошибка", err)
			}
		}
	}()

	d.runner.RunForNodes(ctx, task)
}

// workerLoop — рабочий цикл: берёт задачи из очереди и выполняет их.
func (d *Dispatcher) workerLoop() {
	for {
		select {
		case <-d.ctx.Done():
			return
		case run := <-d.queue:
			d.runTask(run)
		}
	}
}
