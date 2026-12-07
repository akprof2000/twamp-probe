using LiteDB;
using LiteDB.Async;
using SPI.Twamp.Server.Abstractions;
using SPI.Twamp.Server.Contracts;

namespace SPI.Twamp.Server.Infrastructure;

/// <summary>Задачи, очередь доставки и маркеры удаления в LiteDB.</summary>
public sealed class TaskRepository(LiteDbContext context) : ITaskRepository
{
    private bool _indexesReady;
    private volatile bool _pageIndexesReady;

    /// <inheritdoc/>
    public Task<IReadOnlyList<TaskInfo>> SaveForDeliveryAsync(IEnumerable<TaskInfo> tasks,
        IReadOnlyDictionary<Guid, ProvisioningTaskKey>? taskKeys = null) =>
        WriteAsync<IReadOnlyList<TaskInfo>>(async db =>
        {
            if (taskKeys is { Count: > 0 })
            {
                var imported = tasks.ToArray();
                await ProvisioningTaskIds.RestoreAsync(db, imported, taskKeys);
                tasks = imported;
            }

            var definitions = LiteDbContext.TaskRows(db);
            var removals = LiteDbContext.TaskRemovals(db);
            var commands = new List<TaskInfo>();
            foreach (var task in tasks)
            {
                var previous = await definitions.FindByIdAsync(task.Id);
                if (previous != null)
                {
                    bool moved = !string.Equals(previous.RequestInfo, task.RequestInfo, StringComparison.OrdinalIgnoreCase);
                    if (moved) await RememberRemovalAsync(removals, previous);
                    if (moved || previous.Type != task.Type)
                    {
                        var removePrevious = RemovalFor(previous);
                        await EnqueueAsync(db, removePrevious);
                        commands.Add(removePrevious);
                    }
                }

                // DeliveryId принадлежит серверу и хранится в команде, отдельно от определения.
                task.DeliveryId = null;
                await definitions.UpsertAsync(task);
                await removals.DeleteAsync(ProbeTaskRemoval.Key(task.Id, task.RequestInfo));
                await EnqueueAsync(db, task);
                commands.Add(task);
            }
            return commands;
        });

    /// <inheritdoc/>
    public Task UpsertRangeAsync(IEnumerable<TaskInfo> tasks) => WriteAsync(db => LiteDbContext.TaskRows(db).UpsertAsync(tasks));

    /// <inheritdoc/>
    public async Task<TaskInfo?> GetByIdAsync(Guid id) => await context.Tasks.FindByIdAsync(id);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<TaskInfo>> GetByRequestInfoAsync(string requestInfo) =>
        [.. await context.Tasks.FindAsync(t => t.RequestInfo == requestInfo)];

    /// <inheritdoc/>
    public async Task<IReadOnlyList<TaskInfo>> GetAllAsync() => [.. await context.Tasks.FindAllAsync()];

