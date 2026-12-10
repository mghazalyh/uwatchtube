namespace UWatchTube.Domain;

public sealed class UWatchTubeOptions
{
    public const string SectionName = "UWatchTube";
    public string YouTubeApiKey { get; set; } = string.Empty;
    /// <summary>Google Cloud project that owns the YouTube Data API key.
    /// Required for accurate quota diagnostics via Cloud Monitoring / Service
    /// Usage. Empty disables the quota panel with a "missing-config" status.
    /// A YouTube API key alone is never enough to read project quota.</summary>
    public string GoogleCloudProjectId { get; set; } = string.Empty;
    /// <summary>Optional explicit path to Google Application Default
    /// Credentials (service account or authorized_user JSON). Falls back to
    /// GOOGLE_APPLICATION_CREDENTIALS and the standard gcloud ADC file.</summary>
    public string GoogleApplicationCredentials { get; set; } = string.Empty;
    /// <summary>How long a successful Google quota snapshot is reused.</summary>
    public int YouTubeQuotaCacheSeconds { get; set; } = 60;
    /// <summary>How long before a Google quota snapshot is considered stale.</summary>
    public int YouTubeQuotaStaleMinutes { get; set; } = 10;
    /// <summary>Background refresh cadence for the Google quota snapshot.</summary>
    public int YouTubeQuotaRefreshMinutes { get; set; } = 5;
    public string SqlServerConnectionString { get; set; } = string.Empty;
    public string DatabaseProvider { get; set; } = "SqlServer";
    public string MediaRoot { get; set; } = "./data/media";
    public string TempRoot { get; set; } = "./data/temp";
    public string LogsRoot { get; set; } = "./data/logs";
    public string YtDlpPath { get; set; } = "yt-dlp";
    public string FfmpegPath { get; set; } = "ffmpeg";
    public string FfprobePath { get; set; } = "ffprobe";
    public int HttpPort { get; set; } = 8080;
    public double ScanIntervalHours { get; set; } = 4;
    public double LiveMonitorIntervalMinutes { get; set; } = 5;
    public int DownloadConcurrency { get; set; } = 2;
    public int LiveRecordingConcurrency { get; set; } = 3;
    public int JobWorkerConcurrency { get; set; } = 4;
    public double DuplicateThreshold { get; set; } = 0.90;
    public double PossibleDuplicateThreshold { get; set; } = 0.80;
    public double MarkWatchedPercentage { get; set; } = 0.90;
    public int JobLogRetentionDays { get; set; } = 30;
    /// <summary>Delete downloaded media older than this many days for the
    /// channel allowlist below. 0 disables the sweep.</summary>
    public int MediaRetentionDays { get; set; } = 30;
    /// <summary>Comma-separated YouTube channel IDs (UC...) eligible for the
    /// media-retention sweep. Other channels are left alone.</summary>
    public string MediaRetentionChannelIds { get; set; } =
        "UCM-rVUVha1koyiqgUwm505A,UCT4LlKacuIJd0sB-9OtuFDA,UCWdkdpfxKpfi6aGT8hwFXtA";
    /// <summary>Log what would be removed without deleting files or rows.</summary>
    public bool MediaRetentionDryRun { get; set; } = true;
    public int InitialBackfillCount { get; set; } = 0;
    /// <summary>Videos shorter than this (seconds) are ignored: not auto-downloaded
    /// and hidden from Library/History. 0 disables the filter. UI presents minutes.</summary>
    public int MinimumVideoDurationSeconds { get; set; } = 720;
    /// <summary>Path to the signed iOS IPA served for OTA install
    /// (/api/v1/ios/ipa). Copy each release's *-signed.ipa there on deploy.</summary>
    public string IosDistPath { get; set; } = "./dist-ios/UWatchTubeiOS-signed.ipa";
    /// <summary>Public HTTPS base used in the OTA manifest (itms-services
    /// requires HTTPS). Defaults to the reserved zrok share.</summary>
    public string IosPublicBaseUrl { get; set; } = string.Empty;
    /// <summary>Optional YouTube PO token for yt-dlp subtitle fetches, in
    /// yt-dlp form "client.context+TOKEN" (e.g. from your logged-in browser
    /// via the PO-Token guide). Empty = use PO-exempt player clients instead.
    /// Needed only if YouTube starts demanding tokens on every client.</summary>
    public string YoutubePoToken { get; set; } = string.Empty;
    /// <summary>Local transcription fallback (immune to PO/429 walls).
    /// Master switch; disable to keep yt-dlp-only behavior.</summary>
    public bool WhisperEnabled { get; set; } = true;
    /// <summary>whisper.cpp binary (bare name resolves via PATH).</summary>
    public string WhisperPath { get; set; } = "whisper-cli";
    /// <summary>Whisper model file (content-root relative ok). Auto-downloaded
    /// (base.en, ~150MB) on first use when missing.</summary>
    public string WhisperModelPath { get; set; } = "./data/models/ggml-base.en.bin";
    /// <summary>Repeat-read ad detection + auto-skip segments. Master switch.</summary>
    public bool AdSegmentsEnabled { get; set; } = true;
    /// <summary>Mirror watched state to YouTube (unofficial: yt-dlp mark-watched
    /// using a logged-in cookies file). Off until cookies are configured.</summary>
    public bool YouTubeSyncEnabled { get; set; } = false;
    /// <summary>Netscape cookies.txt exported from a logged-in YouTube browser
    /// session (content-root relative ok). Keep it out of git; mode 600.</summary>
    public string YouTubeCookiesFile { get; set; } = "./config/youtube-cookies.txt";
    /// <summary>Minimum seconds between mark-watched calls (gentle throttle).</summary>
    public int YouTubeSyncIntervalSeconds { get; set; } = 45;

