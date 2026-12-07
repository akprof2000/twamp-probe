namespace SPI.Twamp.Server.Contracts;

/// <summary>Страница задач и счётчики по всей выборке.</summary>
public sealed record TaskPage(IReadOnlyList<TaskInfo> Items, int ActiveTotal, int DeletedTotal);

/// <summary>Включение или исключение задач по снимку последних результатов.</summary>
public sealed record TaskResultSelection(IReadOnlyCollection<Guid> Ids, bool Exclude);
