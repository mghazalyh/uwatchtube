using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace UWatchTube.Api;

/// <summary>
/// Low-cardinality, sanitized request timings. Logs endpoint route templates only,
/// never full URLs, query strings, headers, user IDs, or video identifiers.
/// </summary>
public sealed class ProductionRequestTelemetryMiddleware
{
    private const double SlowRequestMs = 750;
    private readonly RequestDelegate _next;
    private readonly ILogger<ProductionRequestTelemetryMiddleware> _logger;

    public ProductionRequestTelemetryMiddleware(
        RequestDelegate next,
        ILogger<ProductionRequestTelemetryMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api"))
        {
            await _next(context);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        Exception? failure = null;
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            var aborted = context.RequestAborted.IsCancellationRequested;
            var outcome = aborted ? "client_aborted"
                : failure is OperationCanceledException ? "operation_cancelled"
                : failure is not null ? "unhandled_exception"
                : context.Response.StatusCode >= 500 ? "server_error"
                : "completed";

            // Even a successful /health request does not assert streaming success.
            if (failure is not null || aborted || context.Response.StatusCode >= 500 ||
                elapsedMs >= SlowRequestMs)
            {
                _logger.LogWarning(
                    "API_LATENCY route={RouteTemplate} method={Method} status={Status} elapsed_ms={ElapsedMs:F1} outcome={Outcome} failure_type={FailureType} request_id={RequestId} trace_id={TraceId}",
                    route, context.Request.Method, context.Response.StatusCode, elapsedMs,
                    outcome, failure?.GetType().Name, context.TraceIdentifier,
                    Activity.Current?.TraceId.ToString());
            }
            else if (!route.Contains("health", StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogInformation(
                    "API_LATENCY route={RouteTemplate} method={Method} status={Status} elapsed_ms={ElapsedMs:F1} outcome={Outcome} request_id={RequestId} trace_id={TraceId}",
                    route, context.Request.Method, context.Response.StatusCode, elapsedMs,
                    outcome, context.TraceIdentifier, Activity.Current?.TraceId.ToString());
            }
        }
    }
}

internal static class ProductionSqlTelemetry
{
    internal const double SlowCommandMs = 500;
    internal const double SlowOpenMs = 150;

    internal static bool IsVideoRelated(IHttpContextAccessor accessor)
    {
        var path = accessor.HttpContext?.Request.Path;
        return path?.StartsWithSegments("/api/v1/videos") == true
            || path?.StartsWithSegments("/api/v1/diagnostics") == true
            || path?.StartsWithSegments("/api/v1/reco") == true;
    }

    internal static string Trace(IHttpContextAccessor accessor)
        => Activity.Current?.TraceId.ToString()
           ?? accessor.HttpContext?.TraceIdentifier
           ?? "background";

    internal static string RequestId(IHttpContextAccessor accessor)
        => accessor.HttpContext?.TraceIdentifier ?? "background";

    internal static string Route(IHttpContextAccessor accessor)
        => (accessor.HttpContext?.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText
           ?? "background-or-unmatched";

    internal static string Fingerprint(DbCommand command)
    {
        // The fingerprint is computed from SQL shape, never logged with SQL or parameter values.
        var sql = command.CommandText ?? string.Empty;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(sql));
        return Convert.ToHexString(digest.AsSpan(0, 8));
    }

    internal static string Cancellation(IHttpContextAccessor accessor, CancellationToken token)
    {
        if (accessor.HttpContext?.RequestAborted.IsCancellationRequested == true)
            return "client_aborted";
        if (token.IsCancellationRequested)
            return "operation_token_cancelled";
        return "not_observed_or_unknown";
    }

