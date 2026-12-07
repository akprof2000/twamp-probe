using System.Diagnostics;

namespace SPI.Twamp.Collector;

// Resource pressure belongs to the process; batch latency belongs to one probe.
public sealed class CollectorLoad(IConfiguration config, TimeProvider clock)
{
    private readonly object gate = new();
    private readonly int cpuLimit = Read(config, "CpuPercent", 85, 100);
    private readonly int memoryLimit = Read(config, "MemoryPercent", 85, 100);
    private readonly TimeSpan slowBatch = TimeSpan.FromSeconds(Read(config, "SlowBatchSeconds", 30, 86400));
    private readonly TimeSpan recovery = TimeSpan.FromSeconds(Read(config, "RecoverySeconds", 60, 86400));
    private readonly Dictionary<string, long> started = new();
    private readonly Dictionary<string, long> lastSlow = new();
    private int highSamples;
    private long? coolSince;
    private string? resourcePressure;
    private long? previousSample;
    private TimeSpan previousCpu;

    private static int Read(IConfiguration settings, string key, int fallback, int max) =>
        Math.Clamp(settings.GetValue("Collector:Overload:" + key, fallback), 1, max);

    public void SampleResources()
    {
        using var process = Process.GetCurrentProcess();
        long now = clock.GetTimestamp();
        var cpu = process.TotalProcessorTime;
        if (previousSample is long previous && clock.GetElapsedTime(previous, now).TotalSeconds > 0)
        {
            double cpuPercent = (cpu - previousCpu).TotalSeconds * 100 /
                (clock.GetElapsedTime(previous, now).TotalSeconds * Environment.ProcessorCount);
            long budget = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            ObserveResources(cpuPercent, budget > 0 ? process.WorkingSet64 * 100d / budget : 0);
        }
        previousSample = now;
        previousCpu = cpu;
    }

    public void ObserveResources(double cpu, double memory)
    {
        lock (gate)
        {
            if (cpu >= cpuLimit || memory >= memoryLimit)
            {
                highSamples = Math.Min(3, highSamples + 1);
                coolSince = null;
                if (highSamples == 3)
                    resourcePressure = cpu >= cpuLimit ? $"CPU {cpu:F0}%" : $"память {memory:F0}%";
            }
            else
            {
                highSamples = 0;
                if (cpu > cpuLimit * 0.9 || memory > memoryLimit * 0.9) coolSince = null;
                else if (clock.GetElapsedTime(coolSince ??= clock.GetTimestamp()) >= recovery) resourcePressure = null;
            }
        }
    }

    public void StartBatch(string probe)
    {
        lock (gate) started.TryAdd(probe, clock.GetTimestamp());
    }

    public void EndBatch(string probe)
    {
        lock (gate)
        {
            if (started.Remove(probe, out var start) && clock.GetElapsedTime(start) >= slowBatch)
                lastSlow[probe] = clock.GetTimestamp();
        }
    }

    public string? Pressure(string probe)
    {
        lock (gate)
        {
            if (resourcePressure != null) return resourcePressure;
            if (started.TryGetValue(probe, out var start) && clock.GetElapsedTime(start) >= slowBatch)
                return $"обработка пачки дольше {slowBatch.TotalSeconds} с";
            if (lastSlow.TryGetValue(probe, out var end))
            {
                if (clock.GetElapsedTime(end) < recovery) return "восстановление после медленной пачки";
                lastSlow.Remove(probe);
            }
            return null;
        }
    }
}
