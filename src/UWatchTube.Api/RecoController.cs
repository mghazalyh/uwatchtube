using Microsoft.AspNetCore.Mvc;
using UWatchTube.Api.Dtos;
using UWatchTube.Infrastructure.Reco;

namespace UWatchTube.Api.Controllers;

/// <summary>Experimental Reco feed: the signed-in YouTube homepage, filtered
/// to recent videos, plus import into the normal library pipeline. Never
/// returns cookie material. Failures use the standard ApiError envelope.</summary>
[ApiController]
[Route("api/v1/reco")]
public sealed class RecoController : ControllerBase
{
    private readonly RecoFeedService _feed;
    private readonly RecoImportService _imports;
    private readonly ILogger<RecoController> _logger;

    public RecoController(RecoFeedService feed, RecoImportService imports,
        ILogger<RecoController> logger)
    {
        _feed = feed; _imports = imports; _logger = logger;
    }

    [HttpGet("status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var meta = await _feed.MetaAsync(ct);
            int admitted = meta.Enabled ? await _imports.AdmittedTodayAsync(now, ct) : 0;
            var (_, reset) = await _imports.WindowAsync(now, ct);
            var cap = meta.ImportCapPerDay;
            return Ok(new RecoStatusDto(
                Enabled: meta.Enabled,
                CookiesPresent: meta.CookiesPresent,
                MaxAgeDays: meta.MaxAgeDays,
                ImportsToday: admitted,
                ImportCapPerDay: cap,
                ImportsRemainingToday: cap <= 0 ? int.MaxValue : Math.Max(0, cap - admitted),
                ImportCapResetsAtUtc: reset,
                ServerTimeUtc: now));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reco status failed");
            throw;
        }
    }

    [HttpGet("feed")]
    public async Task<IActionResult> Feed([FromQuery] int limit = 40, [FromQuery] int refresh = 0,
        CancellationToken ct = default)
    {
        try
        {
            var result = await _feed.GetAsync(limit, refresh == 1, ct);
            return Ok(new RecoFeedDto(result.GeneratedAtUtc, result.ServedAtUtc, result.FromCache,
                result.MaxAgeDays,
                result.Items.Select(i => new RecoItemDto(i.YouTubeVideoId, i.Title, i.ChannelTitle,
                    i.ChannelId, i.ThumbnailUrl, i.PublishedAtUtc, i.DurationSeconds, i.ViewCount,
                    i.InLibrary, i.LibraryState, i.LocalVideoId, i.JobId)).ToList()));
        }
        catch (RecoException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("import/{youtubeVideoId}")]
    public async Task<IActionResult> Import(string youtubeVideoId, CancellationToken ct)
    {
        try
        {
            var outcome = await _imports.ImportAsync(youtubeVideoId, ct);
            var dto = new RecoImportDto(outcome.YouTubeVideoId, outcome.LocalVideoId, outcome.JobId,
                outcome.State, outcome.AlreadyImported, outcome.AlreadyDownloaded, outcome.ExistingVideo);
            if (outcome.AlreadyDownloaded || outcome.AlreadyImported) return Ok(dto);
            return StatusCode(StatusCodes.Status202Accepted, dto);
        }
        catch (RecoException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("import/{youtubeVideoId}/status")]
    public async Task<IActionResult> ImportStatus(string youtubeVideoId, CancellationToken ct)
    {
        try
        {
            var s = await _imports.StatusAsync(youtubeVideoId, ct);
            return Ok(new RecoImportStatusDto(s.YouTubeVideoId, s.LocalVideoId, s.JobId, s.State,
                s.Phase, s.ProgressPercent, s.ErrorCode, s.ErrorMessage, s.Retryable, s.UpdatedAtUtc));
        }
        catch (RecoException ex)
        {
            return Error(ex);
        }
    }

    private ObjectResult Error(RecoException ex)
    {
        _logger.LogInformation("Reco {Code}: {Message}", ex.Code, ex.Message);
        return StatusCode(ex.Status, new ApiError(ex.Code, ex.Message, ex.Extra, HttpContext.TraceIdentifier));
    }
}