    internal static int? SqlNumber(Exception? exception)
        => exception is SqlException sql ? sql.Number : null;
}

/// <summary>
/// Separates DbCommand execution from data-reader consumption, which is important
/// for EF Core BufferedDataReader stalls. Does not access command parameter values.
/// </summary>
public sealed class SqlCommandTelemetryInterceptor : DbCommandInterceptor
{
    private readonly ILogger<SqlCommandTelemetryInterceptor> _logger;
    private readonly IHttpContextAccessor _http;

    public SqlCommandTelemetryInterceptor(
        ILogger<SqlCommandTelemetryInterceptor> logger,
        IHttpContextAccessor http)
    {
        _logger = logger;
        _http = http;
    }

    private void Executed(DbCommand command, CommandExecutedEventData data)
    {
        var ms = data.Duration.TotalMilliseconds;
        if (ms < ProductionSqlTelemetry.SlowCommandMs &&
            !ProductionSqlTelemetry.IsVideoRelated(_http))
            return;

        _logger.LogInformation(
            "SQL_COMMAND command_id={CommandId} connection_id={ConnectionId} kind={Kind} command_ms={ElapsedMs:F1} command_timeout_s={TimeoutSeconds} sql_fingerprint={Fingerprint} route={RouteTemplate} request_id={RequestId} trace_id={TraceId}",
            data.CommandId, data.ConnectionId, data.ExecuteMethod, ms,
            command.CommandTimeout, ProductionSqlTelemetry.Fingerprint(command),
            ProductionSqlTelemetry.Route(_http), ProductionSqlTelemetry.RequestId(_http),
            ProductionSqlTelemetry.Trace(_http));
    }

    public override DbDataReader ReaderExecuted(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        Executed(command, eventData);
        return result;
    }

    public override ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
        CancellationToken cancellationToken = default)
    {
        Executed(command, eventData);
        return new ValueTask<DbDataReader>(result);
    }

    public override int NonQueryExecuted(
        DbCommand command, CommandExecutedEventData eventData, int result)
    {
        Executed(command, eventData);
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        Executed(command, eventData);
        return new ValueTask<int>(result);
    }

    public override object? ScalarExecuted(
        DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        Executed(command, eventData);
        return result;
    }

