using NLog;
using SPI.Twamp.Server.Abstractions;
using SPI.Twamp.Server.Contracts;
using SPI.Twamp.Server.Infrastructure;

namespace SPI.Twamp.Server.Application;

/// <summary>Управляет задачами и доставляет сохранённые изменения пробам.</summary>
public sealed class TaskService(
    Logger logger, ITaskRepository tasks, IProbeClient probe, IChangeNotifier changeNotifier,
    OrderedSchedules? ordered = null, IConfiguration? configuration = null, ProbeDeliveryLocks? deliveryLocks = null) : ITaskService
{
    private const int PushBatchSize = 1000;
    private readonly ProbeDeliveryLocks _deliveryLocks = deliveryLocks ?? new();
    private readonly bool _backfillOrdinarySchedules = configuration?.GetValue("HighAvailability:Enabled", false) != true;

    /// <inheritdoc/>
    public Task<IReadOnlyList<TaskInfo>> GetAllAsync() => tasks.GetAllAsync();

    /// <inheritdoc/>
    public Task<TaskPage> GetPageAsync(TaskFilter filter, TaskResultSelection? results, int skip, int take) =>
        tasks.GetPageAsync(filter, results, skip, take);

    /// <inheritdoc/>
    public Task<IReadOnlyList<TaskInfo>> GetByRequestInfoAsync(string requestInfo) =>
        tasks.GetByRequestInfoAsync(requestInfo);

    /// <inheritdoc/>
    public Task AddAsync(TaskInfo task, CancellationToken cancellationToken) =>
        AddRangeAsync([task], cancellationToken);

    /// <inheritdoc/>
    public async Task AddRangeAsync(IReadOnlyList<TaskInfo> changes, CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, ProvisioningTaskKey>? taskKeys = null)
    {
        if (changes.Count == 0) return;

        logger.Info("Сохранение задач: {Count}", changes.Count);
        var commands = await tasks.SaveForDeliveryAsync(changes, taskKeys);
        await NotifyAndDeliverAsync(commands, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> RestoreAsync(Guid id, CancellationToken cancellationToken)
    {
        var restored = await tasks.SetDeletedAsync([id], false);
        await NotifyAndDeliverAsync(restored, cancellationToken);
        return restored.Count > 0;
    }

    /// <inheritdoc/>
    public async Task<int> SetDeletedManyAsync(TaskFilter filter, TaskResultSelection? results, bool deleted, CancellationToken cancellationToken)
    {
        var selected = await tasks.GetMatchingIdsAsync(filter, results, !deleted);
        if (selected.Count == 0) return 0;

        var changed = await tasks.SetDeletedAsync(selected, deleted);
        await NotifyAndDeliverAsync(changed, cancellationToken);
        return changed.Count;
    }

    /// <inheritdoc/>
    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        var changed = await tasks.SetDeletedAsync([id], true);
        await NotifyAndDeliverAsync(changed, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<bool> PurgeAsync(Guid id, CancellationToken cancellationToken)
    {
        // В автономном режиме сначала подтверждаем снятие активного расписания по ETag.
        if (ordered != null && await tasks.GetByIdAsync(id) is { Type: TaskType.Scheduler, Delete: false } current &&
            await ordered.IsRouted(current.RequestInfo))
            await DeleteAsync(id, cancellationToken);

        var purged = await tasks.PurgeAsync(id);
        if (purged == null) return false;

        logger.Info("Окончательно удалена задача {Id}", id);
        await NotifyAndDeliverAsync([purged], cancellationToken);
        return true;
    }

    /// <inheritdoc/>
    public async Task DeleteByRequestInfoAsync(string requestInfo, CancellationToken cancellationToken)
    {
        var deleted = await tasks.MarkDeletedByRequestInfoAsync(requestInfo);
        await NotifyAndDeliverAsync(deleted, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Guid>> PurgeByRequestInfoAsync(string requestInfo)
    {
        var removed = await tasks.RemoveByRequestInfoAsync(requestInfo);
        if (removed.Count > 0)
        {
            logger.Info("Окончательно удалено задач пробы {RequestInfo}: {Count}", requestInfo, removed.Count);
            changeNotifier.Notify();
        }
        return removed;
    }

    private async Task NotifyAndDeliverAsync(IReadOnlyList<TaskInfo> changes, CancellationToken ct)
    {
        if (changes.Count == 0) return;

        changeNotifier.Notify();
        foreach (var group in changes.GroupBy(t => t.RequestInfo, StringComparer.OrdinalIgnoreCase))
        {
            string requestInfo = group.Key;
            // Для автономного назначения оператор по-прежнему получает конфликт версии расписания.
            if (ordered != null && group.Any(t => t.Type == TaskType.Scheduler) && await ordered.IsRouted(requestInfo))
            {
                var gate = _deliveryLocks.For(requestInfo);
                await gate.WaitAsync(ct);
                try
                {
                    if (group.All(t => t.Delete) || !await tasks.IsDeliverySuspendedAsync(requestInfo))
                        await ordered.SyncIfRouted(requestInfo, ct);
                }
                finally { gate.Release(); }
            }
            _ = Task.Run(() => TryDeliverAsync(requestInfo));
        }
    }

    private async Task TryDeliverAsync(string requestInfo, CancellationToken ct = default, bool onlyQueued = false)
    {
        var gate = _deliveryLocks.For(requestInfo);
        if (!await gate.WaitAsync(0, ct)) return;
        try
        {
            if (!await tasks.IsDeliverySuspendedAsync(requestInfo))
                await FlushPendingAsync(requestInfo, false, ct, onlyQueued);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.Warn(ex, "Проба {RequestInfo} не подтвердила изменения — доставка будет повторена", requestInfo);
        }
        finally { gate.Release(); }
    }

    /// <inheritdoc/>
    public async Task RetryPendingUnregisteredAsync(IReadOnlySet<string> registeredAddresses, CancellationToken cancellationToken)
    {
        foreach (string address in await tasks.GetPendingAddressesAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!registeredAddresses.Contains(address))
                await TryDeliverAsync(address, cancellationToken, onlyQueued: true);
        }
    }

    private async Task<bool> FlushPendingAsync(string requestInfo, bool synchronizeOrdered, CancellationToken ct, bool onlyQueued = false)
    {
        if (!onlyQueued)
        {
            if (_backfillOrdinarySchedules && (ordered == null || !await ordered.IsRouted(requestInfo)))
                await tasks.QueueLegacySchedulesAsync(requestInfo);
            else
                await tasks.ForgetScheduleBackfillAsync(requestInfo);
        }

        var pending = await tasks.GetPendingAsync(requestInfo, PushBatchSize);
        bool routed = false;
        if (ordered != null && (synchronizeOrdered || pending.Any(d => d.Task.Type == TaskType.Scheduler)))
            routed = await ordered.SyncIfRouted(requestInfo, ct);

        while (pending.Count > 0)
        {
            var direct = routed ? pending.Where(d => d.Task.Type != TaskType.Scheduler) : pending;
            var batch = direct.Select(d =>
            {
                if (d.Task.Type == TaskType.Repeater && !d.Task.Delete) d.Task.DeliveryId = d.CommandId;
                return d.Task;
            }).ToArray();
            if (batch.Length > 0) await probe.PushTasksAsync(requestInfo, batch, ct);

            // Идентификаторы команд уникальны: параллельно сохранённое изменение останется в очереди.
            await tasks.AcknowledgeAsync(pending);
            pending = await tasks.GetPendingAsync(requestInfo, PushBatchSize);
            if (ordered != null && pending.Any(d => d.Task.Type == TaskType.Scheduler))
                routed = await ordered.SyncIfRouted(requestInfo, ct);
        }
        return routed;
    }

    /// <inheritdoc/>
    public async Task ReconcileAsync(string requestInfo, CancellationToken cancellationToken)
    {
        var gate = _deliveryLocks.For(requestInfo);
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (await tasks.IsDeliverySuspendedAsync(requestInfo)) return;
            if (await FlushPendingAsync(requestInfo, true, cancellationToken)) return;

            await ReconcileOrdinaryAsync(requestInfo, cancellationToken);
            await FlushPendingAsync(requestInfo, false, cancellationToken);
        }
        finally { gate.Release(); }
    }

    private async Task ReconcileOrdinaryAsync(string requestInfo, CancellationToken ct)
    {
        HashSet<Guid> onProbe = [.. await probe.GetTaskIdsAsync(requestInfo, ct)];
        var all = await tasks.GetByRequestInfoAsync(requestInfo);
        var removed = await tasks.GetRemovedIdsAsync(requestInfo);
        var knownIds = all.Select(t => t.Id).ToHashSet();
        var toPush = new List<TaskInfo>();
        var now = DateTime.Now;
        bool expired = false;

        foreach (var task in all.Where(t => t.Type == TaskType.Scheduler))
        {
            if (!task.Delete && task.End <= now)
            {
                expired |= await tasks.ExpireAsync(task.Id, now) != null;
            }
            else if (task.Delete == onProbe.Contains(task.Id))
            {
                toPush.Add(task);
            }
        }

        var repeaters = all.Where(t => t.Type == TaskType.Repeater).Select(t => t.Id).ToHashSet();
        foreach (Guid id in onProbe.Where(id => repeaters.Contains(id) || !knownIds.Contains(id) && removed.Contains(id)))
            toPush.Add(new TaskInfo { Id = id, RequestInfo = requestInfo, Type = TaskType.Scheduler, Delete = true });

        foreach (var batch in toPush.Chunk(PushBatchSize))
            await probe.PushTasksAsync(requestInfo, batch, ct);
        if (expired || toPush.Count > 0) changeNotifier.Notify();

        var orphans = onProbe.Where(id => !knownIds.Contains(id) && !removed.Contains(id)).ToHashSet();
        if (orphans.Count > 0) await AdoptFromProbeAsync(requestInfo, orphans, ct);
    }

    private async Task AdoptFromProbeAsync(string requestInfo, HashSet<Guid> orphanIds, CancellationToken ct)
    {
        IReadOnlyList<TaskInfo> definitions;
        try { definitions = await probe.GetTasksAsync(requestInfo, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warn(ex, "Не удалось забрать задачи с пробы {RequestInfo} для восстановления", requestInfo);
            return;
        }

        var candidates = definitions.Where(t => orphanIds.Contains(t.Id) && !t.Delete && t.Type == TaskType.Scheduler).ToArray();
        foreach (var task in candidates) task.RequestInfo = requestInfo;

        int adopted = await tasks.AdoptAsync(candidates);
        if (adopted > 0)
        {
            logger.Info("Восстановлено задач с пробы {RequestInfo}: {Count}", requestInfo, adopted);
            changeNotifier.Notify();
        }
    }
}
