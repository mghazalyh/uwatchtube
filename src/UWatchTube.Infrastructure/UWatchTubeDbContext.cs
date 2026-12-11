using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using UWatchTube.Domain;

namespace UWatchTube.Infrastructure;

public sealed class UWatchTubeDbContext : DbContext
{
    public UWatchTubeDbContext(DbContextOptions<UWatchTubeDbContext> options) : base(options) { }

    public DbSet<Channel> Channels => Set<Channel>();
    public DbSet<Video> Videos => Set<Video>();
    public DbSet<Caption> Captions => Set<Caption>();
    public DbSet<VideoAdSegment> AdSegments => Set<VideoAdSegment>();
    public DbSet<RecoImportAdmission> RecoAdmissions => Set<RecoImportAdmission>();
    public DbSet<VideoComment> VideoComments => Set<VideoComment>();
    public DbSet<Playlist> Playlists => Set<Playlist>();
    public DbSet<PlaylistItem> PlaylistItems => Set<PlaylistItem>();
    public DbSet<PlaybackProgress> PlaybackProgress => Set<PlaybackProgress>();
    public DbSet<Job> Jobs => Set<Job>();
    public DbSet<JobLog> JobLogs => Set<JobLog>();
    public DbSet<ApplicationSetting> Settings => Set<ApplicationSetting>();
    public DbSet<SystemEvent> SystemEvents => Set<SystemEvent>();
    public DbSet<BlockedCommentAuthor> BlockedCommentAuthors => Set<BlockedCommentAuthor>();
    public DbSet<CommentReadState> CommentReadStates => Set<CommentReadState>();
    public DbSet<CommentHiddenState> CommentHiddenStates => Set<CommentHiddenState>();
    public DbSet<CommentFriend> CommentFriends => Set<CommentFriend>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        // SQLite cannot order/compare DateTimeOffset: EF refuses to translate
        // those expressions, which breaks job claiming, the storage verifier
        // and every "latest first" query. A sortable UTC ISO-8601 string keeps
        // the same TEXT columns while making them translatable. SQL Server is
        // untouched (native datetimeoffset).
        if (Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
        {
            const string fmt = "yyyy-MM-ddTHH:mm:ss.fffffffZ";
            var dto = new ValueConverter<DateTimeOffset, string>(
                v => v.ToUniversalTime().ToString(fmt, CultureInfo.InvariantCulture),
                v => DateTimeOffset.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
            var dtoNullable = new ValueConverter<DateTimeOffset?, string?>(
                v => v.HasValue ? v.Value.ToUniversalTime().ToString(fmt, CultureInfo.InvariantCulture) : null,
                v => string.IsNullOrEmpty(v) ? null : DateTimeOffset.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

            foreach (var entity in b.Model.GetEntityTypes())
            {
                foreach (var prop in entity.GetProperties())
                {
                    if (prop.ClrType == typeof(DateTimeOffset)) prop.SetValueConverter(dto);
                    else if (prop.ClrType == typeof(DateTimeOffset?)) prop.SetValueConverter(dtoNullable);
                }
            }
        }

        b.Entity<Channel>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.YouTubeChannelId).IsUnique();
            e.Property(x => x.YouTubeChannelId).HasMaxLength(64).IsRequired();
            e.Property(x => x.Name).HasMaxLength(256).IsRequired();
            e.Property(x => x.Handle).HasMaxLength(128);
            e.Property(x => x.StorageKey).HasMaxLength(64).IsRequired();
        });

