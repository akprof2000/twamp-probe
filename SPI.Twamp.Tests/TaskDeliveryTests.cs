using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using NLog;
using SPI.Twamp.Server.Abstractions;
using SPI.Twamp.Server.Application;
using SPI.Twamp.Server.Contracts;
using SPI.Twamp.Server.Infrastructure;
using Xunit;

namespace SPI.Twamp.Tests;

public sealed class TaskDeliveryTests : IDisposable
{
    private const string ProbeUrl = "http://probe.test:7050";
    private const string SecondProbeUrl = "http://second-probe.test:7050";
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;
    private readonly TestProbe _probe = new();
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ScheduleEditIsRetriedAfterRestartEvenIfProbeKnowsId()
    {
        var task = Job();
        _probe.Schedules[task.Id] = new TaskInfo { Id = task.Id, Title = "old" };
        using (var db = OpenDatabase())
        {
            await Service(db).AddAsync(task, Ct);
            await _probe.FirstFailure.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }

        _probe.Offline = false;
        using (var db = OpenDatabase())
            await Service(db).ReconcileAsync(ProbeUrl, Ct);

        Assert.Equal(task.Title, _probe.Schedules[task.Id].Title);
    }

    [Fact]
    public async Task AcknowledgingAnInFlightEditKeepsTheNewerCommandInTheQueue()
    {
        var first = Job();
        first.Title = "first";
        var second = Job();
        second.Id = first.Id;
        second.Title = "second";
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _probe.Offline = false;
        _probe.BeforeApply = async batch =>
        {
            if (!batch.Any(t => t.Title == first.Title)) return;
            firstStarted.TrySetResult();
            await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        };

        using var db = OpenDatabase();
        var service = Service(db);
        await service.AddAsync(first, Ct);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        await service.AddAsync(second, Ct);
        releaseFirst.TrySetResult();
        await service.ReconcileAsync(ProbeUrl, Ct);

        Assert.Equal(["first", "second"], _probe.SuccessfulCommands.Select(t => t.Title).ToArray());
        Assert.Equal("second", _probe.Schedules[first.Id].Title);
    }

    [Fact]
    public async Task RepeaterIsRetriedAfterRestartAndStopsAfterAcknowledgement()
    {
        var task = Job(TaskType.Repeater);
        using (var db = OpenDatabase())
        {
            await Service(db).AddAsync(task, Ct);
            await _probe.FirstFailure.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }

        _probe.Offline = false;
        using (var db = OpenDatabase())
            await Service(db).ReconcileAsync(ProbeUrl, Ct);
        using (var db = OpenDatabase())
            await Service(db).ReconcileAsync(ProbeUrl, Ct);

        var sent = Assert.Single(_probe.Repeaters);
        Assert.Equal(task.Id, sent.Id);
        Guid key = Assert.IsType<Guid>(sent.DeliveryId);
        Assert.NotEqual(Guid.Empty, key);
        Assert.Equal(key, Assert.Single(_probe.FailedRepeaters).DeliveryId);
    }

    [Fact]
    public async Task ExplicitAddressIsRetriedAfterRestartBeforeRegistrationWithoutAdoption()
    {
        var job = Job(TaskType.Repeater);
        _probe.Schedules[Guid.NewGuid()] = Job();
        using (var db = OpenDatabase())
        {
            await Service(db).AddAsync(job, Ct);
            await _probe.FirstFailure.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }

        _probe.Offline = false;
        using var reopened = OpenDatabase();
        var service = Service(reopened);
        await service.RetryPendingUnregisteredAsync(new HashSet<string>(), Ct);

        Assert.Empty(await new ClientRepository(reopened).GetAllAsync());
        Assert.Equal(job.Id, Assert.Single(_probe.Repeaters).Id);
        Assert.Equal(job.Id, Assert.Single(await service.GetAllAsync()).Id);
        Assert.Equal(0, _probe.TaskIdReads);
    }

