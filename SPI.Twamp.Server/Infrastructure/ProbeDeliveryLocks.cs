using System.Collections.Concurrent;

namespace SPI.Twamp.Server.Infrastructure;

/// <summary>Сериализует доставку команд и отзыв регистрации каждой пробы.</summary>
public sealed class ProbeDeliveryLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.OrdinalIgnoreCase);

    internal SemaphoreSlim For(string requestInfo) => _locks.GetOrAdd(requestInfo, _ => new(1));
}