    // ---- Experimental Reco feed (authenticated YouTube homepage) ----
    /// <summary>Master switch for the Reco tab and imports.</summary>
    public bool RecoFeedEnabled { get; set; } = true;
    /// <summary>Only recommendations published within this many days are shown.</summary>
    public int RecoMaxAgeDays { get; set; } = 14;
    /// <summary>Metadata cache lifetime for the upstream recommendation feed.</summary>
    public int RecoFeedCacheMinutes { get; set; } = 10;
    /// <summary>Hard cap on items returned by the feed.</summary>
    public int RecoFeedMaxItems { get; set; } = 60;
    /// <summary>Homepage continuation pages to follow (bounded; 1-5).</summary>
    public int RecoFeedPages { get; set; } = 3;
    /// <summary>Daily admission cap for new Reco imports (persisted).</summary>
    public int RecoImportCapPerDay { get; set; } = 10;
    /// <summary>Timezone that defines the import-day boundary (UTC storage).</summary>
    public string RecoImportDayTimeZone { get; set; } = "Asia/Singapore";
    /// <summary>Refuse imports when free disk falls below this (GB).</summary>
    public int RecoMinimumFreeDiskGb { get; set; } = 5;

    // ---- Storage integrity / NAS mount supervision ----
    /// <summary>Require the media root to live on a verified network (SMB)
    /// mount. null = auto: required when MediaRoot is under /Volumes.</summary>
    public bool? StorageRequireNetworkMount { get; set; }
    /// <summary>Optional explicit identity for the media root. Empty = derive
    /// from the SMB mount source and the media root's share-relative path.</summary>
    public string StorageRootIdentity { get; set; } = string.Empty;
    /// <summary>Sentinel file (inside MediaRoot) that proves this is the same
    /// verified NAS root. Bootstrapped only after a verified SMB mount.</summary>
    public string StorageSentinelName { get; set; } = ".uwatchtube-root-id";
    /// <summary>Refuse writes when the NAS volume has less free space (GB).</summary>
    public int StorageMinimumFreeGb { get; set; } = 5;
    /// <summary>Health poll cadence for the in-process supervisor (seconds).</summary>
    public int StorageHealthCheckSeconds { get; set; } = 5;
    /// <summary>Minimum seconds between recovery-script spawns.</summary>
    public int StorageRecoveryCooldownSeconds { get; set; } = 30;
    /// <summary>Mount supervisor script invoked on storage loss. Empty disables
    /// request-driven triggering (launchd supervisor still owns recovery).</summary>
    public string StorageMountScript { get; set; } = string.Empty;
    /// <summary>Where stray media found on the local boot disk is quarantined
    /// before the real mount is restored. Empty = &lt;LogsRoot&gt;/../stray-media.</summary>
    public string StorageQuarantineRoot { get; set; } = string.Empty;

