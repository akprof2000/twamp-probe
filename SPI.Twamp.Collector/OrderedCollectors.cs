using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using SPI.Twamp.Server.Contracts;
using SPI.Twamp.Server.Infrastructure;

namespace SPI.Twamp.Collector;

// Peer readiness implements priority. Only the token returned by the probe permits delivery.
public sealed class OrderedCollectors(LocalRoutes routes, CollectorWorker worker, CollectorLoad load, IConfiguration config,
    IHttpClientFactory clients, IHostApplicationLifetime lifetime, ILogger<OrderedCollectors> log) : BackgroundService
{
    private readonly string id = config["Collector:Id"] ?? "default";
    private readonly string instance = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<(string Url, long Revision), long> readiness = new();
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private readonly object storageGate = new();
    private long lastStorageCheck;
    private Task? storageCheck;

    private Task CheckStorage(CancellationToken ct)
    {
        lock (storageGate)
        {
            if (storageCheck == null || storageCheck.IsCompleted && Environment.TickCount64 - lastStorageCheck >= 4000)
            {
                lastStorageCheck = Environment.TickCount64;
                storageCheck = worker.CheckStorageAsync(lifetime.ApplicationStopping);
            }
            return storageCheck.WaitAsync(ct);
        }
    }
    private sealed record Grant(string Token);
    private sealed record ProbeRevision(long Revision);
    public PeerPresence Presence(string probe)
    {
        var rev = routes.Active(probe);
        bool ready = readiness.TryGetValue((probe, rev), out var seen)
            && Environment.TickCount64 - seen < 15000;
        bool overloaded = ready && load.Pressure(probe) != null;
        return new(id, rev, ready && !overloaded, overloaded);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (config.GetValue("HighAvailability:Enabled", false)) return;
        log.LogInformation("Съёмник {Collector} запустил автономный опрос. Проб в сохранённых назначениях: {Count}. Новые назначения поступают из конфигуратора",
            id, routes.All().Where(r => r.Members.Any(m => m.Id == id)).Select(r => r.Probe).Distinct().Count());
        var running = new Dictionary<(string Url, long Rev), (CancellationTokenSource Stop, Task Work)>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                load.SampleResources();
                var mine = routes.All().Where(r => r.Members.Any(m => m.Id == id)).ToDictionary(r => (r.Probe, r.Revision));
                foreach (var (url, run) in running.ToArray())
                {
                    if (!mine.ContainsKey(url)) await run.Stop.CancelAsync();
                    if (!run.Work.IsCompleted) continue;
                    try { await run.Work; }
                    catch (Exception) when (run.Stop.IsCancellationRequested) { }
                    catch (Exception ex) { log.LogError(ex, "Перезапуск опроса {Probe}", url.Url); }
                    run.Stop.Dispose(); running.Remove(url);
                }
                foreach (var route in mine.Values.Where(r => !running.ContainsKey((r.Probe, r.Revision))))
                {
                    var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    running[(route.Probe, route.Revision)] = (stop, RunRoute(route, stop.Token));
                }
                await Task.Delay(Tick, ct);
            }
        }
        finally
        {
            foreach (var run in running.Values) await run.Stop.CancelAsync();
            try { await Task.WhenAll(running.Values.Select(r => r.Work)); } catch (Exception) when (ct.IsCancellationRequested) { }
            foreach (var run in running.Values) run.Stop.Dispose();
        }
    }

    private async Task<PeerPresence?[]> ReadPeers(HttpClient client, CollectorRoute route, bool includeReserves, CancellationToken ct)
    {
        var peers = includeReserves ? route.Members.Where(m => m.Id != id) : route.Members.TakeWhile(m => m.Id != id);
        var checks = peers.Select(async peer =>
        {
            try
            {
                var p = await client.GetFromJsonAsync<PeerPresence>(peer.Url + "/peer/presence?probe=" + Uri.EscapeDataString(route.Probe), ct);
                return p?.Id == peer.Id && p.Revision == route.Revision ? p : null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
            { return null; }
        });
        return await Task.WhenAll(checks);
    }

    private async Task<string?> Change(HttpClient client, CollectorRoute route, string action, string? token, CancellationToken ct)
    {
        using var response = await client.PostAsJsonAsync(route.Probe.TrimEnd('/') + "/api/probeinterface/collectorlease",
            new { action, collector = id, instance, token, route.Revision }, ct);
        if (response.StatusCode == HttpStatusCode.Conflict) return null;
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Grant>(ct))?.Token;
    }

    private async Task RunRoute(CollectorRoute route, CancellationToken ct)
    {
        using var client = clients.CreateClient("peers");
        var endpoint = route.Probe.TrimEnd('/') + "/api/probeinterface/collectorlease";
        int rank = Array.FindIndex(route.Members, m => m.Id == id);
        var priority = new CollectorPriority(rank);
        string? lastFailure = null;
        string? standby = null;
        long failureReported = 0;
        log.LogInformation("Съёмник {Collector}, проба {Probe}: приоритет {Rank} из {Total}, порядок {Order}, ревизия {Revision}",
            id, route.Probe, rank + 1, route.Members.Length, string.Join(" → ", route.Members.Select(m => m.Id)), route.Revision);
        while (!ct.IsCancellationRequested)
        {
            long cycleStarted = Environment.TickCount64;
            var delay = Tick;
            string stage = "чтение назначения с пробы";
            try
            {
                var probe = await client.GetFromJsonAsync<ProbeRevision>(endpoint, ct);
                if (probe != null) routes.Observe(route.Probe, probe.Revision);
                if (probe?.Revision == route.Revision)
                {
                    stage = "проверка доступности ClickHouse для записи";
                    await CheckStorage(ct);
                    stage = "выбор владельца";
                    readiness[(route.Probe, route.Revision)] = Environment.TickCount64;
                    bool busy = load.Pressure(route.Probe) != null;
                    var peers = await ReadPeers(client, route, busy, ct);
                    if (!priority.ShouldCollect(peers, busy, false))
                    {
                        worker.ClearFailure(route.Probe);
                        string waiting = peers.FirstOrDefault(p => p?.Ready == true)?.Id ?? "ожидание готовности участников";
                        if (waiting != standby)
                            log.LogInformation("Съёмник {Collector} в резерве для пробы {Probe}. Готовность по приоритету: {Peer}", id, route.Probe, waiting);
                        standby = waiting;
                    }
                    else if (await Change(client, route, "acquire", null, ct) is { Length: > 0 } token)
                    {
                        standby = null;
                        stage = "обмен с пробой";
                        await Collect(client, route, token, priority, ct);
                    }
                    if (lastFailure != null)
                        log.LogInformation("Съёмник {Collector}, проба {Probe}: опрос восстановлен после ошибки {LastFailure}", id, route.Probe, lastFailure);
                    lastFailure = null;
                }
                else readiness.TryRemove((route.Probe, route.Revision), out _);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                readiness.TryRemove((route.Probe, route.Revision), out _);
                string reason = stage + ": " + ex.Message;
                worker.ReportFailure(route.Probe, reason);
                if (reason != lastFailure || Environment.TickCount64 - failureReported >= 60000)
                {
                    log.LogWarning("Съёмник {Collector} не может собирать с {Probe}. {Reason}. Повтор через 12 с", id, route.Probe, reason);
                    failureReported = Environment.TickCount64;
                }
                lastFailure = reason;
                delay = TimeSpan.FromSeconds(12);
            }
            var remaining = delay - TimeSpan.FromMilliseconds(Environment.TickCount64 - cycleStarted);
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
        }
    }

    private async Task Collect(HttpClient client, CollectorRoute route, string token, CollectorPriority priority, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        async Task Guard()
        {
            if (routes.Active(route.Probe) != route.Revision || await Change(client, route, "renew", token, stop.Token) != token)
                throw new IOException("Изменилось право сбора.");
        }
        log.LogInformation("Съёмник {Collector} начал сбор с {Probe}", id, route.Probe);
        int yieldAfterBatch = 0;
        long yieldStarted = 0;
        bool reportedNoReserve = false;
        var work = worker.RunOrderedAsync(route.Probe, token, Guard, () => Volatile.Read(ref yieldAfterBatch) != 0, stop.Token);
        try
        {
            while (!work.IsCompleted)
            {
                if (await Task.WhenAny(work, Task.Delay(Tick, stop.Token)) == work) break;
                await CheckStorage(stop.Token);
                await Guard();
                readiness[(route.Probe, route.Revision)] = Environment.TickCount64;
                string? pressure = load.Pressure(route.Probe);
                var peers = await ReadPeers(client, route, pressure != null, stop.Token);
                if (priority.ShouldCollect(peers, pressure != null, true))
                {
                    if (pressure != null && !reportedNoReserve)
                        log.LogWarning("Съёмник {Collector}, проба {Probe}: {Pressure}. Готового резерва нет, продолжаю сбор", id, route.Probe, pressure);
                    if (pressure == null && reportedNoReserve)
                        log.LogInformation("Съёмник {Collector}, проба {Probe}: нагрузка нормализовалась, сбор продолжается", id, route.Probe);
                    reportedNoReserve = pressure != null;
                    Volatile.Write(ref yieldAfterBatch, 0);
                    continue;
                }
                if (pressure == null)
                {
                    log.LogInformation("Съёмник {Collector} уступает пробу {Probe}: восстановился приоритетный съёмник {Next}",
                        id, route.Probe, peers.First(p => p?.Ready == true)!.Id);
                    break;
                }
                if (Interlocked.Exchange(ref yieldAfterBatch, 1) == 0)
                {
                    yieldStarted = Environment.TickCount64;
                    log.LogWarning("Съёмник {Collector} передаёт сбор с {Probe}: {Pressure}, готов съёмник {Next}",
                        id, route.Probe, pressure, peers.First(p => p?.Ready == true)!.Id);
                }
                // An unresponsive write must not block the handoff forever. The new
                // owner re-reads the same immutable batch when the probe has no ACK.
                if (Environment.TickCount64 - yieldStarted >= 30000) break;
            }
        }
        finally
        {
            bool interrupted = !work.IsCompleted || ct.IsCancellationRequested;
            await stop.CancelAsync();
            try { await work; }
            catch (Exception) when (interrupted) { }
            finally
            {
                try { await Change(client, route, "release", token, CancellationToken.None); }
                catch (HttpRequestException) { }
                catch (OperationCanceledException) { }
                log.LogInformation("Съёмник {Collector} завершил сбор с {Probe}", id, route.Probe);
            }
        }
    }
}
