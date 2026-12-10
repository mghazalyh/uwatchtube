import React from 'react';
import { Link, NavLink, Outlet } from 'react-router-dom';
import { useChannelsQuery } from '../api/api';
import { deriveLiveState, isLiveActive } from '../features/live/LiveCaptureStatus';

export function Shell() {
  const channels = useChannelsQuery();
  const anyLive = (channels.data ?? []).some((c) => isLiveActive(c));
  // Global keep-alive: while anything is live, keep the header truthful
  // everywhere the user goes. Slows down once nothing is live.
  useChannelsQuery(undefined, { pollingInterval: anyLive ? 3000 : 15000 });

  const rows = (channels.data ?? [])
    .filter((c) => isLiveActive(c))
    .map((c) => ({ c, st: deriveLiveState(c) }));
  const recording = rows.filter((r) => r.st.recording).length;
  const liveBusy = rows.filter((r) => !!r.c.isCurrentlyLive);
  const failing = liveBusy.filter((r) => !r.st.recording).length;

  let banner: React.ReactNode = null;
  if (recording > 0) {
    banner = (
      <Link className={`live-banner live-banner-live`} to="/channels" role="status" aria-live="polite">
        <span className="live-status-dot" aria-hidden="true" />● {recording} LIVE RECORDING
      </Link>
    );
  } else if (failing > 0) {
    banner = (
      <Link className="live-banner live-banner-warn" to="/channels" role="status" aria-live="polite">
        <span className="live-status-dot" aria-hidden="true" />⚠ {failing} LIVE NOT RECORDING
      </Link>
    );
  }

  return (
    <div>
      {banner}
      <nav className="nav" aria-label="Main">
        <strong style={{ color: '#fff', marginRight: 8 }}>uWatchTube</strong>
        <NavLink to="/library">Library</NavLink>
        <NavLink to="/history">History</NavLink>
        <NavLink to="/forum">Forum</NavLink>
        <NavLink to="/dashboard">Dashboard</NavLink>
        <NavLink to="/playlists">Playlists</NavLink>
        <NavLink to="/channels">Channels</NavLink>
        <NavLink to="/jobs">Jobs</NavLink>
        <NavLink to="/settings">Settings</NavLink>
        <NavLink to="/diagnostics">Diagnostics</NavLink>
        <NavLink to="/duplicates">Duplicates</NavLink>
        <NavLink to="/install">iOS App</NavLink>
        <NavLink to="/opencode">Opencode</NavLink>
        <Link
          to="/install"
          aria-label="Install the iPhone app"
          style={{
            marginLeft: 'auto', background: '#c00', color: '#fff', fontWeight: 800,
            textDecoration: 'none', whiteSpace: 'nowrap',
          }}
        >
          📲 Get iPhone App
        </Link>
      </nav>
      <div className="container">
        <Outlet />
      </div>
    </div>
  );
}

export function Loading({ label = 'Loading…' }: { label?: string }) {
  return <div role="status" aria-live="polite">{label}</div>;
}

export function ApiError({ message, onRetry }: { message: string; onRetry?: () => void }) {
  return (
    <div className="error" role="alert">
      <div>{message}</div>
      {onRetry && <button onClick={onRetry} style={{ marginTop: 8 }}>Retry</button>}
    </div>
  );
}