    [Fact]
    public async Task UnregisterCancelsPendingRunsEvenAfterCleanupAndRegistrationAfterRestart()
    {
        var job = Job(TaskType.Repeater);
        using (var db = OpenDatabase())
        {
            var clients = new ClientRepository(db);
            var repository = new TaskRepository(db);
            await clients.InsertAsync(new Client { RequestInfo = ProbeUrl });
            await repository.SaveForDeliveryAsync([job]);
            Assert.True(await clients.UnregisterAsync(ProbeUrl));
            Assert.Empty(await repository.GetPendingAsync(ProbeUrl, 10));
            Assert.Single(await clients.GetCleanupsAsync());
            await clients.RemoveCleanupAsync(ProbeUrl);
        }

        _probe.Offline = false;
        using var reopened = OpenDatabase();
        var service = Service(reopened);
        var newRun = Job(TaskType.Repeater);
        await new TaskRepository(reopened).SaveForDeliveryAsync([newRun]);
        await service.RetryPendingUnregisteredAsync(new HashSet<string>(), Ct);
        Assert.Empty(_probe.Repeaters);

        await new ClientRepository(reopened).InsertAsync(new Client { RequestInfo = ProbeUrl });
        await service.ReconcileAsync(ProbeUrl, Ct);
        Assert.Contains(await service.GetAllAsync(), t => t.Id == job.Id);
        Assert.Equal(newRun.Id, Assert.Single(_probe.Repeaters).Id);
    }

    [Fact]
    public async Task TwoExplicitRepeaterRunsOfTheSameTaskHaveDifferentKeys()
    {
        var task = Job(TaskType.Repeater);
        using (var db = OpenDatabase())
        {
            var repository = new TaskRepository(db);
            await repository.SaveForDeliveryAsync([task]);
            await repository.SaveForDeliveryAsync([task]);
        }

        _probe.Offline = false;
        using var reopened = OpenDatabase();
        await Service(reopened).ReconcileAsync(ProbeUrl, Ct);

        Assert.Collection(_probe.Repeaters,
            first => Assert.Equal(task.Id, first.Id),
            second => Assert.Equal(task.Id, second.Id));
        var keys = _probe.Repeaters.Select(t => t.DeliveryId).ToArray();
        Assert.All(keys, key => Assert.True(key.HasValue && key.Value != Guid.Empty));
        Assert.NotEqual(keys[0], keys[1]);
    }

    [Fact]
    public async Task UpgradeRetriesLegacyScheduleWithKnownIdOnceAndDoesNotReplayLegacyRepeater()
    {
        var schedule = Job();
        _probe.Schedules[schedule.Id] = new TaskInfo { Id = schedule.Id, Title = "old" };
        using (var db = OpenDatabase())
            await new TaskRepository(db).UpsertRangeAsync([schedule, Job(TaskType.Repeater)]);

        _probe.Offline = false;
        using (var db = OpenDatabase())
            await Service(db).ReconcileAsync(ProbeUrl, Ct);
        using (var db = OpenDatabase())
            await Service(db).ReconcileAsync(ProbeUrl, Ct);

        Assert.Equal(schedule.Title, _probe.Schedules[schedule.Id].Title);
        Assert.Empty(_probe.Repeaters);
        Assert.Equal(1, Assert.Single(_probe.SuccessfulBatchSizes));
    }

    [Fact]
    public async Task PendingDeliveriesAreAcknowledgedAcrossMultipleBatches()
    {
        var jobs = Enumerable.Range(0, 1002).Select(_ => Job()).ToArray();
        using (var db = OpenDatabase())
            await new TaskRepository(db).SaveForDeliveryAsync(jobs);

        _probe.Offline = false;
        using var reopened = OpenDatabase();
        var service = Service(reopened);
        await service.ReconcileAsync(ProbeUrl, Ct);
        await service.ReconcileAsync(ProbeUrl, Ct);

        Assert.Equal(jobs.Length, _probe.Schedules.Count);
        Assert.Equal([1000, 2], _probe.SuccessfulBatchSizes.ToArray());
    }

