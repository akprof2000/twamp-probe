// Тесты реестра задач: инкрементальное слияние, сверка, очистка сторожем.
package main

import (
	"errors"
	"os"
	"path/filepath"
	"testing"
	"time"
)

// fakeEnqueuer — заглушка диспетчера: копит поставленные в очередь задачи.
type fakeEnqueuer struct{ enqueued []*TaskInfo }

func (f *fakeEnqueuer) Enqueue(task *TaskInfo) { f.enqueued = append(f.enqueued, task) }

// newTestRegistry — реестр во временном каталоге (не трогает рабочие файлы).
func newTestRegistry(t *testing.T) (*TaskRegistry, *fakeEnqueuer) {
	t.Helper()
	sink := &fakeEnqueuer{}
	return NewTaskRegistry(filepath.Join(t.TempDir(), tasksFileName), sink, NewRunRegistry(), NewRunCancelRegistry(), nil), sink
}

func schedulerTask(id string) TaskInfo {
	return TaskInfo{
		Id: id, Title: "t-" + id, Type: TypeScheduler, Mode: ModeWinPing,
		CronExpression: "*/5 * * * *",
	}
}

// Добавление и удаление задач по расписанию отражаются в KnownTaskIds и в файле реестра.
func TestRegistry_MergeAddAndDelete(t *testing.T) {
	reg, _ := newTestRegistry(t)

	reg.MergeJobs([]TaskInfo{schedulerTask("a"), schedulerTask("b")})
	if ids := reg.KnownTaskIds(); len(ids) != 2 {
		t.Fatalf("ожидалось 2 задачи, получено %d", len(ids))
	}
	if _, err := os.Stat(reg.file); err != nil {
		t.Errorf("реестр должен сохраниться в %s: %v", tasksFileName, err)
	}

	del := schedulerTask("a")
	del.Delete = true
	reg.MergeJobs([]TaskInfo{del})
	ids := reg.KnownTaskIds()
	if len(ids) != 1 || ids[0] != "b" {
		t.Errorf("после удаления должна остаться только «b», получено %v", ids)
	}
}

// Разовая задача уходит в очередь и в реестре не хранится.
func TestRegistry_RepeaterGoesToQueue(t *testing.T) {
	reg, sink := newTestRegistry(t)

	task := schedulerTask("r")
	task.Type = TypeRepeater
	reg.MergeJobs([]TaskInfo{task})

	if len(sink.enqueued) != 1 {
		t.Fatalf("разовая задача должна попасть в очередь, получено %d", len(sink.enqueued))
	}
	if len(reg.KnownTaskIds()) != 0 {
		t.Error("разовая задача не должна храниться в реестре")
	}
}

// AllTasks отдаёт полные определения задач (для восстановления сервера).
func TestRegistry_AllTasksFullDefinitions(t *testing.T) {
	reg, _ := newTestRegistry(t)

	task := schedulerTask("x")
	task.Title = "восстанавливаемая"
	task.EndNode = "10.0.0.7:5018"
	reg.MergeJobs([]TaskInfo{task})

	all := reg.AllTasks()
	if len(all) != 1 {
		t.Fatalf("ожидалась 1 задача, получено %d", len(all))
	}
	if all[0].Id != "x" || all[0].Title != "восстанавливаемая" || all[0].EndNode != "10.0.0.7:5018" {
		t.Errorf("неполное определение задачи: %+v", all[0])
	}
}

// Пустой реестр отдаёт «[]», а не null, — сервер не проверяет ответ на null.
func TestRegistry_EmptyIdsNotNil(t *testing.T) {
	reg, _ := newTestRegistry(t)
	if ids := reg.KnownTaskIds(); ids == nil {
		t.Error("KnownTaskIds обязан вернуть пустой срез, а не nil")
	}
}