    public override ValueTask<object?> ScalarExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, object? result,
        CancellationToken cancellationToken = default)
    {
        Executed(command, eventData);
        return new ValueTask<object?>(result);
    }

    public override InterceptionResult DataReaderDisposing(
        DbCommand command, DataReaderDisposingEventData eventData, InterceptionResult result)
    {
        var ms = eventData.Duration.TotalMilliseconds;
        if (ms >= ProductionSqlTelemetry.SlowCommandMs ||
            ProductionSqlTelemetry.IsVideoRelated(_http))
        {
            _logger.LogInformation(
                "SQL_READER command_id={CommandId} connection_id={ConnectionId} reader_lifetime_ms={ElapsedMs:F1} read_operations={ReadCount} sql_fingerprint={Fingerprint} route={RouteTemplate} request_id={RequestId} trace_id={TraceId}",
                eventData.CommandId, eventData.ConnectionId, ms, eventData.ReadCount,
                ProductionSqlTelemetry.Fingerprint(command), ProductionSqlTelemetry.Route(_http),
                ProductionSqlTelemetry.RequestId(_http), ProductionSqlTelemetry.Trace(_http));
        }

        return result;
    }

    private void Failed(DbCommand command, CommandErrorEventData data, CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "SQL_FAILURE command_id={CommandId} connection_id={ConnectionId} command_ms={ElapsedMs:F1} exception_type={ExceptionType} sql_error_number={SqlErrorNumber} cancellation={CancellationReason} sql_fingerprint={Fingerprint} route={RouteTemplate} request_id={RequestId} trace_id={TraceId}",
            data.CommandId, data.ConnectionId, data.Duration.TotalMilliseconds,
            data.Exception.GetType().Name, ProductionSqlTelemetry.SqlNumber(data.Exception),
            ProductionSqlTelemetry.Cancellation(_http, cancellationToken),
            ProductionSqlTelemetry.Fingerprint(command), ProductionSqlTelemetry.Route(_http),
            ProductionSqlTelemetry.RequestId(_http), ProductionSqlTelemetry.Trace(_http));
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
        => Failed(command, eventData, CancellationToken.None);

    public override Task CommandFailedAsync(
        DbCommand command, CommandErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Failed(command, eventData, cancellationToken);
        return Task.CompletedTask;
    }

    private void Canceled(DbCommand command, CommandEndEventData data, CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "SQL_CANCELLED command_id={CommandId} connection_id={ConnectionId} command_ms={ElapsedMs:F1} cancellation={CancellationReason} sql_fingerprint={Fingerprint} route={RouteTemplate} request_id={RequestId} trace_id={TraceId}",
            data.CommandId, data.ConnectionId, data.Duration.TotalMilliseconds,
            ProductionSqlTelemetry.Cancellation(_http, cancellationToken),
            ProductionSqlTelemetry.Fingerprint(command), ProductionSqlTelemetry.Route(_http),
            ProductionSqlTelemetry.RequestId(_http), ProductionSqlTelemetry.Trace(_http));
    }

    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData)
        => Canceled(command, eventData, CancellationToken.None);

    public override Task CommandCanceledAsync(
        DbCommand command, CommandEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Canceled(command, eventData, cancellationToken);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Connection-opening duration includes pooling acquisition, connection setup
/// and login; it cannot individually attribute those phases.
/// </summary>
public sealed class SqlConnectionTelemetryInterceptor : DbConnectionInterceptor
{
    private readonly ILogger<SqlConnectionTelemetryInterceptor> _logger;
    private readonly IHttpContextAccessor _http;

    public SqlConnectionTelemetryInterceptor(
        ILogger<SqlConnectionTelemetryInterceptor> logger, IHttpContextAccessor http)
    {
        _logger = logger;
        _http = http;
    }

    private void Opened(ConnectionEndEventData data)
    {
        var ms = data.Duration.TotalMilliseconds;
        if (ms < ProductionSqlTelemetry.SlowOpenMs &&
            !ProductionSqlTelemetry.IsVideoRelated(_http))
            return;

        _logger.LogInformation(
            "SQL_CONNECTION_OPEN connection_id={ConnectionId} open_ms={ElapsedMs:F1} route={RouteTemplate} request_id={RequestId} trace_id={TraceId}",
            data.ConnectionId, ms, ProductionSqlTelemetry.Route(_http),
            ProductionSqlTelemetry.RequestId(_http), ProductionSqlTelemetry.Trace(_http));
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        => Opened(eventData);

    public override Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        Opened(eventData);
        return Task.CompletedTask;
    }

    private void OpenFailed(ConnectionErrorEventData data, CancellationToken cancellationToken)
    {
        _logger.LogWarning(
            "SQL_CONNECTION_FAILURE connection_id={ConnectionId} duration_ms={ElapsedMs:F1} exception_type={ExceptionType} sql_error_number={SqlErrorNumber} cancellation={CancellationReason} route={RouteTemplate} request_id={RequestId} trace_id={TraceId}",
            data.ConnectionId, data.Duration.TotalMilliseconds, data.Exception.GetType().Name,
            ProductionSqlTelemetry.SqlNumber(data.Exception),
            ProductionSqlTelemetry.Cancellation(_http, cancellationToken),
            ProductionSqlTelemetry.Route(_http), ProductionSqlTelemetry.RequestId(_http),
            ProductionSqlTelemetry.Trace(_http));
    }

    public override void ConnectionFailed(DbConnection connection, ConnectionErrorEventData eventData)
        => OpenFailed(eventData, CancellationToken.None);

    public override Task ConnectionFailedAsync(
        DbConnection connection, ConnectionErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        OpenFailed(eventData, cancellationToken);
        return Task.CompletedTask;
    }
}
