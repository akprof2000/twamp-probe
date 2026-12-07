// Ignore Spelling: SPI Twamp

using SPI.Twamp.Server.Contracts;
using SPI.Twamp.Server.Infrastructure;

namespace SPI.Twamp.Server.Abstractions
{
    /// <summary>
    /// Репозиторий задач: доступ к коллекции заданий в хранилище (LiteDB).
    /// Инкапсулирует все операции чтения/записи задач, скрывая детали БД от бизнес-логики.
    /// </summary>
    public interface ITaskRepository
    {
        /// <summary>Сохраняет задачи и ставит изменения в очередь доставки в одной транзакции.</summary>
        Task<IReadOnlyList<TaskInfo>> SaveForDeliveryAsync(IEnumerable<TaskInfo> tasks,
            IReadOnlyDictionary<Guid, ProvisioningTaskKey>? taskKeys = null);

        /// <summary>Импортирует определения с автономной пробы без повторной отправки.</summary>
        Task UpsertRangeAsync(IEnumerable<TaskInfo> tasks);

        /// <summary>Возвращает задачу по идентификатору или <c>null</c>, если её нет.</summary>
        Task<TaskInfo?> GetByIdAsync(Guid id);

        /// <summary>Возвращает все задачи, привязанные к указанной пробе (RequestInfo).</summary>
        Task<IReadOnlyList<TaskInfo>> GetByRequestInfoAsync(string requestInfo);

        /// <summary>Возвращает полный список задач.</summary>
        Task<IReadOnlyList<TaskInfo>> GetAllAsync();

        /// <summary>Возвращает страницу задач и счётчики после фильтрации.</summary>
        Task<TaskPage> GetPageAsync(TaskFilter filter, TaskResultSelection? results, int skip, int take);

        /// <summary>Возвращает идентификаторы задач для массовой операции.</summary>
        Task<IReadOnlyList<Guid>> GetMatchingIdsAsync(TaskFilter filter, TaskResultSelection? results, bool deleted);

        /// <summary>Меняет пометку удаления у существующих задач и сохраняет команды доставки.</summary>
        Task<IReadOnlyList<TaskInfo>> SetDeletedAsync(IEnumerable<Guid> ids, bool deleted);

        /// <summary>Помечает задачи пробы удалёнными и сохраняет команды доставки.</summary>
        Task<IReadOnlyList<TaskInfo>> MarkDeletedByRequestInfoAsync(string requestInfo);

        /// <summary>Убирает локальную копию, отсутствующую на автономной пробе при импорте.</summary>
        Task RemoveAsync(Guid id);

        /// <summary>Стирает определение и сохраняет маркер удаления и команду для пробы.</summary>
        Task<TaskInfo?> PurgeAsync(Guid id, DateTime? deletedBefore = null);

        /// <summary>
        /// Окончательно удаляет из БД все задачи пробы (очистка после удаления пробы,
        /// которая так и не вышла на связь). Возвращает идентификаторы удалённых задач.
        /// </summary>
        Task<IReadOnlyList<Guid>> RemoveByRequestInfoAsync(string requestInfo);

        /// <summary>Читает первые неподтверждённые команды для пробы в порядке сохранения.</summary>
        Task<IReadOnlyList<PendingTaskDelivery>> GetPendingAsync(string requestInfo, int limit);

        /// <summary>Возвращает адреса, которым ещё нужно подтвердить доставку команд.</summary>
        Task<IReadOnlySet<string>> GetPendingAddressesAsync();

        /// <summary>Проверяет, приостановлена ли доставка после удаления пробы.</summary>
        Task<bool> IsDeliverySuspendedAsync(string requestInfo);

        /// <summary>Один раз ставит действующие расписания из старой БД в очередь доставки.</summary>
        Task QueueLegacySchedulesAsync(string requestInfo);

        /// <summary>Сбрасывает отметку обычной доставки при переходе в другой режим.</summary>
        Task ForgetScheduleBackfillAsync(string requestInfo);

        /// <summary>Удаляет только те команды, которые проба подтвердила.</summary>
        Task AcknowledgeAsync(IEnumerable<PendingTaskDelivery> deliveries);

        /// <summary>Возвращает задачи, окончательно снятые с указанной пробы.</summary>
        Task<IReadOnlySet<Guid>> GetRemovedIdsAsync(string requestInfo);

        /// <summary>Восстанавливает задачи, если они всё ещё неизвестны и не были окончательно удалены.</summary>
        Task<int> AdoptAsync(IEnumerable<TaskInfo> tasks);

        /// <summary>Помечает актуальную версию задания удалённой, если уже истёк срок действия.</summary>
        Task<TaskInfo?> ExpireAsync(Guid id, DateTime now);
    }
}
