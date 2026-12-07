// Сторож связи с сервером — аналог C# ServerWatchdogService.
//
// Если сервер не обращался к пробе дольше Probe:ServerTimeoutHours часов
// (0 — сторож выключен), проба считает себя удалённой: останавливает все задачи
// по расписанию, удаляет реестр (TaskInfo.json). HTTP продолжает слушаться: если сервер вернётся,
// его фоновая сверка восстановит задачи автоматически.
package main

import (
	"context"
	"sync/atomic"
	"time"
)

// watchdogCheckInterval — период проверки сторожа.
const watchdogCheckInterval = 5 * time.Minute

// ContactTracker — потокобезопасная отметка последнего обращения сервера.
type ContactTracker struct {
	autonomous  atomic.Bool
	lastContact atomic.Int64 // UnixNano
}

// NewContactTracker создаёт трекер с отсчётом от запуска пробы.
func NewContactTracker() *ContactTracker {
	t := &ContactTracker{}
	t.Mark()
	return t
}

// Mark фиксирует обращение сервера (вызывается на каждый api-запрос).
func (t *ContactTracker) Mark() { t.lastContact.Store(time.Now().UnixNano()) }

// Last возвращает момент последнего обращения сервера.
func (t *ContactTracker) Last() time.Time { return time.Unix(0, t.lastContact.Load()) }

// RunWatchdog — цикл сторожа: молчание сервера дольше timeoutHours приводит
// к остановке всех задач (однократно до следующего контакта).
func RunWatchdog(ctx context.Context, timeoutHours int, tracker *ContactTracker,
	tasks *TaskRegistry) {

	if timeoutHours <= 0 {
		logWatchdog.Info("Сторож связи выключен (Probe:ServerTimeoutHours = 0)")
		return
	}
	logWatchdog.Info("Сторож связи запущен", "порог_молчания_ч", timeoutHours)

	timeout := time.Duration(timeoutHours) * time.Hour
	var lastCleared time.Time

	ticker := time.NewTicker(watchdogCheckInterval)
	defer ticker.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-ticker.C:
			lastCleared = checkWatchdog(time.Now(), lastCleared, timeout, tracker, tasks)
		}
	}
}

func checkWatchdog(now, lastCleared time.Time, timeout time.Duration, tracker *ContactTracker, tasks *TaskRegistry) time.Time {
	last := tracker.Last()
	if tracker.autonomous.Load() || !lastCleared.Before(last) || now.Sub(last) < timeout {
		return lastCleared
	}
	stopped, err := tasks.ClearAll()
	if err != nil {
		logWatchdog.Error("Не удалось завершить очистку после потери связи", "ошибка", err, "остановлено_задач", stopped)
		return lastCleared
	}
	logWatchdog.Warn("Сервер молчит дольше порога — проба считает себя удалённой, расписание снято",
		"последний_контакт", last.Format("02.01.2006 15:04"),
		"порог_ч", timeout.Hours(), "остановлено_задач", stopped)
	return last
}
