export interface ChannelDto {
  id: string;
  youTubeChannelId: string;
  handle?: string | null;
  name: string;
  description?: string | null;
  thumbnailUrl?: string | null;
  uploadsPlaylistId?: string | null;
  storageKey: string;
  isEnabled: boolean;
  monitorUploads: boolean;
  monitorLive: boolean;
  isSubscribed: boolean;
  addedAtUtc: string;
  updatedAtUtc: string;
  lastScanAtUtc?: string | null;
  lastSuccessfulScanAtUtc?: string | null;
  lastLiveCheckAtUtc?: string | null;
  lastKnownVideoPublishedAtUtc?: string | null;
  lastError?: string | null;
  downloadedCount: number;
  duplicateCount: number;
  unwatchedCount: number;
  isCurrentlyLive: boolean;
  liveVideoId?: string | null;
  liveVideoYouTubeId?: string | null;
  liveVideoTitle?: string | null;
  liveVideoThumbnailUrl?: string | null;
  captureState?: string | null;
  captureMode?: string | null;
  isActuallyRecording: boolean;
  recordingBytes?: number | null;
  recordingStartedAtUtc?: string | null;
  recordingHeartbeatAtUtc?: string | null;
  captureError?: string | null;
  nextCaptureRetryAtUtc?: string | null;
  captureAttemptCount?: number | null;
}

export interface DuplicateRef {
  id: string;
  title: string;
  youtubeVideoId: string;
}

export interface VideoDto {
  id: string;
  youtubeVideoId: string;
  title: string;
  description?: string | null;
  channelId: string;
  channelName: string;
  channelThumbnailUrl?: string | null;
  publishedAtUtc?: string | null;
  downloadedAtUtc?: string | null;
  durationSeconds?: number | null;
  viewCount?: number | null;
  likeCount?: number | null;
  commentCount?: number | null;
  videoType: string;
  liveStatus?: string | null;
  thumbnailUrl?: string | null;
  streamUrl: string;
  captionsUrl?: string | null;
  hasCaptions: boolean;
  isDuplicate: boolean;
  duplicateState: string;
  duplicateScore?: number | null;
  duplicateOf?: DuplicateRef | null;
  watchPosition: number;
  watchPercentage: number;
  isCompleted: boolean;
  fileSizeBytes?: number | null;
  width?: number | null;
  height?: number | null;
  mimeType?: string | null;
  downloadState: string;
  processingState: string;
  thumbnailState: string;
  isCurrentlyLive: boolean;
  captureState?: string | null;
  captureMode?: string | null;
  recordingBytes?: number | null;
  recordingHeartbeatAtUtc?: string | null;
  captureError?: string | null;
  actualLiveStartAtUtc?: string | null;
  isActuallyRecording: boolean;
  recordingStartedAtUtc?: string | null;
  nextCaptureRetryAtUtc?: string | null;
  captureAttemptCount?: number | null;
  isPartialCapture?: boolean | null;
  captureNote?: string | null;
}

export interface Paged<T> {
  items: T[];
  page: number;
  pageSize: number;
  total: number;
}

export interface CaptionDto {
  id: string;
  language: string;
  kind: string;
  url: string;
}

export interface VideoCommentDto {
  id: string;
  author: string;
  text: string;
  likeCount: number;
  publishedAtUtc?: string | null;
  replies: VideoCommentDto[];
  youtubeCommentId?: string | null;
}

export interface BlockedAuthorDto {
  id: string;
  authorChannelId?: string | null;
  authorName: string;
  reason?: string | null;
  youTubeReportStatus: string;
  blockedAtUtc: string;
}

export interface StorageFileDto {
  relativePath: string;
  sizeBytes: number;
  modifiedUtc?: string | null;
}

export interface MultiFileVideoDto {
  videoId?: string | null;
  youtubeVideoId?: string | null;
  title?: string | null;
  extraFiles: StorageFileDto[];
}