    [Fact]
    public async Task FailedBatchRollsBackDefinitionsAndCommandsTogether()
    {
        using var db = OpenDatabase();
        var repository = new TaskRepository(db);

        static IEnumerable<TaskInfo> FailingBatch()
        {
            yield return Job();
            throw new InvalidOperationException("Interrupted task import");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.SaveForDeliveryAsync(FailingBatch()));
        Assert.Empty(await repository.GetAllAsync());
        Assert.Empty(await repository.GetPendingAsync(ProbeUrl, 10));
    }

    [Fact]
    public async Task RetentionPurgeKeepsDeletionPendingForOfflineProbe()
    {
        var remote = Job();
        _probe.Schedules[remote.Id] = remote;
        using (var db = OpenDatabase())
        {
            var deleted = Job();
            deleted.Id = remote.Id;
            deleted.Delete = true;
            deleted.DeletedAt = DateTime.Now.AddDays(-10);
            var repository = new TaskRepository(db);
            await repository.UpsertRangeAsync([deleted]);
            Assert.NotNull(await repository.PurgeAsync(deleted.Id, DateTime.Now.AddDays(-7)));
        }

        _probe.Offline = false;
        using var reopened = OpenDatabase();
        var service = Service(reopened);
        await service.ReconcileAsync(ProbeUrl, Ct);
        Assert.Empty(await service.GetAllAsync());
        Assert.Empty(_probe.Schedules);
    }

    [Fact]
    public async Task ChangingScheduleToRepeaterRemovesOldScheduleBeforeDispatchingTheRun()
    {
        var schedule = Job();
        _probe.Schedules[schedule.Id] = schedule;
        var repeater = Job(TaskType.Repeater);
        repeater.Id = schedule.Id;
        using (var db = OpenDatabase())
        {
            var repository = new TaskRepository(db);
            await repository.SaveForDeliveryAsync([schedule]);
            await repository.SaveForDeliveryAsync([repeater]);
        }

        _probe.Offline = false;
        using var reopened = OpenDatabase();
        await Service(reopened).ReconcileAsync(ProbeUrl, Ct);

        Assert.Empty(_probe.Schedules);
        Assert.Collection(_probe.SuccessfulCommands,
            removal =>
            {
                Assert.Equal(TaskType.Scheduler, removal.Type);
                Assert.True(removal.Delete);
            },
            run =>
            {
                Assert.Equal(TaskType.Repeater, run.Type);
                Assert.False(run.Delete);
                Assert.Equal(schedule.Id, run.Id);
            });
    }

    [Fact]
    public async Task MovingSchedulePreservesNewPlacementAndRemovesOldPlacementAfterRestart()
    {
        var previous = Job();
        _probe.Schedules[previous.Id] = previous;
        var moved = Job();
        moved.Id = previous.Id;
        moved.RequestInfo = SecondProbeUrl;
        using (var db = OpenDatabase())
        {
            var repository = new TaskRepository(db);
            await repository.UpsertRangeAsync([previous]);
            await repository.SaveForDeliveryAsync([moved]);
        }

        _probe.Offline = false;
        using var reopened = OpenDatabase();
        var service = Service(reopened);
        await service.ReconcileAsync(SecondProbeUrl, Ct);
        await service.ReconcileAsync(ProbeUrl, Ct);
        Assert.Empty(_probe.Schedules);

        _probe.Schedules[previous.Id] = previous;
        await service.ReconcileAsync(ProbeUrl, Ct);
        Assert.Empty(_probe.Schedules);
        Assert.Equal(SecondProbeUrl, Assert.Single(await service.GetAllAsync()).RequestInfo);
        Assert.True(_probe.SecondSchedules.ContainsKey(moved.Id));
    }