// ClearAll (сторож связи) останавливает всё и удаляет файл реестра.
func TestRegistry_ClearAll(t *testing.T) {
	reg, _ := newTestRegistry(t)

	reg.MergeJobs([]TaskInfo{schedulerTask("a"), schedulerTask("b")})
	if stopped, err := reg.ClearAll(); stopped != 2 || err != nil {
		t.Errorf("ожидалось 2 остановленных задачи без ошибки, получено %d, %v", stopped, err)
	}
	if len(reg.KnownTaskIds()) != 0 {
		t.Error("после ClearAll реестр должен быть пуст")
	}
	if _, err := os.Stat(reg.file); !os.IsNotExist(err) {
		t.Error("файл реестра должен быть удалён")
	}
}

func TestRegistry_ClearAllReturnsRegistryRemovalError(t *testing.T) {
	reg, _ := newTestRegistry(t)
	blockingFile := blockRegistryRemoval(t, reg)
	_, err := reg.ClearAll()
	var pathErr *os.PathError
	if !errors.As(err, &pathErr) || pathErr.Op != "remove" || pathErr.Path != reg.file {
		t.Fatalf("expected the remove error for %s, got %v", reg.file, err)
	}
	if err := os.Remove(blockingFile); err != nil {
		t.Fatal(err)
	}
	for range 2 {
		if _, err := reg.ClearAll(); err != nil {
			t.Fatalf("cleanup retry should succeed even if the path is already absent: %v", err)
		}
	}
}

func blockRegistryRemoval(t *testing.T, reg *TaskRegistry) string {
	t.Helper()
	if err := os.Mkdir(reg.file, 0o700); err != nil {
		t.Fatal(err)
	}
	blockingFile := filepath.Join(reg.file, "blocker")
	if err := os.WriteFile(blockingFile, nil, 0o600); err != nil {
		t.Fatal(err)
	}
	return blockingFile
}

func TestRegistry_RespectsFutureStart(t *testing.T) {
	reg, _ := newTestRegistry(t)
	t.Cleanup(func() { reg.ClearAll() })
	start := time.Now().Add(2 * time.Hour).Truncate(time.Second)
	task := schedulerTask("future")
	task.CronExpression = "* * * * * *"
	task.CronWithSeconds = true
	task.Start = CsTime{start}
	task.End = CsTime{start}
	if err := reg.MergeJobs([]TaskInfo{task}); err != nil {
		t.Fatal(err)
	}
	status := reg.registry.GetAll()[0]
	if status.NextRun == nil || !status.NextRun.Equal(start) {
		t.Fatalf("next run = %v, want %v", status.NextRun, start)
	}

	task.Start = CsTime{start.Add(time.Second)}
	if err := reg.MergeJobs([]TaskInfo{task}); err != nil {
		t.Fatal(err)
	}
	if next := reg.registry.GetAll()[0].NextRun; next != nil {
		t.Fatalf("next run = %v, want no run outside the schedule window", next)
	}
}

func TestRegistry_StaleCallbackDoesNotEnqueueOrReschedule(t *testing.T) {
	reg, sink := newTestRegistry(t)
	t.Cleanup(func() { reg.ClearAll() })
	task := schedulerTask("change")
	task.Start = CsTime{time.Now().Add(time.Hour)}
	if err := reg.MergeJobs([]TaskInfo{task}); err != nil {
		t.Fatal(err)
	}
	stale := reg.tasks[task.Id]
	task.Title = "updated"
	if err := reg.MergeJobs([]TaskInfo{task}); err != nil {
		t.Fatal(err)
	}
	currentTimer := reg.tasks[task.Id].timer
	reg.fire(stale)
	if len(sink.enqueued) != 0 || reg.tasks[task.Id].timer != currentTimer {
		t.Fatal("superseded callback enqueued a run or replaced the current timer")
	}
	stale = reg.tasks[task.Id]
	task.Delete = true
	if err := reg.MergeJobs([]TaskInfo{task}); err != nil {
		t.Fatal(err)
	}
	reg.fire(stale)
	if len(sink.enqueued) != 0 || len(reg.KnownTaskIds()) != 0 {
		t.Fatal("callback enqueued or recreated a deleted task")
	}
}
