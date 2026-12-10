import React, { useEffect, useState } from 'react';
import { useBlockedAuthorsQuery, useSettingsQuery, useUnblockCommentAuthorMutation, useUpdateSettingsMutation } from '../../api/api';
import { ApiError, Loading } from '../../components/Shell';

const FIELDS = [
  'ScanIntervalHours', 'LiveMonitorIntervalMinutes', 'DownloadConcurrency',
  'LiveRecordingConcurrency', 'JobWorkerConcurrency', 'DuplicateThreshold',
  'PossibleDuplicateThreshold', 'MarkWatchedPercentage', 'JobLogRetentionDays',
  'MediaRetentionDays', 'MediaRetentionChannelIds', 'MediaRetentionDryRun', 'InitialBackfillCount',
  'YoutubePoToken', 'WhisperEnabled', 'WhisperPath', 'WhisperModelPath', 'AdSegmentsEnabled',
  'YouTubeSyncEnabled', 'YouTubeCookiesFile', 'YouTubeSyncIntervalSeconds',
  'RecoFeedEnabled', 'RecoMaxAgeDays', 'RecoFeedCacheMinutes', 'RecoFeedMaxItems', 'RecoFeedPages',
  'RecoImportCapPerDay', 'RecoImportDayTimeZone', 'RecoMinimumFreeDiskGb',
];

export function SettingsPage() {
  const { data, error, isLoading, refetch } = useSettingsQuery();
  const [update, state] = useUpdateSettingsMutation();
  const [form, setForm] = useState<Record<string, string>>({});
  const [minMinutes, setMinMinutes] = useState('');

  useEffect(() => {
    if (data) {
      const next: Record<string, string> = {};
      for (const f of FIELDS) {
        const v = (data as any)[f[0].toLowerCase() + f.slice(1)] ?? (data as any)[f];
        next[f] = v != null ? String(v) : '';
      }
      setForm(next);
      const secs = (data as any).minimumVideoDurationSeconds ?? (data as any).MinimumVideoDurationSeconds;
      setMinMinutes(secs != null && secs !== '' ? String(Math.round(Number(secs) / 60)) : '12');
    }
  }, [data]);

  if (isLoading) return <Loading />;
  if (error || !data) return <ApiError message="Failed to load settings." onRetry={refetch} />;

  const save = async (e: React.FormEvent) => {
    e.preventDefault();
    const minutes = Number(minMinutes);
    if (!Number.isFinite(minutes) || minutes < 0 || minutes > 1440) {
      alert('Minimum video duration must be 0–1440 minutes (0 disables the filter).');
      return;
    }
    try {
      await update({ ...form, MinimumVideoDurationSeconds: String(Math.round(minutes * 60)) }).unwrap();
      alert('Settings saved. Library, History and downloads use the new values immediately (no restart).');
    } catch (err: any) {
      alert(err?.data?.message ?? 'Save failed');
    }
  };

  return (
    <div>
      <h1>Settings</h1>
      <BlockedAuthorsSection />
      <form onSubmit={save}>
        <h2>Library</h2>
        <div style={{ marginBottom: 8 }}>
          <label style={{ display: 'block' }}>Minimum video duration
            <span style={{ display: 'flex', gap: 8, alignItems: 'center', marginTop: 4 }}>
              <input aria-label="Minimum video duration" value={minMinutes} onChange={(e) => setMinMinutes(e.target.value)} style={{ width: 80 }} inputMode="numeric" enterKeyHint="done" onKeyDown={(e) => { if (e.key === 'Enter') (e.target as HTMLInputElement).blur(); }} />
              <span>minutes</span>
            </span>
          </label>
          <p style={{ margin: '4px 0 0', fontSize: 13, opacity: 0.8 }}>
            Videos shorter than this are ignored and hidden from Library and History. 0 disables the filter. Live streams are exempt while live.
          </p>
        </div>
        {FIELDS.map((f) => (
          <div key={f} style={{ marginBottom: 8 }}>
            <label style={{ display: 'block' }}>{f}
              <input aria-label={f} value={form[f] ?? ''} onChange={(e) => setForm((m) => ({ ...m, [f]: e.target.value }))} style={{ display: 'block', minWidth: 240 }} />
            </label>
          </div>
        ))}
        <button className="primary" type="submit" disabled={state.isLoading}>Save</button>
      </form>
    </div>
  );
}

function BlockedAuthorsSection() {
  const { data, isLoading } = useBlockedAuthorsQuery();
  const [unblock] = useUnblockCommentAuthorMutation();
  const rows = data ?? [];
  return (
    <section style={{ marginBottom: 16 }}>
      <h2>Blocked comment authors ({rows.length})</h2>
      <p style={{ margin: '4px 0', fontSize: 13, opacity: 0.8 }}>
        Blocked authors are hidden from every comment thread. Use the Block button on any comment to add more.
      </p>
      {isLoading && <p>Loading blocked authors…</p>}
      {!isLoading && rows.length === 0 && <p>No blocked authors.</p>}
      {rows.length > 0 && (
        <ul>
          {rows.map((b) => (
            <li key={b.id} style={{ marginBottom: 6 }}>
              <strong>{b.authorName}</strong>{' '}
              <span style={{ color: '#aaa', fontSize: 12 }}>
                blocked {b.blockedAtUtc ? new Date(b.blockedAtUtc).toLocaleDateString() : ''} · YouTube: {b.youTubeReportStatus}
              </span>{' '}
              <button aria-label={`Unblock ${b.authorName}`} onClick={() => unblock(b.id).unwrap().catch(() => alert('Unblock failed'))}>
                Unblock
              </button>
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
