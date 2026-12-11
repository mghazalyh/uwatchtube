using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Serilog;
using UWatchTube.Api;
using UWatchTube.Application;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;
using UWatchTube.Infrastructure.Quota;

// Deployment gate: proves the staged SqlClient assembly can load and reach
// the configured SQL Server before any service switch. Used by deploy-backend.sh.
if (args.Contains("--db-selftest"))
{
    var cs = Environment.GetEnvironmentVariable("SQLSERVER_CONNECTION_STRING")
             ?? Environment.GetEnvironmentVariable("UWatchTube__SqlServerConnectionString");
    if (string.IsNullOrWhiteSpace(cs))
    {
        Console.Error.WriteLine("DB_SELFTEST_FAILED: no connection string");
        return 1;
    }
    try
    {
        using var conn = new SqlConnection(cs);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1";
        var v = cmd.ExecuteScalar();
        Console.WriteLine($"DB_OK result={v}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"DB_SELFTEST_FAILED: {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);

// Serilog structured logging to console + rolling files.
var logsRoot = builder.Configuration["UWatchTube:LogsRoot"] ?? "./data/logs";
try { Directory.CreateDirectory(logsRoot); } catch { }
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "UWatchTube")
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}")
    .WriteTo.File(Path.Combine(logsRoot, "uwatchtube-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 5, fileSizeLimitBytes: 100_000_000, rollOnFileSizeLimit: true)
    .CreateLogger();
builder.Host.UseSerilog();

// Correlated production diagnostics. No SQL text, parameters or raw URLs are logged.
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<SqlCommandTelemetryInterceptor>();
builder.Services.AddSingleton<SqlConnectionTelemetryInterceptor>();

// Options with env overrides.
builder.Services.Configure<UWatchTubeOptions>(opts =>
{
    builder.Configuration.GetSection(UWatchTubeOptions.SectionName).Bind(opts);
    // Env var aliases.
    var envKey = Environment.GetEnvironmentVariable("YOUTUBE_API_KEY") ?? Environment.GetEnvironmentVariable("UWatchTube__YouTubeApiKey");
    if (!string.IsNullOrWhiteSpace(envKey)) opts.YouTubeApiKey = envKey;
    var gcpProject = Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT")
                     ?? Environment.GetEnvironmentVariable("GCLOUD_PROJECT")
                     ?? Environment.GetEnvironmentVariable("GOOGLE_CLOUD_PROJECT_ID")
                     ?? Environment.GetEnvironmentVariable("UWatchTube__GoogleCloudProjectId");
    if (!string.IsNullOrWhiteSpace(gcpProject)) opts.GoogleCloudProjectId = gcpProject;
    var adcPath = Environment.GetEnvironmentVariable("GOOGLE_APPLICATION_CREDENTIALS")
                  ?? Environment.GetEnvironmentVariable("UWT_GOOGLE_APPLICATION_CREDENTIALS")
                  ?? Environment.GetEnvironmentVariable("UWatchTube__GoogleApplicationCredentials");
    if (!string.IsNullOrWhiteSpace(adcPath)) opts.GoogleApplicationCredentials = adcPath;
    if (int.TryParse(Environment.GetEnvironmentVariable("UWATCHTUBE_QUOTA_CACHE_SECONDS"), out var quotaCache))
        opts.YouTubeQuotaCacheSeconds = quotaCache;
    if (int.TryParse(Environment.GetEnvironmentVariable("UWATCHTUBE_QUOTA_STALE_MINUTES"), out var quotaStale))
        opts.YouTubeQuotaStaleMinutes = quotaStale;
    if (int.TryParse(Environment.GetEnvironmentVariable("UWATCHTUBE_QUOTA_REFRESH_MINUTES"), out var quotaRefresh))
        opts.YouTubeQuotaRefreshMinutes = quotaRefresh;
    var conn = Environment.GetEnvironmentVariable("SQLSERVER_CONNECTION_STRING") ?? Environment.GetEnvironmentVariable("UWatchTube__SqlServerConnectionString");
    if (!string.IsNullOrWhiteSpace(conn)) opts.SqlServerConnectionString = conn;
    var media = Environment.GetEnvironmentVariable("UWATCHTUBE_MEDIA_ROOT");
    if (!string.IsNullOrWhiteSpace(media)) opts.MediaRoot = media;
    var mountScript = Environment.GetEnvironmentVariable("UWATCHTUBE_NAS_MOUNT_SCRIPT");
    if (!string.IsNullOrWhiteSpace(mountScript)) opts.StorageMountScript = mountScript;
    var quarantine = Environment.GetEnvironmentVariable("UWATCHTUBE_STORAGE_QUARANTINE");
    if (!string.IsNullOrWhiteSpace(quarantine)) opts.StorageQuarantineRoot = quarantine;
    // Resolve relative roots from content root so repo can be copied anywhere (no absolute dev paths).
    opts.MediaRoot = ToAbsolute(builder.Environment.ContentRootPath, opts.MediaRoot);
    opts.TempRoot = ToAbsolute(builder.Environment.ContentRootPath, opts.TempRoot);
    opts.LogsRoot = ToAbsolute(builder.Environment.ContentRootPath, opts.LogsRoot);
});
static string ToAbsolute(string contentRoot, string p)
{
    if (string.IsNullOrWhiteSpace(p)) return contentRoot;
    return Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(contentRoot, p));
}

// Database provider selection. SQL Server is the runtime database; there is
// intentionally no silent fallback to another provider. Tests override the
// DbContext options directly and are unaffected.
builder.Services.AddDbContext<UWatchTubeDbContext>((sp, db) =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<UWatchTubeOptions>>().Value;
    if (opts.DatabaseProvider.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
    {
        if (string.IsNullOrWhiteSpace(opts.SqlServerConnectionString))
            throw new InvalidOperationException(
                "SQL Server is configured (UWatchTube:DatabaseProvider=SqlServer) but no connection string was provided. " +
                "Set SQLSERVER_CONNECTION_STRING or UWatchTube__SqlServerConnectionString (see .env.example). " +
                "uWatchTube will not silently use a different database.");
        db.UseSqlServer(opts.SqlServerConnectionString, sql => sql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null));
        db.AddInterceptors(sp.GetRequiredService<SqlCommandTelemetryInterceptor>(),
                           sp.GetRequiredService<SqlConnectionTelemetryInterceptor>());
    }
    else if (opts.DatabaseProvider.Equals("Sqlite", StringComparison.OrdinalIgnoreCase))
    {
        var dataDir = Path.Combine(builder.Environment.ContentRootPath, "data");
        Directory.CreateDirectory(dataDir);
        db.UseSqlite($"Data Source={Path.Combine(dataDir, "uwatchtube.db")}");
    }
    else
    {
        throw new InvalidOperationException(
            $"Unknown database provider '{opts.DatabaseProvider}'. Expected 'SqlServer' (production) or 'Sqlite' (isolated tooling only).");
    }
});

// Application services.
builder.Services.AddHttpClient<IYouTubeApiClient, YouTubeApiClient>();
builder.Services.AddHttpClient<IThumbnailService, ThumbnailService>();
builder.Services.AddHttpClient("google-auth", c => c.Timeout = TimeSpan.FromSeconds(6));
builder.Services.AddHttpClient("google-quota", c => c.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IGoogleQuotaTokenProvider, GoogleAdcTokenProvider>();
builder.Services.AddSingleton<IGoogleQuotaApi, GoogleQuotaApi>();
builder.Services.AddSingleton<IYouTubeQuotaService, YouTubeQuotaService>();
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService<YouTubeQuotaRefreshService>();
builder.Services.AddScoped<IYtDlpService, YtDlpService>();
builder.Services.AddScoped<IFfmpegService, FfmpegService>();
builder.Services.AddScoped<IWhisperService, WhisperService>();
builder.Services.AddScoped<IAdSegmentDetector, AdSegmentDetector>();
builder.Services.AddScoped<UWatchTube.Infrastructure.Reco.RecoYouTubeClient>();
builder.Services.AddScoped<UWatchTube.Infrastructure.Reco.RecoFeedService>();
builder.Services.AddScoped<UWatchTube.Infrastructure.Reco.RecoImportService>();
builder.Services.AddSingleton<IMountInfoProvider, SystemMountInfoProvider>();
builder.Services.AddSingleton<StorageHealthService>();
builder.Services.AddSingleton<IStorageHealth>(sp => sp.GetRequiredService<StorageHealthService>());
builder.Services.AddHostedService<StorageHealthMonitorService>();
builder.Services.AddSingleton<StorageRecoveryVerifier>();
if (!builder.Environment.IsEnvironment("Testing"))
    builder.Services.AddHostedService(sp => sp.GetRequiredService<StorageRecoveryVerifier>());
builder.Services.AddScoped<IStorageService, StorageService>();
builder.Services.AddScoped<ISettingsService, SettingsService>();
builder.Services.AddScoped<IJobQueue, EfJobQueue>();
builder.Services.AddSingleton<IToolDiscovery, ToolDiscovery>();
builder.Services.AddHostedService<ToolWarmupService>();
builder.Services.AddSingleton<MediaAvailabilityCache>();
builder.Services.AddHostedService<MediaAvailabilityRefreshService>();
builder.Services.AddSingleton<IOpencodeBackend, ProcessOpencodeBackend>();
builder.Services.AddSingleton<OpencodeRunner>();
builder.Services.AddScoped<IDuplicateDetector, DuplicateDetector>();
builder.Services.AddScoped<CaptionProcessor>();
builder.Services.AddScoped<ITranscriptProvider, DbTranscriptProvider>();
builder.Services.AddScoped<VideoLifecycleReconciler>();
builder.Services.AddScoped<ChannelScanner>();
builder.Services.AddScoped<JobDispatcher>();
builder.Services.AddScoped<LiveCaptureProjector>();
builder.Services.AddScoped<RecoveredVideoAdoptionService>();

// Background workers (modular monolith, one process).
// Disabled in Testing so WebApplicationFactory API tests stay deterministic.
// The scheduler singleton stays registered so Diagnostics can report real state.
builder.Services.AddSingleton<ScanSchedulerService>();
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<StartupRecoveryService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<ScanSchedulerService>());
    builder.Services.AddHostedService<LiveMonitorSchedulerService>();
    builder.Services.AddHostedService<JobWorkerService>();
    builder.Services.AddHostedService<CleanupSchedulerService>();
    builder.Services.AddHostedService<LifecycleReconcilerService>();
}

