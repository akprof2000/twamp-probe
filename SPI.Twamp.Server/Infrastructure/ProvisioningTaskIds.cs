using LiteDB;
using LiteDB.Async;
using SPI.Twamp.Server.Contracts;

namespace SPI.Twamp.Server.Infrastructure;

internal static class ProvisioningTaskIds
{
    private const int LookupBatchSize = 512;

    internal static async Task RestoreAsync(ILiteDatabaseAsync db, IEnumerable<TaskInfo> tasks,
        IReadOnlyDictionary<Guid, ProvisioningTaskKey> keys)
    {
        var legacy = keys.ToDictionary(entry => entry.Key, entry => entry.Value.LegacyIds().ToArray());
        var shared = legacy.SelectMany(entry => entry.Value.Select(id => (Id: id, Key: keys[entry.Key])))
            .GroupBy(entry => entry.Id).Where(group => group.Skip(1).Any())
            .ToDictionary(group => group.Key, group => group.Select(entry => entry.Key).ToArray());
        var receipts = new Dictionary<string, ScheduleReceipt?>();
        var bindings = db.GetCollection<ProvisioningTaskBinding>("provisioning_task_bindings");
        foreach (var batch in tasks.Where(task => keys.ContainsKey(task.Id)).Chunk(LookupBatchSize))
        {
            var candidates = batch.SelectMany(task => legacy[task.Id].Prepend(task.Id)
                .Select(id => (Id: id, task.RequestInfo))).Distinct().ToArray();
            BsonValue[] ids = [.. candidates.Select(candidate => (BsonValue)candidate.Id).Distinct()];
            var ownRows = (await LiteDbContext.TaskRows(db).Query().Where(Query.In("_id", ids)).ToListAsync())
                .ToDictionary(row => row.Id);
            var knownBindings = (await bindings.Query().Where(Query.In("_id", ids)).ToListAsync())
                .ToDictionary(row => row.Id, row => row.ProvisioningId);
            var newBindings = new List<ProvisioningTaskBinding>();
            BsonValue[] removalKeys = [.. candidates.Select(candidate => (BsonValue)ProbeTaskRemoval.Key(candidate.Id, candidate.RequestInfo))];
            var removed = (await LiteDbContext.TaskRemovals(db).Query().Where(Query.In("_id", removalKeys))
                .Select(row => row.Id).ToListAsync()).ToHashSet();
            var pending = (await LiteDbContext.TaskDeliveries(db).Query().Where(Query.In(nameof(PendingTaskDelivery.TaskId), ids))
                .Select(row => row.TaskId).ToListAsync()).ToHashSet();

            foreach (var task in batch)
            {
                if (await ExistsAsync(task.Id, task.RequestInfo)) continue;

                var key = keys[task.Id];
                foreach (Guid id in legacy[task.Id])
                {
                    if (knownBindings.TryGetValue(id, out var boundId))
                    {
                        if (boundId != task.Id) continue;

                        task.Id = id;
                        break;
                    }
                    if (!await ExistsAsync(id, task.RequestInfo)) continue;

                    // Старый формат допускал несколько разбиений по разделителям.
                    // Для таких ключей требуется доказательство в сохранённом определении,
                    // иначе другой набор сможет забрать тот же ID даже в отдельной загрузке.
                    shared.TryGetValue(id, out var matches);
                    ownRows.TryGetValue(id, out var row);
                    if (row != null && (key.MatchesOtherLegacyTitle(row) || matches?.Any(other =>
                        other != key && other.Ip == row.EndNode && other.Title == row.Title && other.Title != key.Title) == true)) continue;

                    if ((key.HasAmbiguousLegacySeparators || matches != null) &&
                        (row == null || row.Title != key.Title || row.EndNode != key.Ip ||
                            matches?.Count(candidate => candidate.Title == row.Title && candidate.Ip == row.EndNode) > 1))
                        throw new ProvisioningIdentityConflictException(key, id);

                    newBindings.Add(new ProvisioningTaskBinding { Id = id, ProvisioningId = task.Id });
                    knownBindings.Add(id, task.Id);
                    task.Id = id;
                    break;
                }
            }
            if (newBindings.Count > 0) await bindings.InsertAsync(newBindings);

            async Task<bool> ExistsAsync(Guid id, string requestInfo)
            {
                if (ownRows.ContainsKey(id) || pending.Contains(id) || removed.Contains(ProbeTaskRemoval.Key(id, requestInfo)))
                    return true;

                if (!receipts.TryGetValue(requestInfo, out var receipt))
                {
                    receipt = await db.GetCollection<ScheduleReceipt>("schedule_receipts").FindByIdAsync(requestInfo);
                    receipts.Add(requestInfo, receipt);
                }
                return receipt?.Tasks.ContainsKey(id.ToString("N")) == true;
            }
        }
    }
}

internal sealed class ProvisioningTaskBinding
{
    public Guid Id { get; set; }
    public Guid ProvisioningId { get; set; }
}