export interface StorageAuditDto {
  orphans: StorageFileDto[];
  multiFile: MultiFileVideoDto[];
  tempLeftovers: StorageFileDto[];
  truncated: boolean;
}

export interface DuplicateSideDto {
  videoId: string;
  youtubeVideoId: string;
  title: string;
  channelName: string;
  channelId: string;
  durationSeconds?: number | null;
  publishedAtUtc?: string | null;
}

export interface DuplicatePairDto {
  a: DuplicateSideDto;
  b: DuplicateSideDto;
  score: number;
  sameChannel: boolean;
  /** Server verdict under the improved cross-source scoring. */
  state?: string | null;
}

export interface DuplicatesAuditDto {
  pairs: DuplicatePairDto[];
  scannedVideos: number;
  comparedPairs: number;
  minScore: number;
  duplicateThreshold: number;
  possibleThreshold: number;
  truncated: boolean;
  totalVideos: number;
}

export interface ForumThreadDto {
  id: string;
  author: string;
  text: string;
  likeCount: number;
  publishedAtUtc?: string | null;
  youtubeCommentId?: string | null;
  videoId: string;
  videoTitle: string;
  channelName: string;
  channelId: string;
  replyCount: number;
  lastReplyAtUtc?: string | null;
  isRead: boolean;
  isHidden?: boolean | null;
}

export interface ForumReplyDto {
  id: string;
  author: string;
  text: string;
  likeCount: number;
  publishedAtUtc?: string | null;
  youtubeCommentId?: string | null;
  isHidden?: boolean | null;
  replies?: ForumReplyDto[] | null;
}

export interface ForumThreadDetailDto {
  thread: ForumThreadDto;
  replies: ForumReplyDto[];
}

export interface ForumFeedDto {
  items: ForumThreadDto[];
  page: number;
  pageSize: number;
  total: number;
  blockedHidden: number;
  readHidden: number;
  hiddenHidden?: number | null;
  videoTotalComments?: number | null;
}

export interface ForumVideoDto {
  videoId: string;
  videoTitle: string;
  channelName: string;
  channelId: string;
  threadCount: number;
  replyCount: number;
  unreadCount: number;
  lastActivityAtUtc?: string | null;
  isWatched: boolean;
}

export interface CommentFriendDto {
  id: string;
  authorChannelId?: string | null;
  authorName: string;
  createdAtUtc: string;
}

export interface CommenterRankDto {
  author: string;
  authorChannelId?: string | null;
  comments: number;
  threads: number;
  tier?: string | null;
}

export interface AuthorActivityItemDto {
  commentId: string;
  author: string;
  text: string;
  likeCount: number;
  publishedAtUtc?: string | null;
  youtubeCommentId?: string | null;
  videoId: string;
  videoTitle: string;
  channelName: string;
  isThread: boolean;
}

export interface AuthorActivityDto {
  author: string;
  threadCount: number;
  replyCount: number;
  totalLikes: number;
  items: AuthorActivityItemDto[];
  page: number;
  pageSize: number;
  total: number;
  isFriend: boolean;
}

export interface PlaylistDto {
  id: string;
  name: string;
  description?: string | null;
  videoCount: number;
  watchedCount: number;
  totalDurationSeconds: number;
  createdAtUtc: string;
  updatedAtUtc: string;
}

export interface PlaylistDetailDto {
  playlist: PlaylistDto;
  items: VideoDto[];
}

export interface VideoDetail {
  video: VideoDto;
  relativeVideoPath?: string | null;
  captions: CaptionDto[];
  progress?: PlaybackDto | null;
}

export interface PlaybackDto {
  positionSeconds: number;
  durationSeconds: number;
  percentage: number;
  isCompleted: boolean;
  updatedAtUtc?: string | null;
}