        b.Entity<Video>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.YouTubeVideoId).IsUnique();
            e.HasIndex(x => x.ChannelId);
            e.HasIndex(x => x.PublishedAtUtc);
            e.HasIndex(x => x.DownloadedAtUtc);
            e.HasIndex(x => x.DuplicateState);
            e.HasIndex(x => x.IsDownloaded);
            e.HasIndex(x => x.VideoType);
            e.Property(x => x.YouTubeVideoId).HasMaxLength(32).IsRequired();
            e.Property(x => x.Title).HasMaxLength(512).IsRequired();
            e.Property(x => x.ThumbnailLastError).HasMaxLength(1024);
            e.Property(x => x.CaptureNote).HasMaxLength(1024);
            e.Property(x => x.ImportedFrom).HasMaxLength(32);
            e.HasIndex(x => x.ThumbnailState);
            e.HasIndex(x => x.NextMetadataRefreshAtUtc);
            e.Property(x => x.Availability).HasMaxLength(32);
            e.HasOne(x => x.Channel).WithMany(c => c.Videos).HasForeignKey(x => x.ChannelId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.DuplicateOfVideo).WithMany().HasForeignKey(x => x.DuplicateOfVideoId).OnDelete(DeleteBehavior.NoAction);
        });

        b.Entity<Caption>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.VideoId);
            e.HasIndex(x => x.NormalizedHash);
            e.Property(x => x.Language).HasMaxLength(16).IsRequired();
            e.Property(x => x.RelativePath).HasMaxLength(512);
            e.HasOne(x => x.Video).WithMany(v => v.Captions).HasForeignKey(x => x.VideoId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<RecoImportAdmission>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.YouTubeVideoId);
            e.HasIndex(x => x.AcceptedAtUtc);
            e.Property(x => x.YouTubeVideoId).HasMaxLength(32).IsRequired();
            e.Property(x => x.State).HasMaxLength(16).IsRequired();
            e.Property(x => x.Error).HasMaxLength(1024);
        });

        b.Entity<VideoAdSegment>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.VideoId);
            e.Property(x => x.Kind).HasMaxLength(16).IsRequired();
            e.Property(x => x.Source).HasMaxLength(16).IsRequired();
            e.HasOne(x => x.Video).WithMany(v => v.AdSegments).HasForeignKey(x => x.VideoId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<VideoComment>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.VideoId);
            e.HasIndex(x => new { x.VideoId, x.YouTubeCommentId }).IsUnique();
            e.Property(x => x.YouTubeCommentId).HasMaxLength(128).IsRequired();
            e.Property(x => x.ParentYouTubeCommentId).HasMaxLength(128);
            e.HasIndex(x => new { x.VideoId, x.ParentYouTubeCommentId });
            e.Property(x => x.Author).HasMaxLength(256).IsRequired();
            e.Property(x => x.Text).HasMaxLength(4000).IsRequired();
            e.Property(x => x.AuthorChannelId).HasMaxLength(64);
            e.HasIndex(x => x.AuthorChannelId);
            e.HasOne(x => x.Video).WithMany(v => v.Comments).HasForeignKey(x => x.VideoId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<BlockedCommentAuthor>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.AuthorChannelId).HasMaxLength(64);
            e.HasIndex(x => x.AuthorChannelId).IsUnique().HasFilter("[AuthorChannelId] IS NOT NULL");
            e.Property(x => x.AuthorName).HasMaxLength(256).IsRequired();
            e.HasIndex(x => x.AuthorName);
            e.Property(x => x.Reason).HasMaxLength(512);
            e.Property(x => x.YouTubeReportStatus).HasMaxLength(128).IsRequired();
        });

        b.Entity<CommentReadState>(e =>
        {
            e.HasKey(x => x.VideoCommentId);
            e.HasOne(x => x.VideoComment).WithMany().HasForeignKey(x => x.VideoCommentId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CommentHiddenState>(e =>
        {
            e.HasKey(x => x.VideoCommentId);
            e.HasOne(x => x.VideoComment).WithMany().HasForeignKey(x => x.VideoCommentId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CommentFriend>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.AuthorChannelId).HasMaxLength(64);
            e.HasIndex(x => x.AuthorChannelId).IsUnique().HasFilter("[AuthorChannelId] IS NOT NULL");
            e.Property(x => x.AuthorName).HasMaxLength(256).IsRequired();
            e.HasIndex(x => x.AuthorName);
        });

        b.Entity<Playlist>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(256).IsRequired();
            e.Property(x => x.Description).HasMaxLength(2000);
            e.HasIndex(x => x.Name);
        });

        b.Entity<PlaylistItem>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.PlaylistId);
            e.HasIndex(x => x.VideoId);
            e.HasIndex(x => new { x.PlaylistId, x.VideoId }).IsUnique();
            e.HasOne(x => x.Playlist).WithMany(p => p.Items).HasForeignKey(x => x.PlaylistId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Video).WithMany().HasForeignKey(x => x.VideoId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PlaybackProgress>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.VideoId).IsUnique();
            e.HasOne(x => x.Video).WithOne(v => v.PlaybackProgress).HasForeignKey<PlaybackProgress>(x => x.VideoId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Job>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.NextAttemptAtUtc);
            e.HasIndex(x => x.Priority);
            e.HasIndex(x => x.CreatedAtUtc);
            // Concurrency-safe active-job deduplication: only one active job
            // (Queued/Running/RetryWaiting) may own a dedupe key. Terminal rows
            // are excluded so the same key can be reused after completion.
            e.HasIndex(x => x.DedupeKey).IsUnique().HasFilter("[DedupeKey] IS NOT NULL AND [Status] IN (0, 1, 5)");
            e.HasIndex(x => x.ChannelId);
            e.HasIndex(x => x.VideoId);
            e.Property(x => x.DedupeKey).HasMaxLength(256);
            e.Property(x => x.WorkerInstance).HasMaxLength(128);
        });

        b.Entity<JobLog>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.JobId);
            e.HasIndex(x => x.TimestampUtc);
            e.HasOne(x => x.Job).WithMany(j => j.Logs).HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ApplicationSetting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(128);
        });

        b.Entity<SystemEvent>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Type);
            e.HasIndex(x => x.CreatedAtUtc);
        });
    }
}

// Shadow helper to avoid loading big texts in list queries: not mapped as entity property.
// We extend Video with a non-persisted helper via partial? Instead keep simple: no-op.
public static class VideoQueryHelpers
{
    public static IQueryable<Video> ForLibrary(this IQueryable<Video> q) => q.AsNoTracking();
}
