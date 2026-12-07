using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using NLog;
using SPI.Twamp.Server.Application;
using SPI.Twamp.Server.Contracts;
using SPI.Twamp.Server.Controllers;
using SPI.Twamp.Server.Infrastructure;
using Xunit;

namespace SPI.Twamp.Tests;

public sealed class ProvisioningImportTests : IDisposable
{
    private const string Probe = "http://p:443";
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("twamp-provisioning-");

    [Theory]
    [InlineData("field", "422a8b36-97ed-611d-3409-1396b63e99ca", TaskType.Scheduler)]
    [InlineData("field", "422a8b36-97ed-611d-3409-1396b63e99ca", TaskType.Repeater)]
    [InlineData("", "e20165e7-3455-d4c0-2cb0-ca3249589660", TaskType.Scheduler)]
    [InlineData("", "df9242c8-12ad-3a7a-a5d4-c1d7a6531292", TaskType.Scheduler)]
    public async Task ReimportUsesIdFromExistingDatabaseAndKeepsOtherSetsSeparate(
        string set, string historicalId, TaskType type)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Guid oldId = Guid.Parse(historicalId);
        // Признаки набора не сохранялись в tasksinfo. Фиксированные ID выданы прежним кодом.
        using (var oldDb = OpenDatabase())
        {
            await oldDb.Tasks.InsertAsync(new TaskInfo
            {
                Id = oldId, RequestInfo = Probe, EndNode = "10.0.0.1", Title = "Переименована вручную", Type = type
            });
        }

        using var db = OpenDatabase();
        var service = new ProvisioningService(LogManager.GetCurrentClassLogger(), new TemplateRepository(db));
        var repository = new TaskRepository(db);
        await UploadTemplateAsync(service, set, type, ct);
        await UploadTemplateAsync(service, "other", type, ct);

        var other = await service.GenerateAsync(Csv("R1|IP:10.0.0.1"), "other", ct);
        Guid expectedOtherId = Assert.Single(other.Tasks).Id;
        var import = await service.GenerateAsync(Csv("R1|IP:10.0.0.1"), null, ct);
        await repository.SaveForDeliveryAsync(import.Tasks, import.TaskKeys);
        Assert.Equal(2, (await repository.GetAllAsync()).Count);
        Assert.NotNull(await repository.GetByIdAsync(oldId));
        Assert.NotNull(await repository.GetByIdAsync(expectedOtherId));

        var repeat = await service.GenerateAsync(Csv("R1|IP:10.0.0.1"), null, ct);
        await repository.SaveForDeliveryAsync(repeat.Tasks, repeat.TaskKeys);
        Assert.Equal(2, (await repository.GetAllAsync()).Count);
        Assert.Contains(await repository.GetPendingAsync(Probe, 100), row => row.TaskId == oldId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReimportPreservesIdFromRemovalOrOrderedReceipt(bool removed)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Guid oldId = new("422a8b36-97ed-611d-3409-1396b63e99ca");
        using var db = OpenDatabase();
        var service = new ProvisioningService(LogManager.GetCurrentClassLogger(), new TemplateRepository(db));
        var repository = new TaskRepository(db);
        await UploadTemplateAsync(service, "field", TaskType.Scheduler, ct);
        if (removed)
        {
            await db.Tasks.InsertAsync(new TaskInfo { Id = oldId, RequestInfo = Probe });
            Assert.NotNull(await repository.PurgeAsync(oldId));
            await repository.AcknowledgeAsync(await repository.GetPendingAsync(Probe, 100));
        }
        else
        {
            await db.ScheduleReceipts.InsertAsync(new ScheduleReceipt
            {
                Probe = Probe, Tasks = new Dictionary<string, string> { [oldId.ToString("N")] = "old fingerprint" }
            });
        }

        var import = await service.GenerateAsync(Csv("R1|IP:10.0.0.1"), "field", ct);
        await repository.SaveForDeliveryAsync(import.Tasks, import.TaskKeys);
        Assert.Equal(oldId, Assert.Single(await repository.GetAllAsync()).Id);
    }

    [Fact]
    public async Task SeparateImportsDoNotClaimTheOtherSetsLegacyId()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Guid oldId = new("9f8b36a7-2275-9a08-50e6-afc71d70e4fe");
        using var db = OpenDatabase();
        var service = new ProvisioningService(LogManager.GetCurrentClassLogger(), new TemplateRepository(db));
        var repository = new TaskRepository(db);
        await db.Tasks.InsertAsync(new TaskInfo
        {
            Id = oldId, RequestInfo = Probe, EndNode = "10.0.0.1", Title = "R1-10.0.0.1-C"
        });
        await UploadTemplateAsync(service, "A", TaskType.Scheduler, ct, "B/C");
        await UploadTemplateAsync(service, "A/B", TaskType.Scheduler, ct, "C");