    /// <inheritdoc/>
    public async Task<TaskPage> GetPageAsync(TaskFilter filter, TaskResultSelection? results, int skip, int take)
    {
        if (!_pageIndexesReady)
        {
            await context.TaskWrites.WaitAsync();
            try
            {
                if (!_pageIndexesReady)
                {
                    await TaskListQuery.EnsureIndexesAsync(context.Tasks);
                    _pageIndexesReady = true;
                }
            }
            finally { context.TaskWrites.Release(); }
        }
        return await context.InTransactionAsync(db => new TaskListQuery(LiteDbContext.TaskRows(db)).ReadPageAsync(filter, results, skip, take));
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<Guid>> GetMatchingIdsAsync(TaskFilter filter, TaskResultSelection? results, bool deleted) =>
        context.InTransactionAsync(db => new TaskListQuery(LiteDbContext.TaskRows(db)).ReadIdsAsync(filter, results, deleted));

    /// <inheritdoc/>
    public Task<IReadOnlyList<TaskInfo>> SetDeletedAsync(IEnumerable<Guid> ids, bool deleted) => WriteAsync(async db =>
    {
        var rows = LiteDbContext.TaskRows(db);
        var changed = new List<TaskInfo>();
        foreach (var id in ids.Distinct())
        {
            var task = await rows.FindByIdAsync(id);
            if (task != null && task.Delete != deleted)
            {
                await SetDeletedAsync(db, task, deleted, DateTime.Now);
                changed.Add(task);
            }
        }
        return (IReadOnlyList<TaskInfo>)changed;
    });

    /// <inheritdoc/>
    public Task<IReadOnlyList<TaskInfo>> MarkDeletedByRequestInfoAsync(string requestInfo) => WriteAsync(async db =>
    {
        var changed = await LiteDbContext.TaskRows(db).FindAsync(t => t.RequestInfo == requestInfo && !t.Delete);
        var tasks = changed.ToArray();
        var now = DateTime.Now;
        foreach (var task in tasks) await SetDeletedAsync(db, task, true, now);
        return (IReadOnlyList<TaskInfo>)tasks;
    });

    /// <inheritdoc/>
    public Task RemoveAsync(Guid id) => WriteAsync(async db =>
    {
        await LiteDbContext.TaskDeliveries(db).DeleteManyAsync(d => d.TaskId == id);
        return await LiteDbContext.TaskRows(db).DeleteAsync(id);
    });

    /// <inheritdoc/>
    public Task<TaskInfo?> PurgeAsync(Guid id, DateTime? deletedBefore = null) => WriteAsync<TaskInfo?>(async db =>
    {
        var task = await LiteDbContext.TaskRows(db).FindByIdAsync(id);
        if (task == null || deletedBefore.HasValue && (!task.Delete || (task.DeletedAt ?? task.End) >= deletedBefore.Value))
            return null;

        await PurgeAsync(db, task);
        return task;
    });

    /// <inheritdoc/>
    public Task<IReadOnlyList<Guid>> RemoveByRequestInfoAsync(string requestInfo) => WriteAsync(async db =>
    {
        var doomed = (await LiteDbContext.TaskRows(db).FindAsync(t => t.RequestInfo == requestInfo)).ToArray();
        var ids = new List<Guid>();
        foreach (var task in doomed)
        {
            await PurgeAsync(db, task);
            ids.Add(task.Id);
        }
        return (IReadOnlyList<Guid>)ids;
    });

    /// <inheritdoc/>
    public async Task<IReadOnlyList<PendingTaskDelivery>> GetPendingAsync(string requestInfo, int limit)
    {
        return await context.PendingDeliveries.Query()
            .Where(d => d.RequestInfo == requestInfo).OrderBy(d => d.Id).Limit(limit).ToListAsync();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlySet<string>> GetPendingAddressesAsync()
    {
        var addresses = await context.PendingDeliveries.Query().Select(d => d.RequestInfo).ToListAsync();
        return addresses.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public async Task<bool> IsDeliverySuspendedAsync(string requestInfo) =>
        await context.SuspendedDeliveryRows.FindByIdAsync(requestInfo) != null ||
        await context.Cleanups.ExistsAsync(c => c.RequestInfo == requestInfo);

    /// <inheritdoc/>
    public async Task QueueLegacySchedulesAsync(string requestInfo)
    {
        if (await context.TaskDeliveryUpgradeRows.FindByIdAsync(requestInfo) != null) return;

        await WriteAsync(async db =>
        {
            var upgrades = LiteDbContext.TaskDeliveryUpgrades(db);
            if (await upgrades.FindByIdAsync(requestInfo) != null) return false;

            var pending = LiteDbContext.TaskDeliveries(db);
            var alreadyQueued = (await pending.FindAsync(d => d.RequestInfo == requestInfo))
                .Select(d => d.TaskId).ToHashSet();
            var now = DateTime.Now;
            var active = await LiteDbContext.TaskRows(db).FindAsync(t =>
                t.RequestInfo == requestInfo && t.Type == TaskType.Scheduler && !t.Delete && t.End > now);
            var commands = active.Where(t => !alreadyQueued.Contains(t.Id)).Select(NewCommand).ToArray();
            if (commands.Length > 0) await pending.InsertAsync(commands);
            await upgrades.InsertAsync(new BsonDocument { ["_id"] = requestInfo });
            return true;
        });
    }

    /// <inheritdoc/>
    public async Task ForgetScheduleBackfillAsync(string requestInfo)
    {
        if (await context.TaskDeliveryUpgradeRows.FindByIdAsync(requestInfo) != null)
            await context.TaskDeliveryUpgradeRows.DeleteAsync(requestInfo);
    }

    /// <inheritdoc/>
    public async Task AcknowledgeAsync(IEnumerable<PendingTaskDelivery> deliveries)
    {
        BsonValue[] ids = [.. deliveries.Select(d => (BsonValue)d.CommandId)];
        if (ids.Length > 0)
            await context.PendingDeliveries.DeleteManyAsync(Query.In(nameof(PendingTaskDelivery.CommandId), ids));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlySet<Guid>> GetRemovedIdsAsync(string requestInfo)
    {
        return (await context.RemovedTaskRows.FindAsync(t => t.RequestInfo == requestInfo)).Select(t => t.TaskId).ToHashSet();
    }

    /// <inheritdoc/>
    public Task<int> AdoptAsync(IEnumerable<TaskInfo> tasks) => WriteAsync(async db =>
    {
        var rows = LiteDbContext.TaskRows(db);
        var removals = LiteDbContext.TaskRemovals(db);
        int adopted = 0;
        foreach (var task in tasks)
        {
            if (await rows.FindByIdAsync(task.Id) != null ||
                await removals.FindByIdAsync(ProbeTaskRemoval.Key(task.Id, task.RequestInfo)) != null) continue;

            task.DeliveryId = null;
            await rows.InsertAsync(task);
            adopted++;
        }
        return adopted;
    });

    /// <inheritdoc/>
    public Task<TaskInfo?> ExpireAsync(Guid id, DateTime now) => WriteAsync<TaskInfo?>(async db =>
    {
        var task = await LiteDbContext.TaskRows(db).FindByIdAsync(id);
        if (task == null || task.Type != TaskType.Scheduler || task.Delete || task.End > now) return null;

        await SetDeletedAsync(db, task, true, now);
        return task;
    });

    private static async Task SetDeletedAsync(ILiteDatabaseAsync db, TaskInfo task, bool deleted, DateTime now)
    {
        task.Delete = deleted;
        task.DeletedAt = deleted ? now : null;
        await LiteDbContext.TaskRows(db).UpdateAsync(task);
        await EnqueueAsync(db, task);
    }

    private static async Task PurgeAsync(ILiteDatabaseAsync db, TaskInfo task)
    {
        await RememberRemovalAsync(LiteDbContext.TaskRemovals(db), task);
        await EnqueueAsync(db, RemovalFor(task));
        await LiteDbContext.TaskRows(db).DeleteAsync(task.Id);
    }

    private static Task<bool> RememberRemovalAsync(ILiteCollectionAsync<ProbeTaskRemoval> removals, TaskInfo task) =>
        removals.UpsertAsync(new ProbeTaskRemoval
        {
            Id = ProbeTaskRemoval.Key(task.Id, task.RequestInfo), TaskId = task.Id, RequestInfo = task.RequestInfo
        });

    private static TaskInfo RemovalFor(TaskInfo task) =>
        new() { Id = task.Id, RequestInfo = task.RequestInfo, Type = task.Type, Delete = true };

    private static async Task EnqueueAsync(ILiteDatabaseAsync db, TaskInfo task)
    {
        var pending = LiteDbContext.TaskDeliveries(db);
        var taskId = task.Id;
        var requestInfo = task.RequestInfo;
        var type = task.Type;
        // Сохраняем команды снятия задач прежнего типа, если оператор изменил тип задачи.
        if (task.Delete || task.Type == TaskType.Scheduler)
            await pending.DeleteManyAsync(d => d.TaskId == taskId && d.RequestInfo == requestInfo && d.Task.Type == type);

        await pending.InsertAsync(NewCommand(task));
    }

    private static PendingTaskDelivery NewCommand(TaskInfo task) =>
        new()
        {
            Task = task,
            TaskId = task.Id,
            RequestInfo = task.RequestInfo
        };

    private async Task<T> WriteAsync<T>(Func<ILiteDatabaseAsync, Task<T>> write)
    {
        await context.TaskWrites.WaitAsync();
        try
        {
            if (!_indexesReady)
            {
                await context.PendingDeliveries.EnsureIndexAsync(d => d.TaskId);
                await context.PendingDeliveries.EnsureIndexAsync(d => d.RequestInfo);
                await context.PendingDeliveries.EnsureIndexAsync(d => d.CommandId, unique: true);
                await context.RemovedTaskRows.EnsureIndexAsync(t => t.RequestInfo);
                _indexesReady = true;
            }
            return await context.InTransactionAsync(write);
        }
        finally { context.TaskWrites.Release(); }
    }
}
