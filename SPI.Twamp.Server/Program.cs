

// Ignore Spelling: SPI Twamp

using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Hosting.WindowsServices;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;
using NLog;
using NLog.Extensions.Logging;
using NLog.Web;
using spi.twamp.server.Environment;
using SPI.Twamp.Server.Abstractions;
using SPI.Twamp.Server.Application;
using SPI.Twamp.Server.BackgroundServices;
using SPI.Twamp.Server.Infrastructure;
using System.Reflection;

// Служебный режим — до всего остального: он работает с файлами по путям,
// которые дал вызывающий, и ни веб-сервер, ни журнал ему не нужны. Этим
// пользуется установщик при обновлении, чтобы дополнить настройки
// администратора появившимися ключами, не затирая его значения.
// Выходим через Environment.Exit, а не return: файл написан в виде операторов
// верхнего уровня, и один return заставил бы возвращать значение отовсюду.
if (args.Length > 0 && args[0] == ConfigMerger.CommandLineSwitch)
{
    System.Environment.Exit(ConfigMerger.RunCommandLine(args));
}

// Служба Windows стартует с рабочим каталогом C:\Windows\System32 — туда бы
// легли база LiteDB, буфер ClickHouse и журналы, а appsettings.json не нашёлся
// бы вовсе. Поэтому сразу переходим в папку с исполняемым файлом.
// Под systemd этого не требуется: рабочий каталог задан в юните.
if (WindowsServiceHelpers.IsWindowsService())
{
    Directory.SetCurrentDirectory(AppContext.BaseDirectory);
}

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
string fileNamesStr = "appsettings.json";

string OperSystem = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
string Version = Assembly.GetEntryAssembly()?.GetName().Version?.ToString() ?? "неизвестна";

Logger? logger = null;