        foreach (string set in new[] { "A", "A/B", "A" })
        {
            var import = await service.GenerateAsync(Csv("R1|IP:10.0.0.1"), set, ct);
            await repository.SaveForDeliveryAsync(import.Tasks, import.TaskKeys);
        }

        var rows = await repository.GetAllAsync();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, task => task.Id == oldId && task.Title == "R1-10.0.0.1-C");
        Assert.Contains(rows, task => task.Id != oldId && task.Title == "R1-10.0.0.1-B/C");

        Assert.NotNull(await repository.PurgeAsync(oldId));
        await repository.AcknowledgeAsync(await repository.GetPendingAsync(Probe, 100));
        var afterPurge = await service.GenerateAsync(Csv("R1|IP:10.0.0.1"), "A/B", ct);
        await repository.SaveForDeliveryAsync(afterPurge.Tasks, afterPurge.TaskKeys);
        Assert.NotNull(await repository.GetByIdAsync(oldId));
    }

    [Fact]
    public async Task UploadRoutersReturnsConflictForAnUnboundAmbiguousLegacyRemoval()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Guid oldId = new("9f8b36a7-2275-9a08-50e6-afc71d70e4fe");
        using var db = OpenDatabase();
        var logger = LogManager.GetCurrentClassLogger();
        var service = new ProvisioningService(logger, new TemplateRepository(db));
        var repository = new TaskRepository(db);
        await db.Tasks.InsertAsync(new TaskInfo { Id = oldId, RequestInfo = Probe });
        Assert.NotNull(await repository.PurgeAsync(oldId));
        await repository.AcknowledgeAsync(await repository.GetPendingAsync(Probe, 100));
        await UploadTemplateAsync(service, "A/B", TaskType.Scheduler, ct, "C");
        var controller = new ProvisioningController(logger, new TaskService(logger, repository, null!, new ChangeNotifier()),
            null!, service);
        using var body = Csv("R1|IP:10.0.0.1");
        var file = new FormFile(body, 0, body.Length, "file", "routers.csv");

        Assert.IsType<ConflictObjectResult>(await controller.UploadRouters(file, "A/B", ct));
        Assert.Empty(await repository.GetAllAsync());
        Assert.Empty(await repository.GetPendingAsync(Probe, 100));
        Assert.Contains(oldId, await repository.GetRemovedIdsAsync(Probe));
    }

    [Fact]
    public async Task PreviewCsvCanBeImportedThroughTheManualCsvPath()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var db = OpenDatabase();
        var logger = LogManager.GetCurrentClassLogger();
        var service = new ProvisioningService(logger, new TemplateRepository(db));
        var repository = new TaskRepository(db);
        await UploadTemplateAsync(service, "field", TaskType.Scheduler, ct);
        await db.Cleanups.InsertAsync(new PendingProbeCleanup { RequestInfo = Probe });
        var report = new ReportService(logger, null!, new TaskService(logger, repository, null!, new ChangeNotifier()));

        var preview = await service.GenerateAsync(Csv("R1|IP:10.0.0.1"), "field", ct);
        byte[] exported = service.BuildCsv(preview.Tasks);
        Assert.Empty(await repository.GetAllAsync());

        Assert.Empty(await report.ImportCsvAsync(new MemoryStream(exported), "preview.csv", ";", "dd.MM.yyyy HH:mm", ct));
        var task = Assert.Single(await repository.GetAllAsync());
        Assert.Equal(Probe, task.RequestInfo);
        Assert.Equal("10.0.0.1", task.EndNode);
        Assert.NotEqual(Assert.Single(preview.Tasks).Id, task.Id);
    }

    private LiteDbContext OpenDatabase() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Database:Path"] = Path.Combine(_directory.FullName, "provisioning.db")
    }).Build());

    private static async Task UploadTemplateAsync(ProvisioningService service, string set, TaskType type, CancellationToken ct,
        string name = "d46")
    {
        var result = await service.UploadTemplatesAsync(Csv($"type; PROBE ;NAME\n{type};{Probe};{name}\n"), set, ct);
        Assert.True(result.Ok, string.Join('\n', result.Errors));
    }

    private static MemoryStream Csv(string csv) => new(Encoding.UTF8.GetBytes(csv));

    public void Dispose() => _directory.Delete(recursive: true);
}
