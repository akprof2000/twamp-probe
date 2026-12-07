package main

import (
	"bytes"
	"context"
	"encoding/json"
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

func openInboxForTest(t *testing.T, dir string) *ResultStore {
	t.Helper()
	store, err := OpenResultStore(dir, 100)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(store.Close)
	return store
}

func commandForTest() TaskInfo {
	task := probeTask("run-once")
	task.Type = TypeRepeater
	task.DeliveryId = NewGuid()
	return *task
}

func postCommandForTest(t *testing.T, tasks *TaskRegistry, command TaskInfo) int {
	t.Helper()
	body, err := json.Marshal([]TaskInfo{command})
	if err != nil {
		t.Fatal(err)
	}
	a := apiServer{tasks: tasks}
	response := httptest.NewRecorder()
	a.setJobs(response, httptest.NewRequest(http.MethodPost, "/api/probeinterface/setjobs", bytes.NewReader(body)))
	return response.Code
}

func claimCommandForTest(t *testing.T, store *ResultStore, task TaskInfo) {
	t.Helper()
	if claimed, err := store.claimCommand(context.Background(), task.DeliveryId); err != nil || !claimed {
		t.Fatalf("claim=%v err=%v", claimed, err)
	}
}

func assertPendingCommands(t *testing.T, store *ResultStore, tasks ...TaskInfo) {
	t.Helper()
	got, err := store.pendingCommands()
	if err != nil || len(got) != len(tasks) {
		t.Fatalf("pending commands=%v err=%v, want %v", got, err, tasks)
	}
	for i, task := range tasks {
		if got[i].DeliveryId != task.DeliveryId {
			t.Fatalf("pending command %d=%s, want %s", i, got[i].DeliveryId, task.DeliveryId)
		}
	}
}

func TestCommandInbox_RestoresAcceptedCommandAfterHTTPResponse(t *testing.T) {
	dir := t.TempDir()
	task := commandForTest()
	store := openInboxForTest(t, dir)
	registry, cancels := NewRunRegistry(), NewRunCancelRegistry()
	tasks := NewTaskRegistry(filepath.Join(dir, tasksFileName), &fakeEnqueuer{}, registry, cancels, store)
	request := task
	request.DeliveryId = strings.ToUpper(task.DeliveryId)
	if status := postCommandForTest(t, tasks, request); status != http.StatusOK {
		t.Fatalf("acceptance status = %d", status)
	}
	store.Close() // Restart before the background dispatcher has queued the command.

	store = openInboxForTest(t, dir)
	if err := store.recoverCommands(); err != nil {
		t.Fatal(err)
	}
	assertPendingCommands(t, store, task)
	quick := "-n 1"
	if runtime.GOOS != "windows" {
		quick = "-c 1"
	}
	runner := NewProbeRunner(&Config{Ping: ProbeToolConfig{Name: "ping", Default: quick}}, store, registry, nil)
	ctx, cancel := context.WithCancel(context.Background())
	t.Cleanup(cancel)
	dispatcher := NewDispatcher(ctx, 1, 1, runner, registry, NewAdaptiveLimiter(1, 1, 1), cancels, store)
	tasks = NewTaskRegistry(filepath.Join(dir, tasksFileName), dispatcher, registry, cancels, store)
	go tasks.runCommands(ctx)
	batch := store.TakeBatch(3 * time.Second)
	if len(batch.Items) != 1 || batch.Items[0].TaskId != task.Id || batch.Items[0].Outcome != string(OutcomeSuccess) {
		t.Fatalf("expected recovered execution result, got %+v", batch.Items)
	}
	waitUntilDispatchedTaskIsGone(t, dispatcher, &task)
	if status := postCommandForTest(t, tasks, task); status != http.StatusOK {
		t.Fatalf("retry status = %d", status)
	}
	assertPendingCommands(t, store)
	if len(registry.GetAll()) != 1 || registry.GetAll()[0].Executions != 1 {
		t.Fatalf("retry executed an already finished command: %+v", registry.GetAll())
	}
	request.DeliveryId = "invalid"
	if status := postCommandForTest(t, tasks, request); status != http.StatusBadRequest {
		t.Fatalf("invalid deliveryId status = %d", status)
	}
}

func TestCommandInbox_KeepsAcceptedCommandWhileDispatcherQueueIsFull(t *testing.T) {
	dir := t.TempDir()
	store := openInboxForTest(t, dir)
	registry, cancels := NewRunRegistry(), NewRunCancelRegistry()
	ctx, cancel := context.WithCancel(context.Background())
	t.Cleanup(cancel)
	dispatcher := NewDispatcher(ctx, 0, 1, nil, registry, NewAdaptiveLimiter(1, 1, 1), cancels, store)
	dispatcher.Enqueue(probeTask("filler"))
	tasks := NewTaskRegistry(filepath.Join(dir, tasksFileName), dispatcher, registry, cancels, store)
	task := commandForTest()
	if status := postCommandForTest(t, tasks, task); status != http.StatusOK {
		t.Fatalf("acceptance status = %d", status)
	}
	if err := tasks.enqueuePending(); err != nil {
		t.Fatal(err)
	}
	assertPendingCommands(t, store, task)
	(<-dispatcher.queue).finish()
	if err := tasks.enqueuePending(); err != nil {
		t.Fatal(err)
	}
	select {
	case queued := <-dispatcher.queue:
		defer queued.finish()
		if queued.task.DeliveryId != task.DeliveryId {
			t.Fatalf("queued delivery=%q, want %q", queued.task.DeliveryId, task.DeliveryId)
		}
	default:
		t.Fatal("accepted command did not move to the queue after space became available")
	}
}

func TestCommandInbox_RecoveryReportsIncompleteClaimAndPreservesCompletedResults(t *testing.T) {
	dir := t.TempDir()
	store := openInboxForTest(t, dir)
	interrupted, partial, complete := commandForTest(), commandForTest(), commandForTest()
	interrupted.Id = "interrupted"
	partial.Id = "partial"
	partial.EndNode = "first,second"
	complete.Id = "complete"
	complete.EndNode = "first,second"
	if err := store.acceptCommands([]TaskInfo{interrupted, partial, complete}); err != nil {
		t.Fatal(err)
	}
	claimCommandForTest(t, store, interrupted)
	claimCommandForTest(t, store, partial)
	claimCommandForTest(t, store, complete)
	for _, node := range splitNodes(complete.EndNode) {
		result := ActionData{ResultId: NewGuid(), TaskId: complete.Id, EndNode: node, Outcome: string(OutcomeSuccess)}
		if err := store.addRunResult(result, complete.DeliveryId, true); err != nil {
			t.Fatal(err)
		}
	}
	result := ActionData{ResultId: NewGuid(), TaskId: partial.Id, EndNode: "first", Outcome: string(OutcomeSuccess)}
	if err := store.addRunResult(result, partial.DeliveryId, true); err != nil {
		t.Fatal(err)
	}
	store.Close()

	store = openInboxForTest(t, dir)
	for range 2 {
		if err := store.recoverCommands(); err != nil {
			t.Fatal(err)
		}
	}
	if err := store.acceptCommands([]TaskInfo{interrupted, partial, complete}); err != nil {
		t.Fatal(err)
	}
	assertPendingCommands(t, store)
	batch := store.TakeBatch(time.Second)
	if len(batch.Items) != 5 {
		t.Fatalf("want three measurements and two interruptions, got %+v", batch.Items)
	}
	for _, result := range batch.Items[:2] {
		if result.TaskId != complete.Id || result.Outcome != string(OutcomeSuccess) {
			t.Fatalf("unexpected completed result %+v", result)
		}
	}
	if batch.Items[2].TaskId != partial.Id || batch.Items[2].Outcome != string(OutcomeSuccess) {
		t.Fatalf("partial progress was lost after restart: %+v", batch.Items[2])
	}
	for i, task := range []TaskInfo{interrupted, partial} {
		result := batch.Items[3+i]
		if result.TaskId != task.Id || result.Outcome != string(OutcomeExitCodeError) || !strings.Contains(result.ErrorConsole, "перезапустилась") {
			t.Fatalf("unexpected interruption result %+v", result)
		}
	}
}

func TestCommandInbox_DeletionRetainsReceiptsWithoutRerunning(t *testing.T) {
	store := openInboxForTest(t, t.TempDir())
	claimed, pending, next := commandForTest(), commandForTest(), commandForTest()
	if err := store.acceptCommands([]TaskInfo{claimed, pending}); err != nil {
		t.Fatal(err)
	}
	claimCommandForTest(t, store, claimed)
	deleted := TaskInfo{Id: claimed.Id, Type: TypeRepeater, Delete: true}
	if err := store.acceptCommands([]TaskInfo{deleted, claimed, pending, next}); err != nil {
		t.Fatal(err)
	}
	if err := store.addRunResult(ActionData{ResultId: NewGuid()}, claimed.DeliveryId, true); err != nil {
		t.Fatal(err)
	}
	if err := store.recoverCommands(); err != nil {
		t.Fatal(err)
	}
	assertPendingCommands(t, store, next)
	if count, _, err := store.deliveryState(); count != 0 || err != nil {
		t.Fatalf("a deleted claim produced a result: count=%d err=%v", count, err)
	}
}

func TestCommandInbox_ContinueIfErrorControlsRemainingMeasurements(t *testing.T) {
	for _, tc := range []struct {
		name               string
		continueAfterError bool
		want               int
	}{
		{name: "stop", want: 2},
		{name: "continue", continueAfterError: true, want: 12},
	} {
		t.Run(tc.name, func(t *testing.T) {
			runner, store, _ := newTestRunner(t, filepath.Join(t.TempDir(), "missing-probe"), "")
			task := commandForTest()
			task.Circles, task.Repeats = 2, 3
			task.EndNode = "127.0.0.1;127.0.0.2"
			task.ContinueIfError = tc.continueAfterError
			if err := store.acceptCommands([]TaskInfo{task}); err != nil {
				t.Fatal(err)
			}
			claimCommandForTest(t, store, task)
			runner.RunForNodes(context.Background(), &task)
			if err := store.recoverCommands(); err != nil {
				t.Fatal(err)
			}
			results := store.TakeBatch(time.Second).Items
			if len(results) != tc.want {
				t.Fatalf("persisted results = %d, want %d", len(results), tc.want)
			}
			for _, result := range results {
				if result.Outcome != string(OutcomeStartFailed) {
					t.Fatalf("expected a recorded measurement error, got %+v", result)
				}
			}
		})
	}
}