    public TimeSpan ScanInterval => TimeSpan.FromHours(ScanIntervalHours);
    public TimeSpan LiveMonitorInterval => TimeSpan.FromMinutes(LiveMonitorIntervalMinutes);
    public double MarkWatchedFraction => MarkWatchedPercentage > 1 ? MarkWatchedPercentage / 100.0 : MarkWatchedPercentage;

    /// <summary>Detached copy. Callers may mutate the result freely; the
    /// process-wide defaults instance must never be mutated (it feeds the
    /// DbContext connection string).</summary>
    public UWatchTubeOptions Clone() => new()
    {
        YouTubeApiKey = YouTubeApiKey,
        GoogleCloudProjectId = GoogleCloudProjectId,
        GoogleApplicationCredentials = GoogleApplicationCredentials,
        YouTubeQuotaCacheSeconds = YouTubeQuotaCacheSeconds,
        YouTubeQuotaStaleMinutes = YouTubeQuotaStaleMinutes,
        YouTubeQuotaRefreshMinutes = YouTubeQuotaRefreshMinutes,
        SqlServerConnectionString = SqlServerConnectionString,
        DatabaseProvider = DatabaseProvider,
        MediaRoot = MediaRoot,
        TempRoot = TempRoot,
        LogsRoot = LogsRoot,
        YtDlpPath = YtDlpPath,
        FfmpegPath = FfmpegPath,
        FfprobePath = FfprobePath,
        HttpPort = HttpPort,
        ScanIntervalHours = ScanIntervalHours,
        LiveMonitorIntervalMinutes = LiveMonitorIntervalMinutes,
        DownloadConcurrency = DownloadConcurrency,
        LiveRecordingConcurrency = LiveRecordingConcurrency,
        JobWorkerConcurrency = JobWorkerConcurrency,
        DuplicateThreshold = DuplicateThreshold,
        PossibleDuplicateThreshold = PossibleDuplicateThreshold,
        MarkWatchedPercentage = MarkWatchedPercentage,
        JobLogRetentionDays = JobLogRetentionDays,
        MediaRetentionDays = MediaRetentionDays,
        MediaRetentionChannelIds = MediaRetentionChannelIds,
        MediaRetentionDryRun = MediaRetentionDryRun,
        InitialBackfillCount = InitialBackfillCount,
        MinimumVideoDurationSeconds = MinimumVideoDurationSeconds,
        IosDistPath = IosDistPath,
        IosPublicBaseUrl = IosPublicBaseUrl,
        YoutubePoToken = YoutubePoToken,
        WhisperEnabled = WhisperEnabled,
        WhisperPath = WhisperPath,
        WhisperModelPath = WhisperModelPath,
        AdSegmentsEnabled = AdSegmentsEnabled,
        YouTubeSyncEnabled = YouTubeSyncEnabled,
        YouTubeCookiesFile = YouTubeCookiesFile,
        YouTubeSyncIntervalSeconds = YouTubeSyncIntervalSeconds,
        RecoFeedEnabled = RecoFeedEnabled,
        RecoMaxAgeDays = RecoMaxAgeDays,
        RecoFeedCacheMinutes = RecoFeedCacheMinutes,
        RecoFeedMaxItems = RecoFeedMaxItems,
        RecoFeedPages = RecoFeedPages,
        RecoImportCapPerDay = RecoImportCapPerDay,
        RecoImportDayTimeZone = RecoImportDayTimeZone,
        RecoMinimumFreeDiskGb = RecoMinimumFreeDiskGb,
        StorageRequireNetworkMount = StorageRequireNetworkMount,
        StorageRootIdentity = StorageRootIdentity,
        StorageSentinelName = StorageSentinelName,
        StorageMinimumFreeGb = StorageMinimumFreeGb,
        StorageHealthCheckSeconds = StorageHealthCheckSeconds,
        StorageRecoveryCooldownSeconds = StorageRecoveryCooldownSeconds,
        StorageMountScript = StorageMountScript,
        StorageQuarantineRoot = StorageQuarantineRoot,
    };

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (ScanIntervalHours <= 0) errors.Add("ScanIntervalHours must be positive.");
        if (LiveMonitorIntervalMinutes <= 0) errors.Add("LiveMonitorIntervalMinutes must be positive.");
        if (DownloadConcurrency < 1) errors.Add("DownloadConcurrency must be >= 1.");
        if (LiveRecordingConcurrency < 1) errors.Add("LiveRecordingConcurrency must be >= 1.");
        if (JobWorkerConcurrency < 1) errors.Add("JobWorkerConcurrency must be >= 1.");
        if (DuplicateThreshold <= 0 || DuplicateThreshold > 1) errors.Add("DuplicateThreshold must be in (0,1].");
        if (PossibleDuplicateThreshold <= 0 || PossibleDuplicateThreshold > 1) errors.Add("PossibleDuplicateThreshold must be in (0,1].");
        if (PossibleDuplicateThreshold >= DuplicateThreshold) errors.Add("PossibleDuplicateThreshold must be less than DuplicateThreshold.");
        var watched = MarkWatchedFraction;
        if (watched <= 0 || watched > 1) errors.Add("MarkWatchedPercentage must be in (0,100].");
        if (JobLogRetentionDays < 1) errors.Add("JobLogRetentionDays must be >= 1.");
        if (YouTubeQuotaCacheSeconds < 0 || YouTubeQuotaCacheSeconds > 3600) errors.Add("YouTubeQuotaCacheSeconds must be 0-3600.");
        if (YouTubeQuotaStaleMinutes < 1 || YouTubeQuotaStaleMinutes > 1440) errors.Add("YouTubeQuotaStaleMinutes must be 1-1440.");
        if (YouTubeQuotaRefreshMinutes < 1 || YouTubeQuotaRefreshMinutes > 1440) errors.Add("YouTubeQuotaRefreshMinutes must be 1-1440.");
        if (MediaRetentionDays < 0) errors.Add("MediaRetentionDays must be >= 0.");
        if (InitialBackfillCount < 0) errors.Add("InitialBackfillCount must be >= 0.");
        if (MinimumVideoDurationSeconds < 0 || MinimumVideoDurationSeconds > 86400) errors.Add("MinimumVideoDurationSeconds must be 0-86400.");
        if (YouTubeSyncIntervalSeconds < 15 || YouTubeSyncIntervalSeconds > 600) errors.Add("YouTubeSyncIntervalSeconds must be 15-600.");
        if (RecoMaxAgeDays < 1 || RecoMaxAgeDays > 90) errors.Add("RecoMaxAgeDays must be 1-90.");
        if (RecoFeedCacheMinutes < 1 || RecoFeedCacheMinutes > 1440) errors.Add("RecoFeedCacheMinutes must be 1-1440.");
        if (RecoFeedMaxItems < 1 || RecoFeedMaxItems > 100) errors.Add("RecoFeedMaxItems must be 1-100.");
        if (RecoFeedPages < 1 || RecoFeedPages > 5) errors.Add("RecoFeedPages must be 1-5.");
        if (RecoImportCapPerDay < 0 || RecoImportCapPerDay > 100) errors.Add("RecoImportCapPerDay must be 0-100.");
        if (RecoMinimumFreeDiskGb < 0 || RecoMinimumFreeDiskGb > 1000) errors.Add("RecoMinimumFreeDiskGb must be 0-1000.");
        if (HttpPort < 1 || HttpPort > 65535) errors.Add("HttpPort must be 1-65535.");
        if (StorageMinimumFreeGb < 0 || StorageMinimumFreeGb > 100000) errors.Add("StorageMinimumFreeGb must be 0-100000.");
        if (StorageHealthCheckSeconds < 1 || StorageHealthCheckSeconds > 300) errors.Add("StorageHealthCheckSeconds must be 1-300.");
        if (StorageRecoveryCooldownSeconds < 1 || StorageRecoveryCooldownSeconds > 3600) errors.Add("StorageRecoveryCooldownSeconds must be 1-3600.");
        if (string.IsNullOrWhiteSpace(MediaRoot)) errors.Add("MediaRoot is required.");
        if (string.IsNullOrWhiteSpace(TempRoot)) errors.Add("TempRoot is required.");
        return errors;
    }
}

