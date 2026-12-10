using System.Diagnostics;
using System.Text.Json;
using UWatchTube.Api.Dtos;

namespace UWatchTube.Api;

public sealed class ErrorMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ErrorMiddleware> _logger;

    public ErrorMiddleware(RequestDelegate next, ILogger<ErrorMiddleware> logger)
    {
        _next = next; _logger = logger;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        try
        {
            await _next(ctx);
        }
        catch (KeyNotFoundException ex)
        {
            _logger.LogWarning(ex, "Not found {Path}", ctx.Request.Path);
            await WriteAsync(ctx, 404, "not_found", ex.Message);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(ex, "Bad request {Path}", ctx.Request.Path);
            await WriteAsync(ctx, 400, "bad_request", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Invalid operation {Path}", ctx.Request.Path);
            await WriteAsync(ctx, 400, "invalid_operation", ex.Message);
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogWarning(ex, "Forbidden {Path}", ctx.Request.Path);
            await WriteAsync(ctx, 403, "forbidden", ex.Message);
        }
        catch (OperationCanceledException)
        {
            // Client disconnected; do not write.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error {Path} trace {Trace}", ctx.Request.Path, Activity.Current?.TraceId);
            await WriteAsync(ctx, 500, "internal_error", "An unexpected error occurred.");
        }
    }

    private static async Task WriteAsync(HttpContext ctx, int status, string code, string message)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        var err = new ApiError(code, message, null, Activity.Current?.TraceId.ToString() ?? ctx.TraceIdentifier);
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(err, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    }
}