try
{

    _ = builder.Configuration.SetBasePath(Directory.GetCurrentDirectory());
    _ = builder.Configuration.AddJsonFile(fileNamesStr, optional: true, reloadOnChange: true);


    _ = builder.Configuration.AddEnvironmentVariables();
    _ = builder.Logging.ClearProviders();
    // Одна и та же сборка работает и как служба systemd, и как служба Windows,
    // и как обычное консольное приложение — лишний вызов просто ничего не делает.
    _ = builder.Host.UseSystemd().UseWindowsService().UseNLog();

    _ = builder.Services.AddMemoryCache(prop =>
    {
        prop.SizeLimit = builder.Configuration["Cashing:PointOfSize"].ConvertTo(256);
        prop.CompactionPercentage = builder.Configuration["Cashing:CompactionPercentage"].ConvertTo(50) / 100.0;
    });

    logger = LogManager.Setup().LoadConfigurationFromSection(builder.Configuration).GetCurrentClassLogger();


    logger.Info("Запуск сервера: версия {Version}, ОС {OperSystem}", Version, OperSystem);


    // Опрос проб и работа с БД полностью асинхронны и не удерживают потоки пула,
    // поэтому искусственный верхний лимит потоков убран — он лишь мешал бы под нагрузкой.
    // Немного поднимаем минимум, чтобы сгладить пики на старте.
    int minThreads = Environment.ProcessorCount * builder.Configuration["MinThreadsCountPerProcessor"].ConvertTo(2);
    _ = ThreadPool.SetMinThreads(minThreads, minThreads);


    _ = builder.Services.AddProblemDetails();
    _ = builder.Services.AddControllers().AddNewtonsoftJson(options =>
    {
        options.SerializerSettings.Converters.Add(new StringEnumConverter());
        options.SerializerSettings.NullValueHandling = NullValueHandling.Ignore;
        options.SerializerSettings.ReferenceLoopHandling = ReferenceLoopHandling.Ignore;
        options.SerializerSettings.ContractResolver = new DefaultContractResolver
        {
            NamingStrategy = new CamelCaseNamingStrategy()
        };
    });
    _ = builder.Services.AddCors(options =>
    {
        options.AddPolicy("CorsPolicy",
            builder => builder.AllowAnyOrigin()
                                .AllowAnyMethod()
                                .AllowAnyHeader());
    });
    _ = builder.Services.AddSingleton(logger);
    builder.Services.AddMemoryCache(options =>
    {
        options.SizeLimit = 9086; // общий лимит кэша
    });
    // --- Инфраструктура: БД, репозитории, HTTP-клиент пробы ---
    _ = builder.Services.AddSingleton<LiteDbContext>();
    _ = builder.Services.AddSingleton<ITaskRepository, TaskRepository>();
    _ = builder.Services.AddSingleton<IClientRepository, ClientRepository>();
    _ = builder.Services.AddSingleton<IActionRepository, ActionRepository>();
    _ = builder.Services.AddSingleton<IStatRepository, StatRepository>();
    _ = builder.Services.AddSingleton<IProbeClient, ProbeClient>();

    // Шина изменений для «длинного опроса» веб-интерфейса (WaitChanges).
    _ = builder.Services.AddSingleton<IChangeNotifier, ChangeNotifier>();

    // --- Прикладные сервисы ---
    _ = builder.Services.AddSingleton<ITaskService, TaskService>();
    _ = builder.Services.AddSingleton<ProbeDeliveryLocks>();
    _ = builder.Services.AddSingleton<IClientService, ClientService>();
    _ = builder.Services.AddSingleton<IReportService, ReportService>();
    _ = builder.Services.AddSingleton<ITemplateRepository, TemplateRepository>();
    _ = builder.Services.AddSingleton<IProvisioningService, ProvisioningService>();

    builder.Services.AddSingleton<ProbeConfigurationService>();
    builder.Services.AddSingleton<IProbePoller>(sp => sp.GetRequiredService<ProbeConfigurationService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ProbeConfigurationService>());
    builder.Services.AddSingleton<CollectorRegistry>();
    builder.Services.AddSingleton<RoutePublisher>();
    builder.Services.AddSingleton<OrderedSchedules>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<RoutePublisher>());
    builder.Services.AddSingleton<SPI.Twamp.HighAvailability.KeeperPlanStore>();
    builder.Services.AddHostedService<HaRegistrySync>();
    builder.Services.AddHttpClient("collector", client =>
    {
        client.Timeout = TimeSpan.FromSeconds(10);
        if (builder.Configuration["Auth:ApiKey"] is { Length: > 0 } key)
            client.DefaultRequestHeaders.Add("X-Api-Key", key);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    builder.Services.AddSingleton<CollectorMonitor>();
    builder.Services.AddSingleton<IProbeStatusProvider>(sp => sp.GetRequiredService<CollectorMonitor>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<CollectorMonitor>());

    // --- Фоновая очистка БД (ретенция) ---
    _ = builder.Services.AddHostedService<MaintenanceService>();

    // Подробнее о настройке Swagger/OpenAPI: https://aka.ms/aspnetcore/swashbuckle
    _ = builder.Services.AddEndpointsApiExplorer();
    _ = builder.Services.AddSwaggerGen(c =>
    {
        // Путь к XML-комментариям для Swagger JSON и UI.
        string xmlFile = "spi.twamp.server.xml";
        string xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
        c.IncludeXmlComments(xmlPath);

        // Ключ API в Swagger UI (кнопка Authorize), если аутентификация включена.
        c.AddSecurityDefinition("ApiKey", new Microsoft.OpenApi.OpenApiSecurityScheme
        {
            Type = Microsoft.OpenApi.SecuritySchemeType.ApiKey,
            In = Microsoft.OpenApi.ParameterLocation.Header,
            Name = "X-Api-Key",
            Description = "Ключ API (заголовок X-Api-Key)"
        });
        c.AddSecurityRequirement(doc => new Microsoft.OpenApi.OpenApiSecurityRequirement
        {
            { new Microsoft.OpenApi.OpenApiSecuritySchemeReference("ApiKey", doc), new List<string>() }
        });
    });
    _ = builder.Services.AddSwaggerGenNewtonsoftSupport();

    _ = builder.Services.AddResponseCompression(options =>
    {
        options.EnableForHttps = true;
    });


    string pth = builder.Configuration["StaticPathApp"] ?? "wwwroot";
    _ = Directory.CreateDirectory(pth);

    builder.Services.AddSpaStaticFiles(configuration =>
    {
        configuration.RootPath = pth;
    });

    _ = builder.Services.AddRouting(options => options.LowercaseUrls = true);

    WebApplication app = builder.Build();

    // Аутентификация по общему ключу: включается, когда задан «Auth:ApiKey».
    // Тот же ключ сервер передаёт пробам в исходящих запросах (ProbeClient).
    string? apiKey = builder.Configuration["Auth:ApiKey"];
    if (!string.IsNullOrWhiteSpace(apiKey))
    {
        logger.Info("Включена аутентификация API по ключу (заголовок X-Api-Key)");
        _ = app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api") &&
                (!context.Request.Headers.TryGetValue("X-Api-Key", out Microsoft.Extensions.Primitives.StringValues key) || key != apiKey))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsync("Неверный или отсутствующий ключ API");
                return;
            }
            await next();
        });
    }

    // Только один из них, в зависимости от среды
    if (app.Environment.IsDevelopment())
    {
        app.UseDeveloperExceptionPage();
    }
    else
    {
        app.UseExceptionHandler();
    }

    app.UseStatusCodePages();
    app.Use(async (context, next) =>
    {
        try { await next(); }
        catch (ScheduleConflictException ex) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsync(ex.Message);
        }
    });

    app.UseForwardedHeaders(new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
    });

    app.UseSwagger();
    app.UseSwaggerUI();

    app.UseRouting();
    app.UseCors("CorsPolicy");

    app.UseResponseCompression();

    // index.html не кэшируем: иначе после обновления сервера браузер показывает
    // старый интерфейс (пропавшие кнопки и т. п.). Прочая статика кэшируется как обычно.
    Microsoft.AspNetCore.Builder.StaticFileOptions noCacheHtml = new()
    {
        OnPrepareResponse = ctx =>
        {
            if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
            }
        }
    };
    app.UseDefaultFiles();
    app.UseStaticFiles(noCacheHtml);
    app.UseSpaStaticFiles(noCacheHtml);

    app.MapControllers(); // <-- API теперь работает стабильно

    app.UseSpa(spa =>
    {
        spa.Options.SourcePath = builder.Configuration["UrlPathApp"] ?? "/";
    });


    _ = app.MapControllers();


    ConfigSettingLayoutRenderer.DefaultConfiguration = builder.Configuration;
    LogManager.ReconfigExistingLoggers();

    // Полный дамп конфигурации (GetDebugView) не пишем: он вываливает все переменные
    // окружения процесса, включая секреты, и раздувает журнал на старте.
    await app.RunAsync();

}
catch (Exception ex)
{
    logger?.Fatal(ex, "Аварийная остановка: необработанное исключение");
    Environment.ExitCode = 1;
}
finally
{
    logger?.Info("Сервер остановлен");
    LogManager.Shutdown();
}