public static class DuplicateClassification
{
    public static DuplicateState Classify(double score, double duplicateThreshold, double possibleThreshold)
    {
        if (score >= duplicateThreshold) return DuplicateState.Duplicate;
        if (score >= possibleThreshold) return DuplicateState.PossibleDuplicate;
        return DuplicateState.Unique;
    }
}

/// <summary>Cross-source duplicate scoring (pure, testable).
/// Reuploads often arrive as YouTube captions on one copy and a Whisper
/// transcription on the other; 5-word MinHash collapses on that wording
/// drift. Word trigram Jaccard stays tolerant, so recall is restored while
/// duration corroboration keeps false positives out. Calibrated on real
/// library data: true reupload = 0.66 trigram, different episodes = 0.02.</summary>
public static class DuplicateSimilarity
{
    public const double TrigramsDuplicate = 0.58;
    public const double TrigramsPossible = 0.50;
    public const double DurationDuplicate = 0.97;
    public const double DurationPossible = 0.95;
    public const double DurationPrefilter = 0.85;
    public const int GramSize = 3;

    public static HashSet<string> WordGrams(string? normalizedText, int n = GramSize)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(normalizedText)) return set;
        var w = normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + n <= w.Length; i++)
            set.Add(string.Join(" ", w.Skip(i).Take(n)));
        return set;
    }

    public static double Jaccard(HashSet<string> a, HashSet<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        int inter = a.Count < b.Count ? a.Count(b.Contains) : b.Count(a.Contains);
        int union = a.Count + b.Count - inter;
        return union <= 0 ? 0 : (double)inter / union;
    }

    /// <summary>Duration ratio; unknown durations return 1 (no penalty).</summary>
    public static double DurationRatio(double? a, double? b)
    {
        if (a is not > 0 || b is not > 0) return 1.0;
        return Math.Min(a.Value, b.Value) / Math.Max(a.Value, b.Value);
    }

    public sealed record Verdict(double Score, DuplicateState State, bool Corroborated);

    /// <summary>Combine MinHash (exact-wording) with trigram (drift-tolerant)
    /// and duration corroboration. A high MinHash alone still wins (identical
    /// source); a mid trigram score is only trusted when both copies have
    /// near-equal duration (a reupload, not a different episode).</summary>
    public static Verdict Decide(double minHashSimilarity, double trigramJaccard,
        double durationRatio, double duplicateThreshold, double possibleThreshold)
    {
        var score = Math.Max(minHashSimilarity, trigramJaccard);
        if (score >= duplicateThreshold)
            return new Verdict(score, DuplicateState.Duplicate, false);
        if (trigramJaccard >= TrigramsDuplicate && durationRatio >= DurationDuplicate)
            return new Verdict(score, DuplicateState.Duplicate, true);
        if (score >= possibleThreshold)
            return new Verdict(score, DuplicateState.PossibleDuplicate, false);
        if (trigramJaccard >= TrigramsPossible && durationRatio >= DurationPossible)
            return new Verdict(score, DuplicateState.PossibleDuplicate, true);
        return new Verdict(score, DuplicateState.Unique, false);
    }
}