builder.Services.AddControllers()
    .AddJsonOptions(o =>
    {
        o.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
        o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });
builder.Services.AddOpenApi();
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

var app = builder.Build();

app.UseRouting();
app.UseMiddleware<ProductionRequestTelemetryMiddleware>();
app.UseMiddleware<ErrorMiddleware>();
app.UseCors();

// SPA/HTML responses (root, /index.html and deep links served by the fallback)
// must never be cached, otherwise a deploy's new hashed asset URLs stay stale.
// Static assets carry a file extension and get their long-lived immutable cache
// from the StaticFiles middleware below; only non-extension, non-API paths hit
// this rule.
app.Use(async (context, next) =>
{
    var path = context.Request.Path.Value ?? "/";
    bool api = path.StartsWith("/api", StringComparison.OrdinalIgnoreCase);
    var lastSegment = path.TrimEnd('/').Split('/').LastOrDefault() ?? "";
    if (!api && !lastSegment.Contains('.'))
        context.Response.Headers.CacheControl = "no-cache, no-store, max-age=0";
    await next(context);
});

// OpenAPI + dev explorer.
app.MapOpenApi();
if (app.Environment.IsDevelopment())
{
    // Minimal Scalar-like redirect: serve openapi json at /openapi/v1.json (built-in).
}

