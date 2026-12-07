// Ignore Spelling: SPI Twamp

using LiteDB;
using LiteDB.Async;
using SPI.Twamp.Server.Contracts;

namespace SPI.Twamp.Server.Infrastructure
{
    /// <summary>
    /// Контекст базы данных LiteDB: единственный владелец подключения к файлу БД.
    /// Предоставляет типизированные коллекции репозиториям, скрывая имена коллекций
    /// и строку подключения в одном месте.
    /// </summary>
    public sealed class LiteDbContext : IDisposable
    {
        private readonly LiteDatabaseAsync _db;

        /// <summary>Открывает (или создаёт) файл БД по пути из конфигурации («Database:Path»).</summary>
        public LiteDbContext(IConfiguration configuration)
        {
            string path = configuration["Database:Path"] ?? "TWamp.db";
            _db = new LiteDatabaseAsync(new ConnectionString(path), new BsonMapper());
        }

        /// <summary>Коллекция съёмников.</summary>
        public ILiteCollectionAsync<CollectorRegistration> Collectors => _db.GetCollection<CollectorRegistration>("collectors");
        /// <summary>Упорядоченные назначения, доставляемые на съёмники и пробы.</summary>
        public ILiteCollectionAsync<ProbeRouteRecord> ProbeRoutes => _db.GetCollection<ProbeRouteRecord>("probe_routes");
        /// <summary>Подтверждённые определения расписаний автономных проб.</summary>
        public ILiteCollectionAsync<ScheduleReceipt> ScheduleReceipts => _db.GetCollection<ScheduleReceipt>("schedule_receipts");

        /// <summary>Коллекция задач.</summary>
        public ILiteCollectionAsync<TaskInfo> Tasks => TaskRows(_db);

        internal static ILiteCollectionAsync<TaskInfo> TaskRows(ILiteDatabaseAsync db) => db.GetCollection<TaskInfo>("tasksinfo");
        internal static ILiteCollectionAsync<PendingTaskDelivery> TaskDeliveries(ILiteDatabaseAsync db) =>
            db.GetCollection<PendingTaskDelivery>("task_deliveries");
        internal static ILiteCollectionAsync<ProbeTaskRemoval> TaskRemovals(ILiteDatabaseAsync db) =>
            db.GetCollection<ProbeTaskRemoval>("probe_task_removals");
        internal static ILiteCollectionAsync<BsonDocument> TaskDeliveryUpgrades(ILiteDatabaseAsync db) =>
            db.GetCollection("task_delivery_upgrades");
        internal static ILiteCollectionAsync<BsonDocument> DeliverySuspensions(ILiteDatabaseAsync db) =>
            db.GetCollection("probe_delivery_suspensions");
        internal static ILiteCollectionAsync<Client> ClientRows(ILiteDatabaseAsync db) => db.GetCollection<Client>("clients");
        internal static ILiteCollectionAsync<PendingProbeCleanup> CleanupRows(ILiteDatabaseAsync db) =>
            db.GetCollection<PendingProbeCleanup>("probe_cleanups");
        internal ILiteCollectionAsync<PendingTaskDelivery> PendingDeliveries => TaskDeliveries(_db);
        internal ILiteCollectionAsync<ProbeTaskRemoval> RemovedTaskRows => TaskRemovals(_db);
        internal ILiteCollectionAsync<BsonDocument> TaskDeliveryUpgradeRows => TaskDeliveryUpgrades(_db);
        internal ILiteCollectionAsync<BsonDocument> SuspendedDeliveryRows => DeliverySuspensions(_db);
        internal SemaphoreSlim TaskWrites { get; } = new(1);

        /// <summary>Коллекция подтверждённых проб (клиентов).</summary>
        public ILiteCollectionAsync<Client> Clients => ClientRows(_db);

        /// <summary>Коллекция неопознанных проб, ожидающих подтверждения.</summary>
        public ILiteCollectionAsync<Identify> Identify => _db.GetCollection<Identify>("identify");

        /// <summary>Коллекция результатов зондирования.</summary>
        public ILiteCollectionAsync<ActionData> Actions => _db.GetCollection<ActionData>("actiondata");

        /// <summary>Коллекция шаблонов задач.</summary>
        public ILiteCollectionAsync<ProbeTemplate> Templates => GetTemplates(_db);

        internal static ILiteCollectionAsync<ProbeTemplate> GetTemplates(ILiteDatabaseAsync database) =>
            database.GetCollection<ProbeTemplate>("templates");

        internal SemaphoreSlim TemplateWriteLock { get; } = new(1, 1);

        internal async Task<T> InTransactionAsync<T>(Func<ILiteDatabaseAsync, Task<T>> write)
        {
            using var transaction = await _db.BeginTransactionAsync();
            try
            {
                T result = await write(transaction);
                if (!await transaction.CommitAsync())
                    throw new InvalidOperationException("Не удалось зафиксировать транзакцию LiteDB.");
                return result;
            }
            catch (Exception transactionError)
            {
                try { await transaction.RollbackAsync(); }
                catch (Exception rollbackError) { throw new AggregateException(transactionError, rollbackError); }
                throw;
            }
        }

        /// <summary>Коллекция разобранной статистики замеров.</summary>
        public ILiteCollectionAsync<StatRecord> Stats => _db.GetCollection<StatRecord>("stats");

        /// <summary>Коллекция отложенных очисток удалённых проб.</summary>
        public ILiteCollectionAsync<PendingProbeCleanup> Cleanups => CleanupRows(_db);

        /// <summary>
        /// Переносит накопленные изменения из WAL-журнала (файл «*-log.db») в основную
        /// базу и очищает журнал. Без периодического вызова журнал растёт бесконечно
        /// при интенсивной записи результатов.
        /// </summary>
        public Task CheckpointAsync() => _db.CheckpointAsync();

        /// <summary>Закрывает подключение к БД.</summary>
        public void Dispose()
        {
            _db.Dispose();
            TaskWrites.Dispose();
            TemplateWriteLock.Dispose();
        }
    }
}
