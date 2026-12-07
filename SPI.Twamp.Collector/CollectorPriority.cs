using SPI.Twamp.Server.Contracts;

namespace SPI.Twamp.Collector;

// Only start counting the next missing peer after the previous one has missed three cycles.
public sealed class CollectorPriority(int higherPeers)
{
    private readonly int[] missed = new int[higherPeers];
    public bool ShouldCollect(PeerPresence?[] peers, bool overloaded, bool ownsLease)
    {
        // Peers are in configured order, excluding this collector. When busy we also
        // ask lower priorities so the only functioning owner never gives up its lease.
        if (overloaded && peers.Any(p => p?.Ready == true)) return false;
        var higher = peers.Take(missed.Length);
        if (ownsLease) return overloaded || !higher.Any(p => p?.Ready == true);
        return MayCollect(higher.Select(p => p?.Ready == true || overloaded && p?.Overloaded == true).ToArray(),
            overloaded ? null : higher.Select(p => p?.Overloaded == true).ToArray());
    }
    public bool MayCollect(bool[] ready, bool[]? yielding = null)
    {
        if (ready.Length != missed.Length) throw new ArgumentException("Unexpected priority list.");
        for (int i = 0; i < ready.Length; i++)
        {
            if (yielding?[i] == true) { missed[i] = 4; continue; }
            if (ready[i])
            {
                Array.Clear(missed, i, missed.Length - i);
                return false;
            }
            if (missed[i] < 3 && ++missed[i] < 3) return false;
            if (missed[i] == 3)
            {
                missed[i] = 4;
                if (i + 1 < ready.Length) return false;
            }
        }
        return true;
    }
}
