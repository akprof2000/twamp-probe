using SPI.Twamp.Server.Contracts;

namespace SPI.Twamp.Server.Infrastructure;

/// <summary>Сохранённая команда SetJobs с неизменяемым идентификатором для подтверждения.</summary>
public sealed class PendingTaskDelivery
{
    /// <summary>Ключ команды, определяющий порядок доставки.</summary>
    public long Id { get; set; }
    /// <summary>Адрес пробы для выборки её команд.</summary>
    public string RequestInfo { get; set; } = "";
    /// <summary>Идентификатор задачи для отмены устаревших команд.</summary>
    public Guid TaskId { get; set; }
    /// <summary>Уникальный идентификатор команды для подтверждения и повторной отправки.</summary>
    public Guid CommandId { get; set; } = Guid.NewGuid();
    /// <summary>Определение задачи, отправляемое на пробу.</summary>
    public TaskInfo Task { get; set; } = new();
}

internal sealed class ProbeTaskRemoval
{
    public static string Key(Guid taskId, string requestInfo) => taskId.ToString("N") + "|" + requestInfo;

    public string Id { get; set; } = "";
    public Guid TaskId { get; set; }
    public string RequestInfo { get; set; } = "";
}