export interface JobDto {
  id: string;
  type: string;
  status: string;
  priority: number;
  dedupeKey?: string | null;
  channelId?: string | null;
  videoId?: string | null;
  videoTitle?: string | null;
  channelName?: string | null;
  progressPercent: number;
  progressText?: string | null;
  attemptCount: number;
  maxAttempts: number;
  nextAttemptAtUtc?: string | null;
  cancellationRequested: boolean;
  createdAtUtc: string;
  queuedAtUtc?: string | null;
  startedAtUtc?: string | null;
  completedAtUtc?: string | null;
  heartbeatAtUtc?: string | null;
  workerInstance?: string | null;
  lastError?: string | null;
}

export interface JobLogDto {
  id: number;
  timestampUtc: string;
  level: string;
  message: string;
  dataJson?: string | null;
}

export interface DashboardDto {
  totalChannels: number;
  enabledChannels: number;
  totalVideos: number;
  downloadedVideos: number;
  unwatchedVideos: number;
  watchedVideos: number;
  duplicates: number;
  possibleDuplicates: number;
  activeDownloads: number;
  activeLiveRecordings: number;
  failedJobs: number;
  lastGlobalScan?: string | null;
  nextGlobalScan?: string | null;
  mediaStorageBytes: number;
  freeDiskBytes?: number | null;
}

export interface ServiceEntryDto {
  label: string;
  loaded: boolean;
  pid?: number | null;
  state: string;
}

export interface ServiceStatusDto {
  services: ServiceEntryDto[];
  serverCopies: number;
  tunnelUrl?: string | null;
  mediaBrowsable: boolean;
  checkedAtUtc: string;
}

export interface DiagnosticsDto {
  version: string;
  databaseOk: boolean;
  databaseInfo?: string | null;
  mediaRoot: string;
  mediaRootWritable: boolean;
  freeDiskBytes?: number | null;
  ytDlpFound: boolean;
  ytDlpVersion?: string | null;
  ffmpegFound: boolean;
  ffmpegVersion?: string | null;
  ffprobeFound: boolean;
  ffprobeVersion?: string | null;
  schedulerStatus: string;
  lastSchedulerTick?: string | null;
  workerCounts: number;
  runningJobs: JobDto[];
  youTubeApiConfigured: boolean;
  videosWithMediaMissing: number;
  videosWithThumbnailMissing: number;
  videosWithThumbnailFailed: number;
  videosRequiringRepair: number;
  databaseProvider: string;
  databaseServer?: string | null;
  databaseName?: string | null;
  nextSchedulerTick?: string | null;
  downloadConcurrency: number;
  liveRecordingConcurrency: number;
  runningDownloads: number;
  runningLiveRecordings: number;
  storageState?: string;
  storageReason?: string | null;
  nasMountActive?: boolean;
  nasMountHealthy?: boolean;
  nasIdentityVerified?: boolean;
  mediaRootIsNas?: boolean;
  mediaRootSentinelOk?: boolean;
  mediaRootAvailable?: boolean;
  smbPortReachable?: boolean;
  nasFreeDiskBytes?: number | null;
  lastSuccessfulMountAt?: string | null;
  lastMountAttemptAt?: string | null;
  mountAttemptCount?: number;
  lastMountError?: string | null;
  nextMountRetryAt?: string | null;
  videosMarkedDownloaded?: number;
  videosAvailable?: number;
  videosUnavailableDueToStorage?: number;
  strayLocalMediaFiles?: number;
  pausedStorageJobs?: number;
  storageVerified?: boolean;
  lastStorageVerifiedAt?: string | null;
  lastSyntheticStreamOk?: boolean | null;
  lastSyntheticStreamError?: string | null;
  lastSyntheticStreamAt?: string | null;
  storageDegradedReason?: string | null;
  youTubeQuota?: YouTubeQuotaDto | null;
}

export interface YouTubeQuotaBucketDto {
  quotaMetric: string;
  displayName?: string | null;
  limitName?: string | null;
  unit?: string | null;
  usedUnits?: number | null;
  limitUnits?: number | null;
  remainingUnits?: number | null;
  percentUsed?: number | null;
  isPrimary: boolean;
  asOfUtc?: string | null;
  status: string;
  note?: string | null;
}

