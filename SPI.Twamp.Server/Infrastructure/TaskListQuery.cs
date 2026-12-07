using System.Text.RegularExpressions;
using LiteDB;
using LiteDB.Async;
using SPI.Twamp.Server.Contracts;

namespace SPI.Twamp.Server.Infrastructure;

/// <summary>Фильтрация задач без загрузки их определений целиком.</summary>
internal sealed class TaskListQuery(ILiteCollectionAsync<TaskInfo> tasks)
{
    private const string UnsupportedText = @"[^\x00-\x7f\u0410-\u044f\u0401\u0451]";
    private static readonly TaskInfo Defaults = new();
    private static readonly BsonExpression IsDeleted = BsonExpression.Create("$.Delete = true");
    private static readonly BsonExpression IsActive = BsonExpression.Create("$.Delete = false OR $.Delete = null");
    private const string StatusSource = "COALESCE($.Delete, false)";
    private static readonly BsonExpression IndexedDeleted = BsonExpression.Create(StatusSource + " = true");

    // Составной ключ сохраняет двоичный порядок названий и ID. Длинные названия
    // и строки вне проверенного алфавита исключены из индексированного пути.
    private static readonly string SortableTitle = $"COALESCE($.Title, {new BsonValue(Defaults.Title)})";
    private static readonly string OrderSource = $"IIF(LENGTH({SortableTitle}) <= 128 AND " +
        $"IS_MATCH({SortableTitle}, {new BsonValue(UnsupportedText)}) = false, {{title:UPPER({SortableTitle}),id:$._id}}, null)";
    private static readonly BsonExpression TitleOrder = BsonExpression.Create(OrderSource);
    private static readonly BsonExpression NoTitleOrder = BsonExpression.Create(OrderSource + " = null");

    internal static async Task EnsureIndexesAsync(ILiteCollectionAsync<TaskInfo> tasks)
    {
        await tasks.EnsureIndexAsync("taskPageTitle", TitleOrder);
        await tasks.EnsureIndexAsync("taskPageStatus", BsonExpression.Create(StatusSource));
    }

    public async Task<TaskPage> ReadPageAsync(TaskFilter filter, TaskResultSelection? results, int skip, int take)
    {
        var selection = await CreateSelectionAsync(filter, results, requiredDeleted: null, sortByTitle: true);
        if (selection == null) return new TaskPage([], 0, 0);

        if (selection.UseDatabaseText)
        {
            int total = await Query(selection, useStatusIndex: true).CountAsync();
            int deleted = filter.Status switch
            {
                "active" => 0,
                "deleted" => total,
                _ => total == 0 ? 0 : await Query(selection, useStatusIndex: true).Where(IndexedDeleted).CountAsync()
            };
            IReadOnlyList<TaskInfo> page = skip >= total
                ? []
                : await Query(selection).OrderBy(TitleOrder).Skip(skip).Limit(take).ToListAsync();
            return new TaskPage(page, total - deleted, deleted);
        }

        var matching = await ReadMatchingFieldsAsync(selection, filter);
        Guid[] ids = [.. matching.OrderBy(x => x.Title ?? Defaults.Title, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Id)
            .Skip(skip).Take(take).Select(x => x.Id)];
        IReadOnlyList<TaskInfo> rows = await ReadPageDefinitionsAsync(ids);
        int deletedCount = matching.Count(x => x.Delete);
        return new TaskPage(rows, matching.Count - deletedCount, deletedCount);
    }

    public async Task<IReadOnlyList<Guid>> ReadIdsAsync(TaskFilter filter, TaskResultSelection? results, bool deleted)
    {
        var selection = await CreateSelectionAsync(filter, results, deleted, sortByTitle: false);
        if (selection == null) return [];
        if (selection.UseDatabaseText) return await Query(selection).Select(t => t.Id).ToListAsync();

        return [.. (await ReadMatchingFieldsAsync(selection, filter)).Select(t => t.Id)];
    }