    [Fact]
    public async Task OfflinePurgeSurvivesRestartAndOtherOrphansCanStillBeAdopted()
    {
        var purged = Job();
        var orphan = Job();
        _probe.Schedules[purged.Id] = purged;
        _probe.Schedules[orphan.Id] = orphan;
        using (var db = OpenDatabase())
        {
            await new TaskRepository(db).UpsertRangeAsync([purged]);
            Assert.True(await Service(db).PurgeAsync(purged.Id, Ct));
            await _probe.FirstFailure.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }

        _probe.Offline = false;
        using var reopened = OpenDatabase();
        var service = Service(reopened);
        await service.ReconcileAsync(ProbeUrl, Ct);
        Assert.Equal(orphan.Id, Assert.Single(await service.GetAllAsync()).Id);
        Assert.False(_probe.Schedules.ContainsKey(purged.Id));

        // A probe restored from an older copy can advertise the purged ID again.
        _probe.Schedules[purged.Id] = purged;
        await service.ReconcileAsync(ProbeUrl, Ct);
        Assert.Equal(orphan.Id, Assert.Single(await service.GetAllAsync()).Id);
        Assert.False(_probe.Schedules.ContainsKey(purged.Id));
    }

    private static TaskInfo Job(TaskType type = TaskType.Scheduler) => new()
    {
        Type = type, RequestInfo = ProbeUrl, Title = "new",
        Start = DateTime.Now.AddHours(-1), End = DateTime.Now.AddHours(1)
    };

    private LiteDbContext OpenDatabase() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Path"] = Path.Combine(_directory, "test.db") })
        .Build());

    private TaskService Service(LiteDbContext db) =>
        new(LogManager.GetCurrentClassLogger(), new TaskRepository(db), _probe, new ChangeNotifier());

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private sealed class TestProbe : IProbeClient
    {
        public volatile bool Offline = true;
        public TaskCompletionSource FirstFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentDictionary<Guid, TaskInfo> Schedules { get; } = new();
        public ConcurrentDictionary<Guid, TaskInfo> SecondSchedules { get; } = new();
        public ConcurrentQueue<TaskInfo> Repeaters { get; } = new();
        public ConcurrentQueue<TaskInfo> FailedRepeaters { get; } = new();
        public ConcurrentQueue<int> SuccessfulBatchSizes { get; } = new();
        public ConcurrentQueue<TaskInfo> SuccessfulCommands { get; } = new();
        public Func<IEnumerable<TaskInfo>, Task>? BeforeApply { get; set; }
        public int TaskIdReads;

        private ConcurrentDictionary<Guid, TaskInfo> SchedulesAt(string url) =>
            url == ProbeUrl ? Schedules : SecondSchedules;

        public async Task PushTasksAsync(string probeUrl, IEnumerable<TaskInfo> tasks, CancellationToken cancellationToken)
        {
            if (Offline)
            {
                foreach (var task in tasks.Where(t => t.Type == TaskType.Repeater && !t.Delete))
                    FailedRepeaters.Enqueue(task);
                FirstFailure.TrySetResult();
                throw new HttpRequestException();
            }

            if (BeforeApply != null) await BeforeApply(tasks);
            SuccessfulBatchSizes.Enqueue(tasks.Count());
            foreach (var item in tasks)
            {
                SuccessfulCommands.Enqueue(item);
                if (item.Delete && item.Type == TaskType.Scheduler) SchedulesAt(probeUrl).TryRemove(item.Id, out _);
                else if (item.Type == TaskType.Scheduler) SchedulesAt(probeUrl)[item.Id] = item;
                else if (item.Delete) continue;
                else Repeaters.Enqueue(item);
            }
        }

        public Task<Guid[]> GetTaskIdsAsync(string probeUrl, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref TaskIdReads);
            return Task.FromResult(SchedulesAt(probeUrl).Keys.ToArray());
        }

        public Task<IReadOnlyList<TaskInfo>> GetTasksAsync(string probeUrl, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<TaskInfo>>(SchedulesAt(probeUrl).Values.ToArray());

        public Task<Identify> CheckInAsync(string probeUrl, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ProbeResultBatch> GetResultsAsync(string probeUrl, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ConfirmResultsAsync(string probeUrl, Guid batchId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> GetTaskStatusRawAsync(string probeUrl, string query, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string> GetProbeStateRawAsync(string probeUrl, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
