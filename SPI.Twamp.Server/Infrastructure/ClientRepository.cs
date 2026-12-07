// Ignore Spelling: SPI Twamp

using LiteDB;
using SPI.Twamp.Server.Abstractions;
using SPI.Twamp.Server.Contracts;

namespace SPI.Twamp.Server.Infrastructure
{
    /// <summary>
    /// Реализация <see cref="IClientRepository"/> поверх LiteDB (коллекции clients и identify).
    /// </summary>
    public sealed class ClientRepository(LiteDbContext context) : IClientRepository
    {
        private readonly LiteDbContext _context = context;

        /// <inheritdoc/>
        public async Task<IReadOnlyList<Client>> GetAllAsync()
        {
            IEnumerable<Client> data = await _context.Clients.FindAllAsync();
            return [.. data];
        }

        /// <inheritdoc/>
        public async Task<Client?> GetByRequestInfoAsync(string requestInfo) =>
            await _context.Clients.FindOneAsync(x => x.RequestInfo == requestInfo);

        /// <inheritdoc/>
        public async Task<bool> ExistsAsync(string requestInfo) =>
            await _context.Clients.ExistsAsync(x => x.RequestInfo == requestInfo);

        /// <inheritdoc/>
        public async Task InsertAsync(Client client)
        {
            await _context.TaskWrites.WaitAsync();
            try
            {
                await _context.InTransactionAsync(async db =>
                {
                    await LiteDbContext.ClientRows(db).InsertAsync(client);
                    await LiteDbContext.DeliverySuspensions(db).DeleteAsync(client.RequestInfo);
                    return true;
                });
            }
            finally { _context.TaskWrites.Release(); }
        }

        /// <inheritdoc/>
        public async Task UpdateAsync(Client client) => _ = await _context.Clients.UpdateAsync(client);

        /// <inheritdoc/>
        public async Task<bool> DeleteAsync(string requestInfo) =>
            await _context.Clients.DeleteManyAsync(x => x.RequestInfo == requestInfo) > 0;

        /// <inheritdoc/>
        public async Task<IReadOnlyList<Identify>> GetUnidentifiedAsync()
        {
            IEnumerable<Identify> data = await _context.Identify.FindAllAsync();
            return [.. data];
        }

        /// <inheritdoc/>
        public async Task<bool> IdentifyExistsAsync(string requestInfo) =>
            await _context.Identify.ExistsAsync(x => x.RequestInfo == requestInfo);

        /// <inheritdoc/>
        public async Task<Identify?> GetIdentifyAsync(string requestInfo) =>
            await _context.Identify.FindOneAsync(x => x.RequestInfo == requestInfo);

        /// <inheritdoc/>
        public async Task AddIdentifyAsync(Identify identify) => _ = await _context.Identify.InsertAsync(identify);

        /// <inheritdoc/>
        public async Task<bool> UnregisterAsync(string requestInfo)
        {
            await _context.TaskWrites.WaitAsync();
            try
            {
                return await _context.InTransactionAsync(async db =>
                {
                    if (await LiteDbContext.ClientRows(db).DeleteManyAsync(c => c.RequestInfo == requestInfo) == 0)
                        return false;

                    await LiteDbContext.TaskDeliveries(db).DeleteManyAsync(d => d.RequestInfo == requestInfo && !d.Task.Delete);
                    await LiteDbContext.DeliverySuspensions(db).UpsertAsync(new BsonDocument { ["_id"] = requestInfo });
                    var cleanups = LiteDbContext.CleanupRows(db);
                    await cleanups.DeleteManyAsync(c => c.RequestInfo == requestInfo);
                    await cleanups.InsertAsync(new PendingProbeCleanup { RequestInfo = requestInfo });
                    return true;
                });
            }
            finally { _context.TaskWrites.Release(); }
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<PendingProbeCleanup>> GetCleanupsAsync()
        {
            IEnumerable<PendingProbeCleanup> data = await _context.Cleanups.FindAllAsync();
            return [.. data];
        }

        /// <inheritdoc/>
        public async Task RemoveCleanupAsync(string requestInfo) =>
            _ = await _context.Cleanups.DeleteManyAsync(x => x.RequestInfo == requestInfo);

        /// <inheritdoc/>
        public async Task RemoveIdentifyAsync(string requestInfo)
        {
            // Пустой адрес — вычищаем битые записи (без RequestInfo): их иначе
            // невозможно ни подтвердить, ни отклонить из интерфейса.
            _ = string.IsNullOrEmpty(requestInfo)
                ? await _context.Identify.DeleteManyAsync(x => x.RequestInfo == null || x.RequestInfo == "")
                : await _context.Identify.DeleteManyAsync(x => x.RequestInfo == requestInfo);
        }
    }
}
