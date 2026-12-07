namespace SPI.Twamp.Server.Contracts;

internal sealed class ProvisioningIdentityConflictException(ProvisioningTaskKey key, Guid legacyId)
    : Exception($"Невозможно однозначно сопоставить прежнюю задачу {legacyId} с шаблоном «{key.TemplateName}» " +
        $"набора «{key.SetName}» для устройства «{key.DeviceName}». Импорт не сохранён.");
