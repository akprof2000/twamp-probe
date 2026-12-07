package main

import (
	"context"
	"encoding/hex"
	"encoding/json"
	"strings"
	"time"

	bolt "go.etcd.io/bbolt"
)

var commandReceiptBucket = []byte("commandReceipts") // delivery ID → sequence, retained after completion
var commandInboxBucket = []byte("commandInbox")      // sequence → pending or executing command

type storedCommand struct {
	Task      TaskInfo `json:"task"`
	Remaining int      `json:"remaining,omitempty"` // 0 before claim, otherwise unfinished nodes
}

func normalizeDeliveryID(id string) string {
	if len(id) != 36 || id[8] != '-' || id[13] != '-' || id[18] != '-' || id[23] != '-' {
		return ""
	}
	if raw, err := hex.DecodeString(strings.ReplaceAll(id, "-", "")); err != nil || len(raw) != 16 || id == EmptyGuid {
		return ""
	}
	return strings.ToLower(id)
}

// acceptCommands commits receipts and queue entries together, before SetJobs can acknowledge them.
func (s *ResultStore) acceptCommands(jobs []TaskInfo) error {
	lastDelete := make(map[string]int)
	hasDelivery := false
	for i, task := range jobs {
		if task.Delete {
			lastDelete[task.Id] = i
		}
		hasDelivery = hasDelivery || task.Type == TypeRepeater && task.DeliveryId != ""
	}
	if !hasDelivery && len(lastDelete) == 0 {
		return nil
	}
	return s.update(func(tx *bolt.Tx) error {
		inbox := tx.Bucket(commandInboxBucket)
		receipts := tx.Bucket(commandReceiptBucket)
		if len(lastDelete) != 0 {
			if err := filterCommands(inbox, func(command storedCommand) (bool, error) {
				_, deleted := lastDelete[command.Task.Id]
				return deleted, nil
			}); err != nil {
				return err
			}
		}
		for i, task := range jobs {
			deliveryID := []byte(task.DeliveryId)
			if task.Type != TypeRepeater || task.Delete || len(deliveryID) == 0 || receipts.Get(deliveryID) != nil {
				continue
			}
			seq, err := inbox.NextSequence()
			if err != nil {
				return err
			}
			key := number(seq)
			if deletedAt, deleted := lastDelete[task.Id]; !deleted || deletedAt < i {
				if err := putCommand(inbox, key, storedCommand{Task: task}); err != nil {
					return err
				}
			}
			if err := receipts.Put(deliveryID, key); err != nil {
				return err
			}
		}
		return nil
	})
}

func putCommand(inbox *bolt.Bucket, key []byte, command storedCommand) error {
	data, err := json.Marshal(command)
	if err != nil {
		return err
	}
	return inbox.Put(key, data)
}

// filterCommands visits commands in arrival order. Delete only after visiting all
// entries so cursor iteration stays stable within the transaction.
func filterCommands(inbox *bolt.Bucket, visit func(storedCommand) (bool, error)) error {
	var remove []uint64
	if err := inbox.ForEach(func(key, value []byte) error {
		var command storedCommand
		if err := json.Unmarshal(value, &command); err != nil {
			return err
		}
		deleteEntry, err := visit(command)
		if deleteEntry {
			remove = append(remove, readNumber(key))
		}
		return err
	}); err != nil {
		return err
	}
	for _, seq := range remove {
		if err := inbox.Delete(number(seq)); err != nil {
			return err
		}
	}
	return nil
}

func (s *ResultStore) pendingCommands() ([]TaskInfo, error) {
	var tasks []TaskInfo
	err := s.view(func(tx *bolt.Tx) error {
		return filterCommands(tx.Bucket(commandInboxBucket), func(command storedCommand) (bool, error) {
			if command.Remaining == 0 {
				tasks = append(tasks, command.Task)
			}
			return false, nil
		})
	})
	return tasks, err
}

func (s *ResultStore) discardCommands() error {
	return s.update(func(tx *bolt.Tx) error {
		return filterCommands(tx.Bucket(commandInboxBucket), func(storedCommand) (bool, error) { return true, nil })
	})
}

func readCommand(tx *bolt.Tx, id string) (*bolt.Bucket, []byte, storedCommand, error) {
	inbox := tx.Bucket(commandInboxBucket)
	key := tx.Bucket(commandReceiptBucket).Get([]byte(id))
	var command storedCommand
	if key != nil {
		if data := inbox.Get(key); data != nil {
			err := json.Unmarshal(data, &command)
			return inbox, key, command, err
		}
	}
	return inbox, nil, command, nil
}

// claimCommand leaves pending tasks recoverable until a worker is about to start.
func (s *ResultStore) claimCommand(ctx context.Context, id string) (bool, error) {
	claimed := false
	err := s.update(func(tx *bolt.Tx) error {
		inbox, key, command, err := readCommand(tx, id)
		if err != nil || key == nil || command.Remaining != 0 || ctx.Err() != nil {
			return err
		}
		command.Remaining = max(1, len(splitNodes(command.Task.EndNode)))
		claimed = true
		return putCommand(inbox, key, command)
	})
	return claimed && err == nil, err
}

// The last persisted result of the last node completes the delivery in the same transaction.
func (s *ResultStore) addRunResult(result ActionData, id string, lastForNode bool) error {
	if id == "" {
		return s.Add(result)
	}
	data, err := json.Marshal(result)
	if err != nil {
		return err
	}
	return s.batchResult(func(tx *bolt.Tx) error {
		inbox, key, command, err := readCommand(tx, id)
		if err != nil || key == nil || command.Remaining == 0 {
			return err // unclaimed or canceled deliveries no longer produce results
		}
		if err := appendRow(tx.Bucket(rowsBucket), data); err != nil || !lastForNode {
			return err
		}
		command.Remaining--
		if command.Remaining == 0 {
			return inbox.Delete(key)
		}
		return putCommand(inbox, key, command)
	})
}

func interruptedCommand(tx *bolt.Tx, task TaskInfo, reason string) error {
	result, err := json.Marshal(ActionData{
		TaskTitle: task.Title, ResultId: NewGuid(), Creation: CsTime{time.Now()}, TaskId: task.Id,
		EndNode: task.EndNode, IPAddress: task.IpAddress, RequestInfo: task.RequestInfo, Mode: string(task.Mode),
		Outcome: string(OutcomeExitCodeError), ErrorConsole: reason,
	})
	if err != nil {
		return err
	}
	return appendRow(tx.Bucket(rowsBucket), result)
}

func (s *ResultStore) recoverCommands() error {
	return s.update(func(tx *bolt.Tx) error {
		return filterCommands(tx.Bucket(commandInboxBucket), func(command storedCommand) (bool, error) {
			if command.Remaining == 0 {
				return false, nil
			}
			return true, interruptedCommand(tx, command.Task, "Проба перезапустилась до завершения разовой команды")
		})
	})
}

func (s *ResultStore) finishCommand(id, reason string) error {
	return s.batchResult(func(tx *bolt.Tx) error {
		inbox, key, command, err := readCommand(tx, id)
		if err != nil || key == nil || command.Remaining == 0 {
			return err
		}
		if err := interruptedCommand(tx, command.Task, reason); err != nil {
			return err
		}
		return inbox.Delete(key)
	})
}