export interface YouTubeQuotaProjectionDto {
  basis: string;
  projectedDailyUnits?: number | null;
  projectedMonthUnits?: number | null;
  monthStartUtc?: string | null;
  monthEndUtc?: string | null;
}

export interface YouTubeQuotaDto {
  status: 'ok' | 'stale' | 'unavailable' | 'missing-config' | string;
  source: string;
  projectId?: string | null;
  asOfUtc: string;
  quotaDayStartUtc?: string | null;
  quotaDayEndUtc?: string | null;
  nextResetUtc?: string | null;
  quotaDayLocalDate?: string | null;
  resetAtPt?: string | null;
  resetAtSgt?: string | null;
  cacheAgeSeconds?: number | null;
  partial: boolean;
  error?: string | null;
  reason?: string | null;
  instructions?: string | null;
  buckets: YouTubeQuotaBucketDto[];
  projection?: YouTubeQuotaProjectionDto | null;
}

export function formatDuration(totalSeconds?: number | null): string {
  if (totalSeconds == null || !Number.isFinite(totalSeconds)) return '';
  const s = Math.floor(totalSeconds);
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const sec = s % 60;
  if (h > 0) return `${h}:${String(m).padStart(2, '0')}:${String(sec).padStart(2, '0')}`;
  return `${m}:${String(sec).padStart(2, '0')}`;
}

export function formatBytes(bytes?: number | null): string {
  if (bytes == null) return '';
  if (bytes < 1024) return `${bytes} B`;
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let v = bytes;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  return `${v.toFixed(1)} ${units[i]}`;
}

/** Zero-padded clock, e.g. 14*60+27 -> "00:14:27". Live/duration displays. */
export function formatClock(totalSeconds?: number | null): string {
  if (totalSeconds == null || !Number.isFinite(totalSeconds) || totalSeconds < 0) return '';
  const s = Math.floor(totalSeconds);
  const h = Math.floor(s / 3600);
  const m = Math.floor((s % 3600) / 60);
  const sec = s % 60;
  return `${String(h).padStart(2, '0')}:${String(m).padStart(2, '0')}:${String(sec).padStart(2, '0')}`;
}

/** Seconds elapsed between an ISO timestamp and now; null when unusable. */
export function secondsSince(iso?: string | null, now = Date.now()): number | null {
  if (!iso) return null;
  const t = Date.parse(iso);
  if (Number.isNaN(t)) return null;
  return Math.max(0, Math.floor((now - t) / 1000));
}

/** Compact relative age: "2 sec ago", "5 min ago", "1 hr ago". */
export function formatRelativeAgo(iso?: string | null, now = Date.now()): string {
  const secs = secondsSince(iso, now);
  if (secs == null) return '';
  if (secs < 3) return 'just now';
  if (secs < 60) return `${secs} sec ago`;
  const mins = Math.floor(secs / 60);
  if (mins < 60) return `${mins} min ago`;
  const hrs = Math.floor(mins / 60);
  return `${hrs} hr ago`;
}

export function jobDisplayTitle(j: JobDto): string {
  if (j.videoTitle) return j.videoTitle;
  if (j.channelName) return j.channelName;
  return j.type;
}

export function formatDate(iso?: string | null): string {
  if (!iso) return '';
  try {
    // All timestamps are stored/returned as UTC; display in Singapore time (SGT, UTC+8).
    const sgt = new Intl.DateTimeFormat('en-SG', {
      timeZone: 'Asia/Singapore',
      day: '2-digit',
      month: 'short',
      year: 'numeric',
      hour: '2-digit',
      minute: '2-digit',
      hour12: false,
    }).format(new Date(iso));
    return `${sgt} SGT (UTC+8)`;
  } catch {
    return iso;
  }
}
