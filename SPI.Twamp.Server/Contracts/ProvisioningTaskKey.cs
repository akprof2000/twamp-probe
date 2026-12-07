using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace SPI.Twamp.Server.Contracts;

/// <summary>Исходные поля, определяющие идентичность задачи из импорта маршрутизаторов.</summary>
public readonly record struct ProvisioningTaskKey(string Probe, string Ip, string SetName, string TemplateName, string DeviceName)
{
    internal string Title => $"{DeviceName}-{Ip}-{TemplateName}";

    internal bool HasAmbiguousLegacySeparators => SetName.Contains('/') || TemplateName.Contains('/') ||
        Probe.Contains('|') || Ip.Contains('|') || SetName.Contains('|') || TemplateName.Contains('|') || DeviceName.Contains('|');

    internal bool MatchesOtherLegacyTitle(TaskInfo task)
    {
        if (task.EndNode != Ip || task.Title == Title) return false;

        string templatePart = $"{SetName}/{TemplateName}";
        string titlePrefix = $"{DeviceName}-{Ip}-";
        if (task.Title == titlePrefix + templatePart) return true; // Версия до появления наборов.
        for (int split = templatePart.IndexOf('/'); split >= 0; split = templatePart.IndexOf('/', split + 1))
        {
            if (split != SetName.Length && task.Title == titlePrefix + templatePart[(split + 1)..]) return true;
        }
        return false;
    }

    internal Guid NewId()
    {
        using var fields = new MemoryStream();
        using var writer = new BinaryWriter(fields, Encoding.UTF8);
        // BinaryWriter кодирует каждую строку с префиксом длины в байтах.
        writer.Write("twamp/provisioning/v2");
        writer.Write(Probe);
        writer.Write(Ip);
        writer.Write(SetName);
        writer.Write(TemplateName);
        writer.Write(DeviceName);
        return new Guid(SHA256.HashData(fields.GetBuffer().AsSpan(0, (int)fields.Length)).AsSpan(0, 16));
    }

    internal IEnumerable<Guid> LegacyIds()
    {
        yield return LegacyId($"{SetName}/{TemplateName}");
        // Записи шаблонов из версий до появления наборов читаются с пустым SetName.
        if (SetName.Length == 0) yield return LegacyId(TemplateName);
    }

    [SuppressMessage("Security", "S4790:Using weak hashing algorithms is security-sensitive",
        Justification = "Only matches persisted historical task IDs. Never assigns new IDs or makes a security decision.")]
    private Guid LegacyId(string template) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"{Probe}|{Ip}|{template}|{DeviceName}")));
}
