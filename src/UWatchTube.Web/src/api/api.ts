import { createApi, fetchBaseQuery } from '@reduxjs/toolkit/query/react';
import type {
  AuthorActivityDto, BlockedAuthorDto, CaptionDto, ChannelDto, CommenterRankDto, CommentFriendDto, DashboardDto, DiagnosticsDto, ForumFeedDto, ForumThreadDetailDto, ForumVideoDto, JobDto, JobLogDto,
  Paged,   PlaybackDto, PlaylistDetailDto, PlaylistDto, StorageAuditDto, DuplicatesAuditDto, ServiceStatusDto,
  VideoCommentDto, VideoDetail, VideoDto,
} from './types';

// Use relative URLs when served by ASP.NET Core (single origin LAN support).
export const api = createApi({
  reducerPath: 'api',
  baseQuery: fetchBaseQuery({ baseUrl: '/api/v1' }),
  tagTypes: ['Channels', 'Videos', 'Jobs', 'Settings', 'Dashboard', 'Diagnostics', 'Playlists', 'BlockedAuthors', 'StorageAudit', 'Forum', 'Friends'],
  endpoints: (b) => ({
    dashboard: b.query<DashboardDto, void>({
      query: () => '/dashboard',
      providesTags: ['Dashboard'],
    }),
    videos: b.query<Paged<VideoDto>, Record<string, string | number | boolean | undefined>>({
      query: (params) => ({ url: '/videos', params: params as any }),
      providesTags: ['Videos'],
    }),
    video: b.query<VideoDetail, string>({
      query: (id) => `/videos/${id}`,
      providesTags: (_r, _e, id) => [{ type: 'Videos', id }],
    }),
    captions: b.query<CaptionDto[], string>({
      query: (id) => `/videos/${id}/captions`,
    }),
    videoComments: b.query<VideoCommentDto[], string>({
      query: (id) => `/videos/${id}/comments`,
      providesTags: (_r, _e, id) => [{ type: 'Videos', id }],
    }),
    refreshComments: b.mutation<VideoCommentDto[], string>({
      query: (id) => ({ url: `/videos/${id}/comments/refresh`, method: 'POST' }),
      invalidatesTags: (_r, _e, id) => [{ type: 'Videos', id }, 'Forum'],
    }),
    blockedAuthors: b.query<BlockedAuthorDto[], void>({
      query: () => '/comments/blocked-authors',
      providesTags: ['BlockedAuthors'],
    }),
    blockCommentAuthor: b.mutation<{ id: string; authorName: string; youtubeReport: string }, { authorChannelId?: string | null; authorName: string; reason?: string; youtubeCommentId?: string; videoId?: string }>({
      query: (body) => ({ url: '/comments/blocked-authors', method: 'POST', body }),
      invalidatesTags: ['BlockedAuthors', 'Videos', 'Forum'],
    }),
    unblockCommentAuthor: b.mutation<void, string>({
      query: (id) => ({ url: `/comments/blocked-authors/${id}`, method: 'DELETE' }),
      invalidatesTags: ['BlockedAuthors', 'Videos', 'Forum'],
    }),
    unblockAuthorByName: b.mutation<{ removed: number }, string>({
      query: (authorName) => ({ url: `/comments/blocked-authors/by-author?authorName=${encodeURIComponent(authorName)}`, method: 'DELETE' }),
      invalidatesTags: ['BlockedAuthors', 'Videos', 'Forum'],
    }),
    authorRanks: b.query<CommenterRankDto[], string>({
      query: (channelId) => `/comments/ranks?channelId=${encodeURIComponent(channelId)}`,
      providesTags: ['Forum'],
    }),
    repairThumbnail: b.mutation<{ jobId?: string; queued: boolean; message?: string }, string>({
      query: (id) => ({ url: `/videos/${id}/thumbnail/repair`, method: 'POST' }),
      invalidatesTags: (_r, _e, id) => [{ type: 'Videos', id }, 'Jobs'],
    }),
    verifyLibrary: b.mutation<{ jobId?: string; queued: boolean; message?: string }, void>({
      query: () => ({ url: '/diagnostics/verify-library', method: 'POST' }),
      invalidatesTags: ['Jobs', 'Diagnostics'],
    }),
    progress: b.query<PlaybackDto, string>({
      query: (id) => `/videos/${id}/progress`,
      providesTags: (_r, _e, id) => [{ type: 'Videos', id }],
    }),
    updateProgress: b.mutation<PlaybackDto, { id: string; positionSeconds: number; durationSeconds: number }>({
      query: ({ id, ...body }) => ({ url: `/videos/${id}/progress`, method: 'PUT', body }),
      // Include the general Videos tag so Library/History lists refresh when a
      // video auto-completes during playback (list moves Library → History).
      invalidatesTags: (_r, _e, { id }) => [{ type: 'Videos', id }, 'Videos', 'Dashboard'],
    }),
    channels: b.query<ChannelDto[], void>({
      query: () => '/channels',
      providesTags: ['Channels'],
    }),
    channel: b.query<ChannelDto, string>({
      query: (id) => `/channels/${id}`,
      providesTags: (_r, _e, id) => [{ type: 'Channels', id }],
    }),
    createChannel: b.mutation<ChannelDto, { input: string; monitorUploads?: boolean; monitorLive?: boolean; downloadLatestNow?: boolean }>({
      query: (body) => ({ url: '/channels', method: 'POST', body }),
      invalidatesTags: ['Channels', 'Dashboard'],
    }),
    updateChannel: b.mutation<ChannelDto, { id: string; patch: Partial<ChannelDto> }>({
      query: ({ id, patch }) => ({ url: `/channels/${id}`, method: 'PUT', body: patch }),
      invalidatesTags: ['Channels'],
    }),
    deleteChannel: b.mutation<{ message?: string }, { id: string; deleteMedia?: boolean }>({
      query: ({ id, deleteMedia }) => ({ url: `/channels/${id}${deleteMedia ? '?deleteMedia=true' : ''}`, method: 'DELETE' }),
      invalidatesTags: ['Channels', 'Dashboard', 'Videos'],
    }),
    scanChannel: b.mutation<{ jobId: string }, string>({
      query: (id) => ({ url: `/channels/${id}/scan`, method: 'POST' }),
      invalidatesTags: ['Jobs'],
    }),
    downloadVideo: b.mutation<{ jobId?: string; queued: boolean; message?: string }, string>({
      query: (id) => ({ url: `/videos/${id}/download`, method: 'POST' }),
      invalidatesTags: (_r, _e, id) => [{ type: 'Videos', id }, 'Jobs', 'Dashboard'],
    }),
    deleteVideo: b.mutation<{ deleted: boolean; filesDeleted: number }, { id: string; deleteMedia: boolean }>({
      query: ({ id, deleteMedia }) => ({ url: `/videos/${id}${deleteMedia ? '?deleteMedia=true' : ''}`, method: 'DELETE' }),
      invalidatesTags: (_r, _e, { id }) => [{ type: 'Videos', id }, 'Videos', 'Dashboard', 'Channels'],
    }),
    storageAudit: b.query<StorageAuditDto, void>({
      query: () => '/diagnostics/storage-audit',
      providesTags: ['StorageAudit'],
    }),
    duplicatesAudit: b.query<DuplicatesAuditDto, { minScore?: number; channelId?: string; crossChannelOnly?: boolean }>({
      query: (params) => ({ url: '/diagnostics/duplicates', params: params as any }),
    }),
    backfillCaptions: b.mutation<{ queued: number }, number | void>({
      query: (max) => ({ url: `/diagnostics/captions/backfill${typeof max === 'number' ? `?max=${max}` : ''}`, method: 'POST' }),
      invalidatesTags: ['Jobs'],
    }),
    deleteStorageFile: b.mutation<{ deleted: boolean }, string>({
      query: (relativePath) => ({ url: '/diagnostics/storage/delete', method: 'POST', body: { relativePath } }),
      invalidatesTags: ['StorageAudit'],
    }),
    repairFaststart: b.mutation<{ queued: number; skipped: number }, void>({
      query: () => ({ url: '/diagnostics/storage/faststart', method: 'POST' }),
      invalidatesTags: ['StorageAudit', 'Jobs'],
    }),
    forumFeed: b.query<ForumFeedDto, Record<string, string | number | boolean | undefined>>({
      query: (params) => ({ url: '/comments', params: params as any }),
      providesTags: ['Forum'],
    }),
    forumVideos: b.query<{ items: ForumVideoDto[]; page: number; pageSize: number; total: number }, Record<string, string | number | boolean | undefined>>({
      query: (params) => ({ url: '/comments/videos', params: params as any }),
      providesTags: ['Forum'],
    }),
    markVideoThreadsRead: b.mutation<{ marked: number }, string>({
      query: (videoId) => ({ url: `/comments/videos/${videoId}/read`, method: 'POST' }),
      invalidatesTags: ['Forum'],
    }),
    forumThread: b.query<ForumThreadDetailDto, string>({
      query: (id) => `/comments/${id}`,
      providesTags: (_r, _e, id) => [{ type: 'Forum', id }],
    }),
    markThreadRead: b.mutation<{ id: string; isRead: boolean }, string>({
      query: (id) => ({ url: `/comments/${id}/read`, method: 'POST' }),
      invalidatesTags: (_r, _e, id) => [{ type: 'Forum', id }, 'Forum'],
    }),
    markThreadUnread: b.mutation<{ id: string; isRead: boolean }, string>({
      query: (id) => ({ url: `/comments/${id}/unread`, method: 'POST' }),
      invalidatesTags: (_r, _e, id) => [{ type: 'Forum', id }, 'Forum'],
    }),
    hideThread: b.mutation<{ id: string; isHidden: boolean }, string>({
      query: (id) => ({ url: `/comments/${id}/hide`, method: 'POST' }),
      invalidatesTags: (_r, _e, id) => [{ type: 'Forum', id }, 'Forum'],
    }),
    unhideThread: b.mutation<{ id: string; isHidden: boolean }, string>({
      query: (id) => ({ url: `/comments/${id}/unhide`, method: 'POST' }),
      invalidatesTags: (_r, _e, id) => [{ type: 'Forum', id }, 'Forum'],
    }),
    authorActivity: b.query<AuthorActivityDto, Record<string, string | number | undefined>>({
      query: (params) => ({ url: '/comments/by-author', params: params as any }),
      providesTags: ['Forum'],
    }),
    friendAuthors: b.query<CommentFriendDto[], void>({
      query: () => '/comments/friends',
      providesTags: ['Friends'],
    }),
    addFriend: b.mutation<{ id: string; authorName: string }, { authorName: string; authorChannelId?: string | null }>({
      query: (body) => ({ url: '/comments/friends', method: 'POST', body }),
      invalidatesTags: ['Friends', 'Forum'],
    }),
    removeFriend: b.mutation<void, string>({
      query: (id) => ({ url: `/comments/friends/${id}`, method: 'DELETE' }),
      invalidatesTags: ['Friends', 'Forum'],
    }),
    markWatched: b.mutation<PlaybackDto, string>({
      query: (id) => ({ url: `/videos/${id}/mark-watched`, method: 'POST' }),
      // Video list queries are paginated/filterable and provide the general
      // Videos tag. Invalidate it as well as the item/detail tag so every
      // mounted list (including watched/unwatched filters) refreshes.
      invalidatesTags: (_r, _e, id) => [{ type: 'Videos', id }, 'Videos', 'Dashboard'],
    }),
    markUnwatched: b.mutation<PlaybackDto, string>({
      query: (id) => ({ url: `/videos/${id}/mark-unwatched`, method: 'POST' }),
      invalidatesTags: (_r, _e, id) => [{ type: 'Videos', id }, 'Videos', 'Dashboard'],
    }),
    scanAll: b.mutation<{ jobId: string }, void>({
      query: () => ({ url: '/channels/scan-all', method: 'POST' }),
      invalidatesTags: ['Jobs'],
    }),
    backfill: b.mutation<{ queued: number }, { id: string; count: number }>({
      query: ({ id, count }) => ({ url: `/channels/${id}/backfill`, method: 'POST', body: { count } }),
      invalidatesTags: ['Jobs'],
    }),
    jobs: b.query<Paged<JobDto>, Record<string, string | undefined>>({
      query: (params) => ({ url: '/jobs', params }),
      providesTags: ['Jobs'],
    }),
    job: b.query<JobDto, string>({
      query: (id) => `/jobs/${id}`,
      providesTags: (_r, _e, id) => [{ type: 'Jobs', id }],
    }),
    jobLogs: b.query<JobLogDto[], string>({
      query: (id) => `/jobs/${id}/logs`,
    }),
    cancelJob: b.mutation<JobDto, string>({
      query: (id) => ({ url: `/jobs/${id}/cancel`, method: 'POST' }),
      invalidatesTags: ['Jobs'],
    }),
    clearJobs: b.mutation<{ deleted: number }, { status?: string }>({
      query: ({ status } = {}) => ({ url: '/jobs', method: 'DELETE', params: status ? { status } : undefined }),
      invalidatesTags: ['Jobs', 'Dashboard'],
    }),
    retryJob: b.mutation<{ jobId: string }, string>({
      query: (id) => ({ url: `/jobs/${id}/retry`, method: 'POST' }),
      invalidatesTags: ['Jobs'],
    }),
    settings: b.query<Record<string, any>, void>({
      query: () => '/settings',
      providesTags: ['Settings'],
    }),
    updateSettings: b.mutation<void, Record<string, string>>({
      query: (body) => ({ url: '/settings', method: 'PUT', body }),
      invalidatesTags: ['Settings'],
    }),
    health: b.query<{ status: string; time: string }, void>({
      query: () => '/health',
    }),
    playlists: b.query<PlaylistDto[], void>({
      query: () => '/playlists',
      providesTags: ['Playlists'],
    }),
    playlist: b.query<PlaylistDetailDto, { id: string; sort?: string; direction?: string }>({
      query: ({ id, sort = 'uploadDate', direction = 'desc' }) => ({
        url: `/playlists/${id}`,
        params: { sort, direction },
      }),
      providesTags: (_r, _e, { id }) => [{ type: 'Playlists', id }],
    }),
    createPlaylist: b.mutation<PlaylistDto, { name: string; description?: string }>({
      query: (body) => ({ url: '/playlists', method: 'POST', body }),
      invalidatesTags: ['Playlists'],
    }),
    updatePlaylist: b.mutation<PlaylistDto, { id: string; patch: { name?: string; description?: string } }>({
      query: ({ id, patch }) => ({ url: `/playlists/${id}`, method: 'PUT', body: patch }),
      invalidatesTags: (_r, _e, { id }) => [{ type: 'Playlists', id }, 'Playlists'],
    }),
    deletePlaylist: b.mutation<void, string>({
      query: (id) => ({ url: `/playlists/${id}`, method: 'DELETE' }),
      invalidatesTags: ['Playlists'],
    }),
    addPlaylistVideo: b.mutation<{ added: boolean }, { playlistId: string; videoId: string }>({
      query: ({ playlistId, videoId }) => ({ url: `/playlists/${playlistId}/videos`, method: 'POST', body: { videoId } }),
      invalidatesTags: (_r, _e, { playlistId }) => [{ type: 'Playlists', id: playlistId }, 'Playlists'],
    }),
    removePlaylistVideo: b.mutation<void, { playlistId: string; videoId: string }>({
      query: ({ playlistId, videoId }) => ({ url: `/playlists/${playlistId}/videos/${videoId}`, method: 'DELETE' }),
      invalidatesTags: (_r, _e, { playlistId }) => [{ type: 'Playlists', id: playlistId }, 'Playlists'],
    }),
    diagnostics: b.query<DiagnosticsDto, void>({
      query: () => '/diagnostics',
      providesTags: ['Diagnostics'],
    }),
    serviceStatus: b.query<ServiceStatusDto, void>({
      query: () => '/diagnostics/services',
    }),
  }),
});

