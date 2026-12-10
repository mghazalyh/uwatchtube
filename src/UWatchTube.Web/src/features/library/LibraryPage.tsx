import React, { useState } from 'react';
import { useChannelsQuery, useVideosQuery } from '../../api/api';
import { VideoCard } from '../../components/VideoCard';
import { ApiError, Loading } from '../../components/Shell';
import { isLiveActive } from '../live/LiveCaptureStatus';
import { LiveNowPanel } from '../live/LiveNowPanel';

export function LibraryPage() {
  const [page, setPage] = useState(1);
  const [search, setSearch] = useState('');
  const [channelId, setChannelId] = useState('');
  const [duplicateState, setDuplicateState] = useState('');
  const [videoType, setVideoType] = useState('');
  const [hasCaptions, setHasCaptions] = useState('');
  const channels = useChannelsQuery();
  // Library is the active/unwatched view: watched videos live in History.
  // includeDuplicates preserves the "All (incl. duplicates)" option while an
  // explicit duplicate-state selection still filters server-side.
  const params: Record<string, string | number | boolean | undefined> = {
    page, pageSize: 30,
    search: search || undefined,
    channelId: channelId || undefined,
    watched: 'false',
    includeDuplicates: duplicateState === '' ? true : undefined,
    duplicateState: duplicateState || undefined,
    videoType: videoType || undefined,
    hasCaptions: hasCaptions === '' ? undefined : hasCaptions === 'yes',
    sort: 'publishedAt', direction: 'desc',
  };
  const videos = useVideosQuery(params);
  // While any video is live/recording, keep bytes + heartbeat fresh so cards
  // and the LIVE NOW panel update without a manual refresh. Stops on unmount.
  const anyLive = (videos.data?.items ?? []).some((v) => isLiveActive(v))
    || (channels.data ?? []).some((c) => isLiveActive(c));
  useVideosQuery(params, { pollingInterval: anyLive ? 3000 : 15000 });
  useChannelsQuery(undefined, { pollingInterval: anyLive ? 3000 : 15000 });

  return (
    <div>
      <h1>Library</h1>
      <LiveNowPanel rows={channels.data ?? []} />
      <div className="filters">
        <input aria-label="Search" placeholder="Search title/description" value={search} enterKeyHint="search" onKeyDown={(e) => { if (e.key === 'Enter') (e.target as HTMLInputElement).blur(); }} onChange={(e) => { setSearch(e.target.value); setPage(1); }} />
        <select aria-label="Channel filter" value={channelId} onChange={(e) => { setChannelId(e.target.value); setPage(1); }}>
          <option value="">All channels</option>
          {(channels.data ?? []).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select>
        <select aria-label="Duplicate filter" value={duplicateState} onChange={(e) => { setDuplicateState(e.target.value); setPage(1); }}>
          <option value="">All (incl. duplicates)</option>
          <option value="Unique">Unique</option>
          <option value="PossibleDuplicate">Possible duplicates</option>
          <option value="Duplicate">Duplicates</option>
        </select>
        <select aria-label="Video type" value={videoType} onChange={(e) => { setVideoType(e.target.value); setPage(1); }}>
          <option value="">All types</option>
          <option value="Normal">Regular</option>
          <option value="Live">Live</option>
          <option value="Premiere">Premiere</option>
        </select>
        <select aria-label="Captions" value={hasCaptions} onChange={(e) => { setHasCaptions(e.target.value); setPage(1); }}>
          <option value="">CC any</option>
          <option value="yes">With captions</option>
          <option value="no">Without captions</option>
        </select>
      </div>
      {videos.isLoading && <Loading label="Loading videos…" />}
      {(videos.error || !videos.data) && !videos.isLoading && <ApiError message="Failed to load videos." onRetry={videos.refetch} />}
      {videos.data && videos.data.items.length === 0 && <p>No videos found.</p>}
      <div className="grid">
        {(videos.data?.items ?? []).map((v) => <VideoCard key={v.id} video={v} />)}
      </div>
      {videos.data && (
        <div style={{ marginTop: 12, display: 'flex', gap: 8, alignItems: 'center' }}>
          <button disabled={page <= 1} onClick={() => setPage((p) => p - 1)}>Prev</button>
          <span>Page {videos.data.page} · {videos.data.total} total</span>
          <button disabled={videos.data.items.length < videos.data.pageSize} onClick={() => setPage((p) => p + 1)}>Next</button>
        </div>
      )}
    </div>
  );
}
