import React from 'react';
import { Link } from 'react-router-dom';
import { isLiveActive, LiveCaptureStatus } from './LiveCaptureStatus';
import type { LiveInput } from './LiveCaptureStatus';

/**
 * "LIVE NOW" panel used on Dashboard and Library. Sources from the shared
 * channels projection (the endpoint guaranteed to expose the full live block),
 * so every screen renders the same rows via the same LiveCaptureStatus truth.
 */
export function LiveNowPanel({ rows }: { rows: LiveInput[] }) {
  const liveRows = rows
    .filter((c) => isLiveActive(c))
    .sort((a, b) => (b.isCurrentlyLive ? 1 : 0) - (a.isCurrentlyLive ? 1 : 0));
  if (liveRows.length === 0) return null;
  type Row = LiveInput & { name?: string; liveVideoId?: string | null; liveVideoTitle?: string | null; id?: string };
  return (
    <div className="card live-now-panel" style={{ marginBottom: 16 }}>
      <div className="card-body">
        <h2 style={{ margin: '0 0 10px' }}>LIVE NOW</h2>
        {(liveRows as Row[]).map((c) => (
          <div key={c.id ?? String(c.liveVideoId)} className="live-now-row" style={{ display: 'flex', gap: 12, alignItems: 'center', justifyContent: 'space-between', flexWrap: 'wrap', padding: '8px 0', borderBottom: '1px solid #3d3d3d' }}>
            <div>
              <div><strong>{c.name ?? ''}</strong></div>
              {c.liveVideoTitle && c.liveVideoId && (
                <Link to={`/videos/${c.liveVideoId}`} style={{ fontSize: 13 }}>▶ {c.liveVideoTitle}</Link>
              )}
            </div>
            <LiveCaptureStatus input={c} />
          </div>
        ))}
      </div>
    </div>
  );
}