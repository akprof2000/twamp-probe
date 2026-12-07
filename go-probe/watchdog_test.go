package main

import (
	"os"
	"testing"
	"time"
)

func TestWatchdog_RetriesFailedRegistryRemoval(t *testing.T) {
	reg, _ := newTestRegistry(t)
	blockingFile := blockRegistryRemoval(t, reg)
	now := time.Now()
	tracker := NewContactTracker()
	tracker.lastContact.Store(now.Add(-2 * time.Hour).UnixNano())
	var lastCleared time.Time
	lastCleared = checkWatchdog(now, lastCleared, time.Hour, tracker, reg)
	if !lastCleared.IsZero() {
		t.Fatalf("failed cleanup was marked complete at %v", lastCleared)
	}
	if err := os.Remove(blockingFile); err != nil {
		t.Fatal(err)
	}
	lastCleared = checkWatchdog(now.Add(watchdogCheckInterval), lastCleared, time.Hour, tracker, reg)
	if !lastCleared.Equal(tracker.Last()) {
		t.Fatalf("cleanup retry was not recorded: %v", lastCleared)
	}
	if _, err := os.Stat(reg.file); !os.IsNotExist(err) {
		t.Fatalf("cleanup retry did not remove registry: %v", err)
	}
}
