using Microsoft.EntityFrameworkCore;
using System.Globalization;
using System.Text.RegularExpressions;
using UWatchTube.Api.Dtos;
using UWatchTube.Domain;
using UWatchTube.Infrastructure;

namespace UWatchTube.Api;

/// <summary>
/// Single source of truth for live-capture state. Every endpoint (videos,
/// channels, dashboard, jobs) maps each video's own liveness against its latest
/// RecordLiveStream job into the same set of states, so every screen agrees.
/// </summary>
public sealed class LiveCaptureProjector
{
    private readonly UWatchTubeDbContext _db;

    public LiveCaptureProjector(UWatchTubeDbContext db) => _db = db;

    /// <summary>A heartbeat older than this means the recorder is no longer in contact.</summary>
    public static readonly TimeSpan HeartbeatFreshWindow = TimeSpan.FromMinutes(2);

    public async Task<Dictionary<Guid, LiveVideoRow>> ForVideosAsync(IReadOnlyList<Video> videos, CancellationToken ct)
    {
        var result = new Dictionary<Guid, LiveVideoRow>();
        if (videos.Count == 0) return result;
        var ids = videos.Select(v => v.Id).ToList();
        var jobs = (await _db.Jobs.AsNoTracking()
            .Where(j => j.Type == JobType.RecordLiveStream && j.VideoId != null && ids.Contains(j.VideoId.Value))
            .ToListAsync(ct))
            .OrderBy(j => j.CreatedAtUtc)
            .ToList();
        var latestByVideo = jobs
            .GroupBy(j => j.VideoId!.Value)
            .ToDictionary(g => g.Key, g => g.Last());
        foreach (var v in videos)
        {
            var latest = latestByVideo.TryGetValue(v.Id, out var j) ? j : null;
            result[v.Id] = new LiveVideoRow(v, Compute(v, latest), latest?.CreatedAtUtc);
        }
        return result;
    }

    public async Task<Dictionary<Guid, ChannelLiveRow>> ForChannelsAsync(IReadOnlyList<Channel> channels, CancellationToken ct)
    {
        var result = new Dictionary<Guid, ChannelLiveRow>();
        if (channels.Count == 0) return result;
        var channelIds = channels.Select(c => c.Id).ToList();
        var videos = await _db.Videos.AsNoTracking()
            .Where(v => channelIds.Contains(v.ChannelId))
            .ToListAsync(ct);
        var rows = await ForVideosAsync(videos, ct);
        var nowUtc = DateTimeOffset.UtcNow;
        foreach (var c in channels)
        {
            // Relevant rows: currently live, or had RecordLiveStream activity in
            // the last 24h (finalizing / just captured / recently failed), which
            // keeps the channel row truthful right after a capture ends.
            var relevant = videos
                .Where(v => v.ChannelId == c.Id)
                .Select(v => rows.GetValueOrDefault(v.Id))
                .Where(r => r is not null)
                .Where(r => r!.Info.IsCurrentlyLive
                    || (r.Info.CaptureState is not ("CaptureFailed" or "CaptureInterrupted")
                        && r!.LatestJobCreatedUtc is not null && nowUtc - r.LatestJobCreatedUtc.Value < TimeSpan.FromHours(24)))
                .ToList()!;
            var rep = relevant
                .OrderByDescending(r => r.Info.IsCurrentlyLive)
                .ThenByDescending(r => r.Video.ActualLiveStartAtUtc ?? r.Video.CreatedAtUtc)
                .FirstOrDefault();
            if (rep is not null)
                result[c.Id] = new ChannelLiveRow(rep.Video, rep.Info);
        }
        return result;
    }