    private async Task<Selection?> CreateSelectionAsync(TaskFilter filter, TaskResultSelection? results,
        bool? requiredDeleted, bool sortByTitle)
    {
        bool? filterDeleted = filter.Status switch { "active" => false, "deleted" => true, _ => null };
        if (requiredDeleted != null && filterDeleted != null && requiredDeleted != filterDeleted) return null;
        if (!TryEnum<TaskType>(filter.Type, out var type) || !TryEnum<TaskMode>(filter.Mode, out var mode)) return null;
        if (results is { Exclude: false, Ids.Count: 0 }) return null;

        List<BsonExpression> where = [];
        bool? deleted = requiredDeleted ?? filterDeleted;
        if (type is { } typeValue) where.Add(EnumMatch(nameof(TaskInfo.Type), typeValue, Defaults.Type));
        if (mode is { } modeValue) where.Add(EnumMatch(nameof(TaskInfo.Mode), modeValue, Defaults.Mode));
        if (results is { Ids.Count: > 0 })
        {
            var ids = new BsonArray(results.Ids.Select(id => (BsonValue)id));
            where.Add(BsonExpression.Create(results.Exclude ? "IIF($._id IN @0, false, true) = true" : "$._id IN @0", ids));
        }

        var fields = new[]
        {
            new TextFilter(nameof(TaskInfo.Title), Defaults.Title, filter.Title),
            new TextFilter(nameof(TaskInfo.RequestInfo), Defaults.RequestInfo, filter.Probe),
            new TextFilter(nameof(TaskInfo.EndNode), Defaults.EndNode, filter.Node)
        };
        var requested = fields.Where(f => !string.IsNullOrEmpty(f.Term)).ToArray();
        if (requested.Any(f => HasUnsupportedCharacters(f.Term!))) return new Selection(where, deleted, false);

        // Для ASCII и русского алфавита UPPER даёт тот же результат, что OrdinalIgnoreCase.
        // Остальные строки обрабатываются .NET на проекции без параметров задания.
        var baseSelection = new Selection(where, deleted, true);
        if (sortByTitle && await Query(baseSelection).Where(NoTitleOrder).ExistsAsync())
            return baseSelection with { UseDatabaseText = false };

        var checkedFields = requested.Where(f => !sortByTitle || f.Name != nameof(TaskInfo.Title)).ToArray();
        if (checkedFields.Length > 0)
        {
            var unsupported = string.Join(" OR ", checkedFields.Select(f => $"IS_MATCH($.{f.Name}, @0) = true"));
            if (await Query(baseSelection).Where(BsonExpression.Create(unsupported, UnsupportedText)).ExistsAsync())
                return baseSelection with { UseDatabaseText = false };
        }

        foreach (var field in requested)
        {
            var expression = $"IS_MATCH(UPPER(COALESCE($.{field.Name}, @0)), @1) = true";
            where.Add(BsonExpression.Create(expression, field.Default, Regex.Escape(field.Term!.ToUpperInvariant())));
        }
        return baseSelection;
    }

    private ILiteQueryableAsync<TaskInfo> Query(Selection selection, bool useStatusIndex = false)
    {
        var query = tasks.Query();
        if (selection.Deleted is { } deleted)
        {
            var status = useStatusIndex
                ? BsonExpression.Create(StatusSource + " = @0", deleted)
                : deleted ? IsDeleted : IsActive;
            query.Where(status);
        }
        foreach (var expression in selection.Where) query.Where(expression);
        return query;
    }

    private async Task<IReadOnlyList<TaskListFields>> ReadMatchingFieldsAsync(Selection selection, TaskFilter filter)
    {
        var rows = await Query(selection).Select(t => new TaskListFields
        {
            Id = t.Id, Title = t.Title, RequestInfo = t.RequestInfo, EndNode = t.EndNode, Delete = t.Delete
        }).ToListAsync();
        rows.RemoveAll(t => !Contains(t.Title ?? Defaults.Title, filter.Title) ||
            !Contains(t.RequestInfo ?? Defaults.RequestInfo, filter.Probe) ||
            !Contains(t.EndNode ?? Defaults.EndNode, filter.Node));
        return rows;
    }

    private async Task<IReadOnlyList<TaskInfo>> ReadPageDefinitionsAsync(Guid[] ids)
    {
        if (ids.Length == 0) return [];
        var rows = (await tasks.FindAsync(QueryByIds(ids))).ToDictionary(t => t.Id);
        return [.. ids.Select(id => rows[id])];
    }

    private static BsonExpression QueryByIds(IEnumerable<Guid> ids) =>
        BsonExpression.Create("$._id IN @0", new BsonArray(ids.Select(id => (BsonValue)id)));

    private static bool Contains(string value, string? term) =>
        string.IsNullOrEmpty(term) || value.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static bool HasUnsupportedCharacters(string value) =>
        value.Any(c => c is not (<= '\x7f' or >= '\u0410' and <= '\u044f' or '\u0401' or '\u0451'));

    private static bool TryEnum<T>(string? value, out T? parsed) where T : struct, Enum
    {
        parsed = null;
        if (string.IsNullOrEmpty(value)) return true;
        if (!Enum.TryParse<T>(value, true, out var result) ||
            !result.ToString().Equals(value, StringComparison.OrdinalIgnoreCase)) return false;
        parsed = result;
        return true;
    }

    private static BsonExpression EnumMatch<T>(string name, T value, T defaultValue) where T : struct, Enum
    {
        string expression = EqualityComparer<T>.Default.Equals(value, defaultValue)
            ? $"($.{name} = @0 OR $.{name} = null)"
            : $"$.{name} = @0";
        return BsonExpression.Create(expression, new BsonValue(value.ToString()));
    }

    private sealed record TextFilter(string Name, string Default, string? Term);
    private sealed record Selection(IReadOnlyList<BsonExpression> Where, bool? Deleted, bool UseDatabaseText);
    private sealed class TaskListFields
    {
        public Guid Id { get; init; }
        public string? Title { get; init; }
        public string? RequestInfo { get; init; }
        public string? EndNode { get; init; }
        public bool Delete { get; init; }
    }
}