app.MapControllers();

// Serve compiled React frontend (production single-origin on :8080).
var webRoot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
if (Directory.Exists(webRoot))
{
    app.UseDefaultFiles();
    // Cache semantics: index.html is never cached (so a deploy's new hashed
    // asset URLs take effect immediately), while hashed build assets get the
    // standard long-lived immutable cache.
    app.UseStaticFiles(new StaticFileOptions
    {
        OnPrepareResponse = ctx =>
        {
            var path = ctx.Context.Request.Path.Value ?? "";
            bool html = path == "/" || path.EndsWith("index.html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
            ctx.Context.Response.Headers.CacheControl = html
                ? "no-cache, no-store, max-age=0"
                : "public, max-age=31536000, immutable";
        }
    });
    app.MapFallbackToFile("index.html");
}
else if (app.Environment.IsProduction())
{
    Log.Warning("wwwroot not found; frontend not built. API only mode.");
}

// Auto-apply migrations in self-hosted mode; terminate on failure.
using (var scope = app.Services.CreateScope())
{
    try
    {
        var db = scope.ServiceProvider.GetRequiredService<UWatchTubeDbContext>();
        var opts = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<UWatchTubeOptions>>().Value;
        var errors = opts.Validate();
        foreach (var e in errors) Log.Warning("Config validation: {Error}", e);
        var retryDelays = new[] { 2, 5, 10, 15, 30 };
        var retry = 0;
        while (true)
        {
            try
            {
                await DbBootstrapper.MigrateAsync(db, opts);
                break;
            }
            catch (Exception ex) when (IsTransientSqlConnectivity(ex))
            {
                var delay = retryDelays[Math.Min(retry++, retryDelays.Length - 1)];
                Log.Warning(ex, "Waiting for SQL Server; retrying in {DelaySeconds}s", delay);
                await Task.Delay(TimeSpan.FromSeconds(delay));
            }
        }
        db.SystemEvents.Add(new SystemEvent { Type = "ApplicationStarted", Level = SystemEventLevel.Info, Message = $"UWatchTube started ({app.Environment.EnvironmentName})", CreatedAtUtc = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var tools = scope.ServiceProvider.GetRequiredService<IToolDiscovery>();
        await tools.RefreshAsync();
        Log.Information("Startup: yt-dlp={Yt} ffmpeg={Ff} ffprobe={Fp} media={Media}",
            tools.YtDlp.Found ? tools.YtDlp.Version : "missing",
            tools.Ffmpeg.Found ? tools.Ffmpeg.Version : "missing",
            tools.Ffprobe.Found ? tools.Ffprobe.Version : "missing",
            opts.MediaRoot);
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "Startup migration failed; terminating");
        return 1;
    }
}

static bool IsTransientSqlConnectivity(Exception ex)
{
    for (var current = ex; current is not null; current = current.InnerException)
    {
        if (current is SqlException sql && sql.Errors.Cast<SqlError>().Any(e =>
                e.Number is 53 or 64 or 10053 or 10054 or 10060 or 10065 or 11001 or 4060))
            return true;
        if (current is System.Net.Sockets.SocketException socket && socket.SocketErrorCode is
                System.Net.Sockets.SocketError.HostUnreachable or
                System.Net.Sockets.SocketError.NetworkUnreachable or
                System.Net.Sockets.SocketError.ConnectionRefused or
                System.Net.Sockets.SocketError.TimedOut)
            return true;
    }
    return false;
}

// Bind to configured port / LAN.
var port = app.Configuration.GetValue<int?>("UWatchTube:HttpPort") ?? 8080;
var urls = Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
if (string.IsNullOrWhiteSpace(urls))
    app.Urls.Clear();
if (string.IsNullOrWhiteSpace(urls))
    app.Urls.Add($"http://0.0.0.0:{port}");

try
{
    await app.RunAsync();
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "Host terminated unexpectedly");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}
