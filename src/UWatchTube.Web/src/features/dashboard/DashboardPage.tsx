import React from 'react';
import { Link } from 'react-router-dom';
import { useChannelsQuery, useDashboardQuery } from '../../api/api';
import { formatBytes } from '../../api/types';
import { ApiError, Loading } from '../../components/Shell';
import { isLiveActive } from '../live/LiveCaptureStatus';
import { LiveNowPanel } from '../live/LiveNowPanel';

export function DashboardPage() {
  const { data, error, isLoading, refetch } = useDashboardQuery();
  const channels = useChannelsQuery();
  const anyLive = (channels.data ?? []).some((c) => isLiveActive(c));
  useChannelsQuery(undefined, { pollingInterval: anyLive ? 3000 : 15000 });
  useDashboardQuery(undefined, { pollingInterval: anyLive ? 3000 : 15000 });

  if (isLoading) return <Loading />;
  if (error || !data) return <ApiError message="Failed to load dashboard." onRetry={refetch} />;

  const liveRows = (channels.data ?? [])
    .filter((c) => isLiveActive(c))
    .sort((a, b) => (b.isCurrentlyLive ? 1 : 0) - (a.isCurrentlyLive ? 1 : 0));

  return (
    <div>
      <h1>Dashboard</h1>
      <LiveNowPanel rows={channels.data ?? []} />
      <div className="grid">
        <div className="card"><div className="card-body"><h3>Channels</h3><p>{data.enabledChannels} / {data.totalChannels} enabled</p><Link to="/channels">Manage</Link></div></div>
        <div className="card"><div className="card-body"><h3>Videos</h3><p>{data.downloadedVideos} downloaded / {data.totalVideos} total</p><Link to="/library">Library</Link></div></div>
        <div className="card"><div className="card-body"><h3>Unwatched</h3><p>{data.unwatchedVideos} unwatched · {data.watchedVideos} watched</p></div></div>
        <div className="card"><div className="card-body"><h3>Duplicates</h3><p>{data.duplicates} duplicates · {data.possibleDuplicates} possible</p></div></div>
        <div className="card"><div className="card-body"><h3>Jobs</h3><p>{data.activeDownloads} downloads · {data.activeLiveRecordings} live · {data.failedJobs} failed</p><Link to="/jobs">Jobs</Link></div></div>
        <div className="card"><div className="card-body"><h3>Storage</h3><p>{formatBytes(data.mediaStorageBytes)}{data.freeDiskBytes != null ? ` · ${formatBytes(data.freeDiskBytes)} free` : ''}</p><p>Last scan: {data.lastGlobalScan ? new Date(data.lastGlobalScan).toLocaleString() : 'never'}</p><p>Next scan: {data.nextGlobalScan ? new Date(data.nextGlobalScan).toLocaleString() : '—'}</p></div></div>
      </div>
    </div>
  );
}