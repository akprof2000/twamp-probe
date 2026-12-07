// Ignore Spelling: SPI Twamp

using Microsoft.AspNetCore.Mvc;
using NLog;
using SPI.Twamp.Server.Abstractions;
using SPI.Twamp.Server.Contracts;
using SPI.Twamp.Server.Parser;
using System.ComponentModel.DataAnnotations;

namespace SPI.Twamp.Server.Controllers
{
    /// <summary>
    /// Отчёты и массовая заливка: выгрузка CSV, импорт задач, наборы шаблонов и
    /// генерация задач по файлу маршрутизаторов. Часть API оператора (<c>api/userinterface</c>).
    /// </summary>
    [Route("api/userinterface")]
    [ApiController]
    public class ProvisioningController(
        Logger logger, ITaskService taskService,
        IReportService reportService, IProvisioningService provisioningService)
        : ControllerBase
    {
        private readonly Logger _logger = logger;
        private readonly ITaskService _taskService = taskService;
        private readonly IReportService _reportService = reportService;
        private readonly IProvisioningService _provisioningService = provisioningService;

        /// <summary>
        /// Выгружает в CSV результаты, ещё не перенесённые в ClickHouse (содержимое буфера).
        /// Выборка по датам не нужна: вся история хранится в ClickHouse и запрашивается оттуда.
        /// </summary>
        /// <param name="separator">Разделитель полей.</param>
        /// <param name="decimalSeparator">Десятичный разделитель.</param>
        /// <param name="cancellationToken">Токен отмены (разрыв соединения клиентом).</param>
        /// <param name="collectorId">Съёмник для выгрузки отчёта.</param>
        [HttpGet("[action]")]
        public async Task<IActionResult> DownloadFile(
            [FromQuery] string? separator = null, [FromQuery] char decimalSeparator = ',',
            CancellationToken cancellationToken = default, [FromQuery] string? collectorId = null)
        {
            // MVC преобразует строковый параметр из одних пробельных символов в null.
            if (!TwPingParser.TryParseCsvColumnSeparator(separator ?? Request.Query["separator"].FirstOrDefault(), out char columnSeparator))
                return BadRequest(TwPingParser.InvalidCsvSeparatorMessage);

            Response.ContentType = "text/csv; charset=utf-8";
            Response.Headers.ContentDisposition =
                $"attachment; filename=data_{DateTime.Now:yyyyMMdd_HHmmss}.csv";

            await using StreamWriter writer = new(Response.Body, System.Text.Encoding.UTF8, leaveOpen: true);
            await _reportService.StreamCsvAsync(columnSeparator, decimalSeparator, writer, cancellationToken, collectorId);
            return new EmptyResult();
        }

        /// <summary>Загружает задачи из CSV-файла.</summary>
        /// <param name="file">CSV-файл.</param>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <param name="separator">Разделитель полей.</param>
        /// <param name="formatDateTime">Формат дат в файле.</param>
        /// <returns>Названия задач с некорректной датой окончания.</returns>
        [HttpPost("UploadCsv")]
        [RequestFormLimits(MultipartBodyLengthLimit = 209715200)]
        [RequestSizeLimit(209715200)]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> UploadCsv(
            IFormFile? file, CancellationToken cancellationToken,
            [FromQuery] string separator = ";", [FromQuery] string formatDateTime = "dd.MM.yyyy HH:mm")
        {
#if !DEBUG
            if (file is null || file.Length == 0)
            {
                _logger.Warn("UploadCsv: пустой файл");
                return BadRequest("Файл пуст");
            }
            string fileName = file.FileName;
#else
            // В отладке читаем локальный тестовый файл, если файл не передан.
            string fileName = file?.FileName ?? "Base test.csv";
#endif

            if (!string.Equals(".csv", Path.GetExtension(fileName), StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("Файл не является CSV");
            }

            using MemoryStream memoryStream = new();
#if !DEBUG
            _logger.Info("UploadCsv: файл {FileName}, размер {Size}", file.FileName, file.Length);
            await file.CopyToAsync(memoryStream, cancellationToken);
#else
            if (file is not null)
            {
                await file.CopyToAsync(memoryStream, cancellationToken);
            }
            else
            {
                using FileStream stream = new(fileName, FileMode.Open);
                await stream.CopyToAsync(memoryStream, cancellationToken);
            }
#endif
            memoryStream.Seek(0, SeekOrigin.Begin);

            IReadOnlyList<string> rejected =
                await _reportService.ImportCsvAsync(memoryStream, fileName, separator, formatDateTime, cancellationToken);

            return Ok(rejected);
        }

        /// <summary>
        /// Загружает файл шаблонов задач (CSV с заголовками, разделитель «;») в набор.
        /// Поддерживаемые колонки: Name, Probe, Request, Type, Repeats, Circles, Pause,
        /// Cron, Start, End, Mode, TimeOut — порядок любой, большинство необязательны.
        /// Повторная загрузка набора с тем же именем обновляет его; другие наборы не трогаются.
        /// </summary>
        /// <param name="file">CSV-файл шаблонов.</param>
        /// <param name="name">Имя набора; по умолчанию — имя файла без расширения.</param>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <returns>Имя набора и число загруженных шаблонов.</returns>
        [HttpPost("[action]")]
        [Consumes("multipart/form-data")]
        public async Task<ActionResult> UploadTemplates(IFormFile file, [FromQuery] string? name, CancellationToken cancellationToken)
        {
            if (file is null || file.Length == 0)
            {
                return BadRequest("Файл пуст");
            }

            // Имя набора по умолчанию — имя загруженного файла без расширения.
            string setName = string.IsNullOrWhiteSpace(name)
                ? Path.GetFileNameWithoutExtension(file.FileName)
                : name.Trim();

            _logger.Info("Загрузка шаблонов из {FileName} в набор «{Set}», размер {Size}", file.FileName, setName, file.Length);
            using Stream stream = file.OpenReadStream();
            TemplateUploadResult result = await _provisioningService.UploadTemplatesAsync(stream, setName, cancellationToken);

            if (!result.Ok)
            {
                // Набор не изменён: оператор правит файл и загружает заново.
                // Частично применённый набор хуже — по нему создались бы задачи,
                // которые молча не работают.
                return BadRequest(new
                {
                    Set = setName,
                    Message = $"Набор не загружен: в файле {result.Errors.Count} ошибок. Исправьте и загрузите снова.",
                    result.Errors
                });
            }

            return Ok(new { Set = setName, Templates = result.Loaded });
        }

        /// <summary>Возвращает все шаблоны всех наборов.</summary>
        [HttpGet("[action]")]
        public async Task<ActionResult<IEnumerable<ProbeTemplate>>> Templates()
        {
            return Ok(await _provisioningService.GetTemplatesAsync());
        }

        /// <summary>Возвращает список наборов шаблонов (имя и число шаблонов).</summary>
        [HttpGet("[action]")]
        public async Task<ActionResult> TemplateSets()
        {
            IReadOnlyList<(string SetName, int Count)> sets = await _provisioningService.GetTemplateSetsAsync();
            return Ok(sets.Select(s => new { Set = s.SetName, Templates = s.Count }));
        }

        /// <summary>Удаляет набор шаблонов целиком.</summary>
        /// <param name="set">Имя набора.</param>
        [HttpDelete("templates")]
        public async Task<ActionResult> DeleteTemplates([FromQuery][Required] string set)
        {
            int removed = await _provisioningService.DeleteTemplateSetAsync(set);
            return removed > 0 ? Ok(new { Set = set, Removed = removed }) : NotFound($"Набор «{set}» не найден");
        }

        /// <summary>
        /// Загружает файл со списком маршрутизаторов, накладывает на него набор шаблонов
        /// и сразу создаёт задачи (маршрутизаторы × шаблоны). Имя задачи —
        /// «устройство-IP-шаблон», время создания — момент вызова.
        /// </summary>
        /// <param name="file">CSV-файл маршрутизаторов.</param>
        /// <param name="set">Имя применяемого набора шаблонов; пусто — все наборы.</param>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <returns>Отчёт: маршрутизаторов, шаблонов, создано задач, ошибки разбора.</returns>
        [HttpPost("[action]")]
        [RequestFormLimits(MultipartBodyLengthLimit = 209715200)]
        [RequestSizeLimit(209715200)]
        [Consumes("multipart/form-data")]
        public async Task<ActionResult> UploadRouters(IFormFile file, [FromQuery] string? set, CancellationToken cancellationToken)
        {
            if (file is null || file.Length == 0)
            {
                return BadRequest("Файл пуст");
            }

            _logger.Info("Загрузка маршрутизаторов из {FileName} (набор «{Set}»), размер {Size}", file.FileName, set ?? "все", file.Length);
            using Stream stream = file.OpenReadStream();
            ProvisioningResult result = await _provisioningService.GenerateAsync(stream, set, cancellationToken);

            // Пакетная заливка: одна запись в БД и один SetJobs на пачку для каждой пробы.
            try
            {
                await _taskService.AddRangeAsync(result.Tasks, cancellationToken, result.TaskKeys);
            }
            catch (ProvisioningIdentityConflictException ex)
            {
                return Conflict(new { Error = ex.Message });
            }

            return Ok(new
            {
                Routers = result.Routers,
                Templates = result.Templates,
                Created = result.Tasks.Count,
                Rejected = result.Rejected
            });
        }

        /// <summary>
        /// Загружает файл со списком маршрутизаторов и возвращает сгенерированный CSV
        /// формата «Base test.csv» БЕЗ создания задач — для предварительной проверки.
        /// Полученный файл можно загрузить существующим методом UploadCsv.
        /// </summary>
        /// <param name="file">CSV-файл маршрутизаторов.</param>
        /// <param name="set">Имя применяемого набора шаблонов; пусто — все наборы.</param>
        /// <param name="cancellationToken">Токен отмены.</param>
        /// <returns>CSV-файл с задачами.</returns>
        [HttpPost("[action]")]
        [RequestFormLimits(MultipartBodyLengthLimit = 209715200)]
        [RequestSizeLimit(209715200)]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> PreviewRouters(IFormFile file, [FromQuery] string? set, CancellationToken cancellationToken)
        {
            if (file is null || file.Length == 0)
            {
                return BadRequest("Файл пуст");
            }

            _logger.Info("Предпросмотр задач из {FileName} (набор «{Set}»), размер {Size}", file.FileName, set ?? "все", file.Length);
            using Stream stream = file.OpenReadStream();
            ProvisioningResult result = await _provisioningService.GenerateAsync(stream, set, cancellationToken);

            byte[] csv = _provisioningService.BuildCsv(result.Tasks);
            string name = $"tasks_{DateTime.Now:yyyyMMdd_HHmmss}.csv";
            return File(csv, "text/csv", name);
        }
    }
}
