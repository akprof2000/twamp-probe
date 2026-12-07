// Ignore Spelling: SPI Twamp

using LiteDB.Async;
using SPI.Twamp.Server.Abstractions;
using SPI.Twamp.Server.Contracts;

namespace SPI.Twamp.Server.Infrastructure
{
    /// <summary>
    /// Реализация <see cref="ITemplateRepository"/> поверх LiteDB (наборы шаблонов).
    /// </summary>
    public sealed class TemplateRepository(LiteDbContext context) : ITemplateRepository
    {
        private readonly LiteDbContext _context = context;

        /// <inheritdoc/>
        public async Task ReplaceSetAsync(string setName, IEnumerable<ProbeTemplate> templates)
        {
            List<ProbeTemplate> list = [.. templates];
            // Сериализуем записи, включая создание коллекции при первой загрузке.
            await _context.TemplateWriteLock.WaitAsync();
            try
            {
                foreach (ProbeTemplate template in list)
                {
                    template.SetName = setName;
                }

                await _context.InTransactionAsync(async transaction =>
                {
                    ILiteCollectionAsync<ProbeTemplate> collection = LiteDbContext.GetTemplates(transaction);
                    _ = await collection.DeleteManyAsync(x => x.SetName == setName);
                    if (list.Count > 0)
                    {
                        _ = await collection.InsertAsync(list);
                    }

                    return true;
                });
            }
            finally
            {
                _context.TemplateWriteLock.Release();
            }
        }

        /// <inheritdoc/>
        public async Task<IReadOnlyList<ProbeTemplate>> GetAllAsync() =>
            await _context.Templates.Query().ToListAsync();

        /// <inheritdoc/>
        public async Task<IReadOnlyList<ProbeTemplate>> GetBySetAsync(string setName) =>
            await _context.Templates.Query().Where(x => x.SetName == setName).ToListAsync();

        /// <inheritdoc/>
        public async Task<IReadOnlyList<(string SetName, int Count)>> GetSetsAsync()
        {
            IReadOnlyList<ProbeTemplate> all = await GetAllAsync();
            return [.. all
                .GroupBy(t => t.SetName)
                .OrderBy(g => g.Key)
                .Select(g => (g.Key, g.Count()))];
        }

        /// <inheritdoc/>
        public async Task<int> DeleteSetAsync(string setName)
        {
            await _context.TemplateWriteLock.WaitAsync();
            try
            {
                return await _context.Templates.DeleteManyAsync(x => x.SetName == setName);
            }
            finally
            {
                _context.TemplateWriteLock.Release();
            }
        }
    }
}
