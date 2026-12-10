import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import { useBackfillCaptionsMutation, useChannelsQuery, useDuplicatesAuditQuery } from '../../api/api';
import { formatDate } from '../../api/types';
import { ApiError, Loading } from '../../components/Shell';
import type { DuplicatePairDto } from '../../api/types';

function formatDuration(s?: number | null): string {
  if (s === undefined || s === null) return '';
  const m = Math.floor(s / 60);
  const h = Math.floor(m / 60);
  return h > 0 ? `${h}h${m % 60}m` : `${m}m${Math.floor(s % 60)}s`;
}

/**
 * Self-service duplicate-content audit: pairwise caption comparison across
 * the whole library (cross-channel included). Read-only — run it yourself.
 */
export function DuplicatesPage() {
  const [run, setRun] = useState(false);
  const [preset, setPreset] = useState<'duplicates' | 'possible'>('possible');
  const [crossOnly, setCrossOnly] = useState(false);
  const [channelId, setChannelId] = useState('');
  const [backfilled, setBackfilled] = useState<number | null>(null);
  const channels = useChannelsQuery();
  const [backfill, backfillState] = useBackfillCaptionsMutation();
  const audit = useDuplicatesAuditQuery(
    {
      channelId: channelId || undefined,
      crossChannelOnly: crossOnly,
    },
    { skip: !run },
  );
  const d = audit.data;
  const shown = (d?.pairs ?? []).filter((p) =>
    preset === 'possible' ? true : (p.state ? p.state === 'Duplicate' : p.score >= (d?.duplicateThreshold ?? 1)));

  return (
    <div>
      <h1>Duplicates</h1>
      <p style={{ fontSize: 13, color: '#aaa', maxWidth: 640 }}>
        Compares the spoken content of every captioned video against every other
        (transcript fingerprints). Catches the same content re-uploaded on another
        channel — which the automatic checker never looks at.
      </p>
      <div className="filters">
        <select aria-label="Sensitivity" value={preset} onChange={(e) => setPreset(e.target.value as any)}>
          <option value="possible">Possible + duplicates</option>
          <option value="duplicates">Duplicates only</option>
        </select>
        <select aria-label="Channel filter" value={channelId} onChange={(e) => { setChannelId(e.target.value); setRun(false); }}>
          <option value="">All channels</option>
          {(channels.data ?? []).map((c) => <option key={c.id} value={c.id}>{c.name}</option>)}
        </select>
        <label style={{ display: 'inline-flex', gap: 4, alignItems: 'center', fontSize: 13 }}>
          <input type="checkbox" aria-label="Cross-channel only" checked={crossOnly} onChange={(e) => { setCrossOnly(e.target.checked); setRun(false); }} />
          Cross-channel only
        </label>
        <button onClick={() => { if (run) audit.refetch(); else setRun(true); }}>
          {audit.isFetching ? 'Checking…' : 'Run check'}
        </button>
        <button
          onClick={() => backfill(50).unwrap().then((r) => setBackfilled(r.queued)).catch(() => setBackfilled(-1))}
          disabled={backfillState.isLoading}
          title="Fetch captions for downloaded videos that have none (any language; live leftovers exempt)"
        >
          {backfillState.isLoading ? 'Queueing…' : 'Backfill missing captions'}
        </button>
      </div>
      {backfilled !== null && (
        <p style={{ fontSize: 13, color: '#aaa' }}>
          {backfilled >= 0 ? `${backfilled} video(s) queued for caption fetch. Watch Jobs, then re-run the check.` : 'Backfill failed.'}
        </p>
      )}
      {run && audit.isLoading && <Loading label="Comparing transcripts…" />}
      {run && audit.error && (
        <ApiError message="Duplicate check failed." onRetry={audit.refetch} />
      )}
      {run && d && !audit.isLoading && (
        <>
          <p style={{ fontSize: 13, color: '#aaa' }}>
            {d.scannedVideos} of {d.totalVideos} videos fingerprinted · {d.comparedPairs.toLocaleString()} pairs compared ·{' '}
            {shown.length} shown (threshold {Math.round((preset === 'possible' ? d.minScore : d.duplicateThreshold) * 100)}%)
            {d.truncated ? ' (truncated)' : ''}
          </p>
          {shown.length === 0 && (
            <p>No pairs above threshold — nothing in the library sounds alike.</p>
          )}
          <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
            {shown.map((p, i) => (
              <PairRow key={`${p.a.videoId}-${p.b.videoId}-${i}`} pair={p} dupAt={d.duplicateThreshold} />
            ))}
          </div>
        </>
      )}
    </div>
  );
}

function PairRow({ pair, dupAt }: { pair: DuplicatePairDto; dupAt: number }) {
  const pct = Math.round(pair.score * 100);
  const dup = pair.score >= dupAt;
  return (
    <article className="comment-thread">
      <div style={{ display: 'flex', gap: 8, alignItems: 'center', marginBottom: 4 }}>
        <span
          aria-label={dup ? 'Duplicate' : 'Possible duplicate'}
          style={{
            display: 'inline-block', padding: '1px 8px', borderRadius: 10, fontSize: 12,
            fontWeight: 700, background: dup ? '#7a1f1f' : '#5a4a00', color: '#fff',
          }}
        >
          {pct}% {dup ? 'duplicate' : 'possible'}
        </span>
        {!pair.sameChannel && (
          <span style={{ fontSize: 12, color: '#7fb3ff' }}>cross-channel</span>
        )}
      </div>
      {[pair.a, pair.b].map((s) => (
        <div key={s.videoId} style={{ marginBottom: 4 }}>
          <Link to={`/videos/${s.videoId}`} style={{ fontWeight: 700 }}>{s.title}</Link>
          <div className="comment-meta">
            {s.channelName} · {formatDuration(s.durationSeconds)}
            {s.publishedAtUtc ? ` · ${formatDate(s.publishedAtUtc)}` : ''}
          </div>
        </div>
      ))}
    </article>
  );
}
