// Реестр отмены запусков, включая задачи в очереди диспетчера.
package main

import (
	"context"
	"sync"
)

// RunCancelRegistry — активные запуски зондов по задачам.
type RunCancelRegistry struct {
	mu     sync.Mutex
	nextID uint64
	// задача → её активные запуски (идентификатор запуска → отмена)
	active map[string]map[uint64]context.CancelFunc
}

// NewRunCancelRegistry создаёт пустой реестр.
func NewRunCancelRegistry() *RunCancelRegistry {
	return &RunCancelRegistry{active: map[string]map[uint64]context.CancelFunc{}}
}

// Start регистрирует контекст на всё время запуска, от очереди до последнего замера.
func (r *RunCancelRegistry) Start(parent context.Context, taskId string) (context.Context, func()) {
	ctx, cancel := context.WithCancel(parent)
	r.mu.Lock()
	defer r.mu.Unlock()

	r.nextID++
	id := r.nextID
	runs, ok := r.active[taskId]
	if !ok {
		runs = map[uint64]context.CancelFunc{}
		r.active[taskId] = runs
	}
	runs[id] = cancel

	return ctx, func() {
		cancel()
		r.mu.Lock()
		defer r.mu.Unlock()
		if runs, ok := r.active[taskId]; ok {
			delete(runs, id)
			if len(runs) == 0 {
				delete(r.active, taskId)
			}
		}
	}
}

// CancelTask обрывает все активные запуски задачи. Возвращает, сколько оборвано.
func (r *RunCancelRegistry) CancelTask(taskId string) int {
	r.mu.Lock()
	runs := r.active[taskId]
	cancels := make([]context.CancelFunc, 0, len(runs))
	for _, cancel := range runs {
		cancels = append(cancels, cancel)
	}
	delete(r.active, taskId)
	r.mu.Unlock()

	// Отменяем вне замка: обработчики завершения тоже берут этот замок.
	for _, cancel := range cancels {
		cancel()
	}
	return len(cancels)
}

// CancelAll обрывает все активные запуски (проба считает себя удалённой).
// Возвращает, сколько запусков оборвано.
func (r *RunCancelRegistry) CancelAll() int {
	r.mu.Lock()
	cancels := []context.CancelFunc{}
	for _, runs := range r.active {
		for _, cancel := range runs {
			cancels = append(cancels, cancel)
		}
	}
	r.active = map[string]map[uint64]context.CancelFunc{}
	r.mu.Unlock()

	for _, cancel := range cancels {
		cancel()
	}
	return len(cancels)
}

// ActiveRuns возвращает число активных запусков задачи (для тестов и диагностики).
func (r *RunCancelRegistry) ActiveRuns(taskId string) int {
	r.mu.Lock()
	defer r.mu.Unlock()
	return len(r.active[taskId])
}
