using LiteDB;
using LiteDB.Async;
using Microsoft.Extensions.Configuration;
using SPI.Twamp.Server.Contracts;
using SPI.Twamp.Server.Infrastructure;
using Xunit;

namespace SPI.Twamp.Tests;

public sealed class TemplateRepositoryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("twamp-templates-");

    [Fact]
    public async Task FailedReplacementPreservesPreviousSetAfterReopeningDatabase()
    {
        ObjectId conflictingId = ObjectId.NewObjectId();
        using (LiteDbContext context = OpenDatabase())
        {
            TemplateRepository repository = new(context);
            await repository.ReplaceSetAsync("current", [new ProbeTemplate { Name = "previous" }]);
            await repository.ReplaceSetAsync("other", [new ProbeTemplate { Id = conflictingId, Name = "other" }]);

            LiteAsyncException error = await Assert.ThrowsAsync<LiteAsyncException>(() =>
                repository.ReplaceSetAsync("current",
                [
                    new ProbeTemplate { Name = "first replacement" },
                    new ProbeTemplate { Id = conflictingId, Name = "conflicting replacement" }
                ]));
            Assert.Equal(LiteException.INDEX_DUPLICATE_KEY, Assert.IsType<LiteException>(error.InnerException).ErrorCode);
        }

        using LiteDbContext reopenedContext = OpenDatabase();
        TemplateRepository reopenedRepository = new(reopenedContext);
        Assert.Equal("previous", Assert.Single(await reopenedRepository.GetBySetAsync("current")).Name);
        Assert.Equal("other", Assert.Single(await reopenedRepository.GetBySetAsync("other")).Name);
    }

    [Fact]
    public async Task ConcurrentReadersAndReplacementsSeeOnlyCompleteSets()
    {
        using LiteDbContext context = OpenDatabase();
        TemplateRepository repository = new(context);
        TemplateRepository otherRepository = new(context);
        const int setSize = 20;

        static IEnumerable<ProbeTemplate> Templates(string version) =>
            Enumerable.Range(0, setSize).Select(_ => new ProbeTemplate { Name = version });

        // Записи в ещё пустую базу тоже должны заменять набор целиком.
        await Task.WhenAll(repository.ReplaceSetAsync("current", Templates("first")),
            otherRepository.ReplaceSetAsync("current", Templates("second")));
        IReadOnlyList<ProbeTemplate> firstSnapshot = await repository.GetAllAsync();
        Assert.Equal(setSize, firstSnapshot.Count);
        _ = Assert.Single(firstSnapshot.Select(template => template.Name).Distinct());

        for (int i = 0; i < 10; i++)
        {
            Task first = repository.ReplaceSetAsync("current", Templates("first"));
            Task second = otherRepository.ReplaceSetAsync("current", Templates("second"));
            Task<IReadOnlyList<ProbeTemplate>> read = repository.GetBySetAsync("current");

            await Task.WhenAll(first, second, read);

            IReadOnlyList<ProbeTemplate> snapshot = await read;
            Assert.Equal(setSize, snapshot.Count);
            _ = Assert.Single(snapshot.Select(template => template.Name).Distinct());
        }
    }

    private LiteDbContext OpenDatabase() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:Path"] = Path.Combine(_directory.FullName, "templates.db")
        })
        .Build());

    public void Dispose() => _directory.Delete(recursive: true);
}
