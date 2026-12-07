using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using NLog;
using SPI.Twamp.Server.Abstractions;
using SPI.Twamp.Server.Application;
using SPI.Twamp.Server.Contracts;
using SPI.Twamp.Server.Controllers;
using SPI.Twamp.Server.Infrastructure;
using Xunit;

namespace SPI.Twamp.Tests;

public sealed class TaskPageTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory().FullName;
    private readonly Status _status = new();

    [Fact]
    public async Task FiltersCountAllMatchingRowsAndPageInStableOrdinalOrder()
    {
        using var db = OpenDatabase();
        var a = Job(1, "альфа");
        var aUpper = Job(2, "Альфа", deleted: true);
        var z = Job(3, "Я");
        var punctuation = Job(4, "[");
        var filteredOut = Job(5, "x");
        filteredOut.Mode = TaskMode.WinPing;
        await new TaskRepository(db).UpsertRangeAsync([z, aUpper, punctuation, a, filteredOut]);

        var page = Json(await Controller(db).TasksPage(skip: 1, take: 2, filter: new TaskFilter
        {
            Status = "all", Type = "sChEdUlEr", Mode = "twamp", Probe = "PROBE-A", Node = "%_["
        }));

        Assert.Equal(4, page.GetProperty("Total").GetInt32());
        Assert.Equal(3, page.GetProperty("ActiveTotal").GetInt32());
        Assert.Equal(1, page.GetProperty("DeletedTotal").GetInt32());
        Assert.Equal([a.Id, aUpper.Id], ItemIds(page));
        Assert.Equal("Scheduler", page.GetProperty("Items")[0].GetProperty("Type").GetString());

        var invalidEnum = Json(await Controller(db).TasksPage(filter: new TaskFilter { Type = "1" }));
        Assert.Equal(0, invalidEnum.GetProperty("Total").GetInt32());
    }

    [Fact]
    public async Task UnicodeCandidatesAndSearchKeepOrdinalSubstringAndSort()
    {
        using var db = OpenDatabase();
        var rows = new[]
        {
            Job(3, "PS"), Job(2, "Pſ"), Job(4, "pS😀"), Job(5, "pS\uE000"),
            Job(6, "Xé"), Job(7, "Xe\u0301"), Job(8, "Σ"), Job(9, "ς"),
            Job(10, new string('A', 600) + "PS")
        };
        await new TaskRepository(db).UpsertRangeAsync(rows.Reverse());

        foreach (string term in new[] { "ps", "XÉ", "Σ", "" })
        {
            var expected = rows.Where(t => t.Title.Contains(term, StringComparison.OrdinalIgnoreCase))
                .OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Id).Select(t => t.Id).ToArray();
            var actual = Json(await Controller(db).TasksPage(skip: 1, take: 3, filter: new TaskFilter { Title = term }));
            Assert.Equal(expected.Length, actual.GetProperty("Total").GetInt32());
            Assert.Equal(expected.Skip(1).Take(3), ItemIds(actual));
        }
    }

    [Fact]
    public async Task TurkishDatabaseCollationDoesNotChangeOrdinalComparison()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            using var db = OpenDatabase();
            var repository = new TaskRepository(db);
            var lower = Job(1, "i");
            var upper = Job(2, "I");
            var dotted = Job(3, "İ");
            var dotless = Job(4, "ı");
            await repository.UpsertRangeAsync([Job(5, "Z"), upper, lower]);
            var controller = Controller(db);
            var native = Json(await controller.TasksPage(filter: new TaskFilter { Title = "i" }));
            Assert.Equal([lower.Id, upper.Id], ItemIds(native));
            await repository.UpsertRangeAsync([dotless, dotted]);
            var fallback = Json(await controller.TasksPage(filter: new TaskFilter { Title = "I" }));
            Assert.Equal([lower.Id, upper.Id], ItemIds(fallback));
        }
        finally { CultureInfo.CurrentCulture = previousCulture; }
    }

    [Fact]
    public async Task OutcomeAndErrorFiltersUseTheSameSnapshotAsTheReturnedLastResult()
    {
        using var db = OpenDatabase();
        var missing = Job(1, "a");
        var legacyError = Job(2, "b", deleted: true);
        var explicitNone = Job(3, "c");
        var success = Job(4, "d");
        await new TaskRepository(db).UpsertRangeAsync([missing, legacyError, explicitNone, success]);
        var now = DateTime.UtcNow;
        _status.Results[legacyError.Id] = new TaskLastResult(now, true, null, 12, "Ошибка [50%]");
        _status.Results[explicitNone.Id] = new TaskLastResult(now, false, "none", null, null);
        _status.Results[success.Id] = new TaskLastResult(now, false, "Success", 0, null);

        var none = Json(await Controller(db).TasksPage(filter: new TaskFilter { Status = "all", Outcome = "NONE" }));
        Assert.Equal([missing.Id, explicitNone.Id], ItemIds(none));
        Assert.Equal(JsonValueKind.Null, none.GetProperty("Items")[0].GetProperty("Last").ValueKind);
        Assert.Equal("none", none.GetProperty("Items")[1].GetProperty("Last").GetProperty("Outcome").GetString());

        var errors = Json(await Controller(db).TasksPage(filter: new TaskFilter
        {
            Status = "all", Outcome = "ERROR", Error = "ОШИБКА [50%"
        }));
        Assert.Equal([legacyError.Id], ItemIds(errors));
        Assert.Equal(1, errors.GetProperty("DeletedTotal").GetInt32());
        Assert.Equal(12, errors.GetProperty("Items")[0].GetProperty("Last").GetProperty("ExitCode").GetInt32());
    }

    [Fact]
    public async Task BulkAppliesTheSameFiltersAndAffectsOnlyRowsThatChangeState()
    {
        using var db = OpenDatabase();
        var repository = new TaskRepository(db);
        var target = Job(1, "Задача");
        var noResult = Job(2, "Задача");
        var deleted = Job(3, "Задача", deleted: true);
        await repository.UpsertRangeAsync([target, noResult, deleted]);
        var now = DateTime.UtcNow;
        _status.Results[target.Id] = new TaskLastResult(now, true, "TimedOut", 0, "предел");
        _status.Results[deleted.Id] = _status.Results[target.Id];

        var filter = new TaskFilter { Status = "all", Title = "ЗАДАЧ", Outcome = "timedout", Error = "ПРЕД" };
        var ct = TestContext.Current.CancellationToken;
        var response = Json(await Controller(db).TasksBulk("delete", filter, ct));
        Assert.Equal(1, response.GetProperty("Affected").GetInt32());
        Assert.True((await repository.GetByIdAsync(target.Id))!.Delete);
        Assert.False((await repository.GetByIdAsync(noResult.Id))!.Delete);
    }

    [Fact]
    public async Task PageBoundsAndDefaultStatusArePreserved()
    {
        using var db = OpenDatabase();
        await new TaskRepository(db).UpsertRangeAsync(Enumerable.Range(1, 502)
            .Select(i => Job(i, $"task {i:D4}", deleted: i == 502)));
        var controller = Controller(db);
        var maximum = Json(await controller.TasksPage(skip: -1, take: 1000));
        Assert.Equal(501, maximum.GetProperty("Total").GetInt32());
        Assert.Equal(500, maximum.GetProperty("Items").GetArrayLength());

        var minimum = Json(await controller.TasksPage(skip: 500, take: 0));
        Assert.Single(ItemIds(minimum));
        var afterLast = Json(await controller.TasksPage(skip: int.MaxValue));
        Assert.Empty(ItemIds(afterLast));
        Assert.Equal(501, afterLast.GetProperty("ActiveTotal").GetInt32());
    }

    private static TaskInfo Job(int id, string title, bool deleted = false) => new()
    {
        Id = new Guid(id, 0, 0, new byte[8]),
        Title = title,
        RequestInfo = "http://probe-a:7050",
        EndNode = "target%_[1]",
        End = DateTime.UtcNow.AddDays(1),
        Delete = deleted
    };

    private LiteDbContext OpenDatabase() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Path"] = Path.Combine(_directory, "tasks.db") })
        .Build());

    private TasksController Controller(LiteDbContext db)
    {
        var logger = LogManager.GetCurrentClassLogger();
        return new TasksController(logger, new TaskService(logger, new TaskRepository(db), null!, new ChangeNotifier()), _status);
    }

    private static JsonElement Json(ActionResult response) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(response).Value);

    private static Guid[] ItemIds(JsonElement response) =>
        [.. response.GetProperty("Items").EnumerateArray().Select(i => i.GetProperty("Id").GetGuid())];

    public void Dispose() => Directory.Delete(_directory, true);

    private sealed class Status : IProbeStatusProvider
    {
        public Dictionary<Guid, TaskLastResult> Results { get; } = new();
        public IReadOnlyDictionary<Guid, TaskLastResult> GetLastResults() => Results;
        public IReadOnlyDictionary<string, ProbePollState> GetStates() => new Dictionary<string, ProbePollState>();
    }
}