export const {
  useDashboardQuery, useVideosQuery, useVideoQuery, useCaptionsQuery, useProgressQuery,
  useUpdateProgressMutation, useChannelsQuery, useChannelQuery, useCreateChannelMutation,
  useUpdateChannelMutation, useDeleteChannelMutation, useScanChannelMutation, useScanAllMutation,
  useDownloadVideoMutation, useMarkWatchedMutation, useMarkUnwatchedMutation,
  useBackfillMutation, useJobsQuery, useJobQuery, useJobLogsQuery, useCancelJobMutation,
  useClearJobsMutation,   useVideoCommentsQuery, useRefreshCommentsMutation, useRepairThumbnailMutation,
  useBlockedAuthorsQuery, useBlockCommentAuthorMutation, useUnblockCommentAuthorMutation, useUnblockAuthorByNameMutation,
  useAuthorRanksQuery,
  useDeleteVideoMutation, useStorageAuditQuery, useDeleteStorageFileMutation, useRepairFaststartMutation, useDuplicatesAuditQuery, useBackfillCaptionsMutation,
  useForumFeedQuery, useForumThreadQuery, useMarkThreadReadMutation, useMarkThreadUnreadMutation,
  useForumVideosQuery, useMarkVideoThreadsReadMutation,
  useHideThreadMutation, useUnhideThreadMutation, useAuthorActivityQuery,
  useFriendAuthorsQuery, useAddFriendMutation, useRemoveFriendMutation,
  useVerifyLibraryMutation,
  usePlaylistsQuery, usePlaylistQuery, useCreatePlaylistMutation, useUpdatePlaylistMutation,
  useDeletePlaylistMutation, useAddPlaylistVideoMutation, useRemovePlaylistVideoMutation,
  useRetryJobMutation, useSettingsQuery, useUpdateSettingsMutation, useHealthQuery, useDiagnosticsQuery, useServiceStatusQuery,
} = api;