    public LiveCaptureInfo Compute(Video v, Job? job)
    {
        bool isCurrentlyLive = IsLive(v);
        if (job is null)
            return new LiveCaptureInfo(isCurrentlyLive, null, null, null, null, null, null, null, null, false);

        var now = DateTimeOffset.UtcNow;
        bool heartbeatFresh = job.HeartbeatAtUtc is not null
            && now - job.HeartbeatAtUtc.Value < HeartbeatFreshWindow;
        string? mode = ParseCaptureMode(job.ProgressText);
        string? state;
        string? captureError = null;
        DateTimeOffset? startedAt = null;
        DateTimeOffset? nextRetry = null;
        int? attempts = job.AttemptCount > 0 ? job.AttemptCount : null;

        switch (job.Status)
        {
            case JobStatus.Running:
                if (heartbeatFresh)
                {
                    state = mode == "FromStart" ? "RecordingFromStart"
                          : mode == "CurrentPoint" ? "RecordingCurrentPoint"
                          : "Recording";
                }
                else
                {
                    // The recorder went quiet. While the stream is still live that
                    // is a stall; once it has ended the process is finalizing
                    // (merge/mux/move) so progress lines have stopped.
                    state = isCurrentlyLive ? "RecordingStalled" : "Finalizing";
                    captureError = job.LastError;
                }
                startedAt = job.StartedAtUtc;
                break;
            case JobStatus.Queued:
                // A queued capture only belongs to a stream that is still live.
                // An ended video must never project as "capture queued".
                state = isCurrentlyLive ? "CaptureQueued" : "CaptureFailed";
                if (isCurrentlyLive) nextRetry = job.NextAttemptAtUtc;
                break;
            case JobStatus.RetryWaiting:
                // A retry timer belongs only to a stream independently confirmed
                // still live. An ended video must never render "LIVE · RETRYING";
                // it is a failed capture instead.
                state = isCurrentlyLive ? "CaptureRetrying" : "CaptureFailed";
                captureError = job.LastError;
                if (isCurrentlyLive) nextRetry = job.NextAttemptAtUtc;
                break;
            case JobStatus.Failed:
                state = isCurrentlyLive ? "CaptureBlocked" : "CaptureFailed";
                captureError = job.LastError;
                break;
            case JobStatus.Succeeded:
                state = "Captured";
                break;
            case JobStatus.Canceled:
            case JobStatus.Interrupted:
                state = isCurrentlyLive ? "CaptureBlocked" : "CaptureInterrupted";
                captureError = job.LastError;
                break;
            default:
                state = null;
                break;
        }

        bool isActuallyRecording = heartbeatFresh && isCurrentlyLive
            && state is "RecordingFromStart" or "RecordingCurrentPoint" or "Recording";

        return new LiveCaptureInfo(isCurrentlyLive, state, mode,
            ParseRecordingBytes(job.ProgressText), job.HeartbeatAtUtc,
            captureError, startedAt, nextRetry, attempts, isActuallyRecording);
    }

    public static bool IsLive(Video v)
        => (v.LiveStatus is not null &&
            (v.LiveStatus.Equals("live", StringComparison.OrdinalIgnoreCase) ||
             v.LiveStatus.Equals("is_live", StringComparison.OrdinalIgnoreCase)))
           || (v.ActualLiveStartAtUtc is not null && v.ActualLiveEndAtUtc is null);

    public static string? ParseCaptureMode(string? progressText)
    {
        if (string.IsNullOrWhiteSpace(progressText)) return null;
        if (progressText.Contains("from start", StringComparison.OrdinalIgnoreCase)) return "FromStart";
        if (progressText.Contains("current point", StringComparison.OrdinalIgnoreCase)) return "CurrentPoint";
        return null;
    }

    private static readonly Regex RecordedBytesRegex = new(
        @"(?<n>[0-9]+(?:\.[0-9]+)?)\s*(?<u>[KMGT]i?B)(?:\s*/\s*[0-9.]+)?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static long? ParseRecordingBytes(string? progressText)
    {
        if (string.IsNullOrWhiteSpace(progressText)) return null;
        long? best = null;
        foreach (Match m in RecordedBytesRegex.Matches(progressText))
        {
            // A speed such as "7.0 MiB/s" looks like a byte count, but it is a
            // rate — skip any token immediately followed by a "/".
            var rest = progressText[(m.Index + m.Length)..];
            if (rest.Length > 0 && rest[0] == '/' && rest.Length > 1 && char.IsAsciiLetter(rest[1]))
                continue;
            if (!double.TryParse(m.Groups["n"].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out var n)) continue;
            var u = m.Groups["u"].Value.Trim().ToUpperInvariant();

            // A "X / Y" pair carries the downloaded figure in X; yt-dlp writes
            // downloaded first, so that match wins immediately.
            bool hasTotal = m.Groups["u"].Index + m.Groups["u"].Length < m.Index + m.Length;
            if (hasTotal)
                return (long)Math.Round(n * ByteMultiplier(u));

            // During live DASH capture yt-dlp heartbeats concurrent video and
            // audio stream counters ("193.5 MiB", "11.4 MiB"); the recorded file
            // is the dominant one, so report the max rather than bouncing.
            var candidate = (long)Math.Round(n * ByteMultiplier(u));
            if (best is null || candidate > best) best = candidate;
        }
        return best;
    }

    private static double ByteMultiplier(string u) => u switch
    {
        "B" => 1,
        "KB" or "KIB" => 1024,
        "MB" or "MIB" => 1024d * 1024,
        "GB" or "GIB" => 1024d * 1024 * 1024,
        "TB" or "TIB" => 1024d * 1024 * 1024 * 1024,
        _ => 1,
    };
}

/// <summary>A video plus its derived live-capture state.</summary>
public sealed record LiveVideoRow(Video Video, LiveCaptureInfo Info, DateTimeOffset? LatestJobCreatedUtc);

/// <summary>A channel plus its representative (most relevant) live video state.</summary>
public sealed record ChannelLiveRow(Video Video, LiveCaptureInfo Info);