import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import {
  useBackfillMutation, useChannelsQuery, useCreateChannelMutation,
  useDeleteChannelMutation, useScanAllMutation, useScanChannelMutation, useUpdateChannelMutation,
} from '../../api/api';
import { formatDate } from '../../api/types';
import { ApiError, Loading } from '../../components/Shell';
import { isLiveActive, LiveCaptureStatus } from '../live/LiveCaptureStatus';
import type { ChannelDto } from '../../api/types';

export function ChannelsPage() {
  const channels = useChannelsQuery();
  const anyLive = (channels.data ?? []).some((c) => isLiveActive(c));
  // Fast refresh while anything is live/recording; slower lap otherwise. RTK
  // Query stops polling automatically when this page unmounts.
  useChannelsQuery(undefined, { pollingInterval: anyLive ? 3000 : 15000 });

  const [createChannel, createState] = useCreateChannelMutation();
  const [updateChannel] = useUpdateChannelMutation();
  const [deleteChannel] = useDeleteChannelMutation();
  const [scanChannel] = useScanChannelMutation();
  const [scanAll] = useScanAllMutation();
  const [backfill] = useBackfillMutation();
  const [input, setInput] = useState('');
  const [downloadLatest, setDownloadLatest] = useState(false);
  const [confirmDelete, setConfirmDelete] = useState<string | null>(null);
  const [backfillCount, setBackfillCount] = useState<Record<string, number>>({});

  const data = channels.data;
  if (channels.isLoading) return <Loading />;
  if (channels.error || !data) return <ApiError message="Failed to load channels." onRetry={channels.refetch} />;

  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!input.trim()) return;
    try {
      await createChannel({ input: input.trim(), downloadLatestNow: downloadLatest }).unwrap();
      setInput('');
      setDownloadLatest(false);
    } catch (err: any) {
      alert(err?.data?.message ?? err?.message ?? 'Failed to add channel');
    }
  };

  return (
    <div>
      <h1>Channels</h1>
      <form onSubmit={submit} style={{ display: 'flex', gap: 8, flexWrap: 'wrap', marginBottom: 12 }}>
        <input aria-label="Channel input" placeholder="Channel ID, @handle, or URL" value={input} enterKeyHint="go" onChange={(e) => setInput(e.target.value)} style={{ minWidth: 280 }} />
        <label><input type="checkbox" checked={downloadLatest} onChange={(e) => setDownloadLatest(e.target.checked)} /> Download latest video now</label>
        <button className="primary" type="submit" disabled={createState.isLoading}>Add</button>
        <button type="button" onClick={() => scanAll().unwrap().catch((e) => alert(e?.data?.message ?? 'Scan failed'))}>Scan all now</button>
      </form>
      <table>
        <thead><tr><th>Channel</th><th>Live status</th><th>Last scan</th><th>Stats</th><th>Actions</th></tr></thead>
        <tbody>
          {data.map((c) => <ChannelRow key={c.id} channel={c} {...{ updateChannel, deleteChannel, scanChannel, backfill, confirmDelete, setConfirmDelete, backfillCount, setBackfillCount }} />)}
        </tbody>
      </table>
    </div>
  );
}

function ChannelRow({
  channel: c,
  updateChannel, deleteChannel, scanChannel, backfill,
  confirmDelete, setConfirmDelete, backfillCount, setBackfillCount,
}: {
  channel: ChannelDto;
  updateChannel: ReturnType<typeof useUpdateChannelMutation>[0];
  deleteChannel: ReturnType<typeof useDeleteChannelMutation>[0];
  scanChannel: ReturnType<typeof useScanChannelMutation>[0];
  backfill: ReturnType<typeof useBackfillMutation>[0];
  confirmDelete: string | null;
  setConfirmDelete: (id: string | null) => void;
  backfillCount: Record<string, number>;
  setBackfillCount: React.Dispatch<React.SetStateAction<Record<string, number>>>;
}) {
  const liveActive = isLiveActive(c);
  return (
    <tr key={c.id}>
      <td>
        <div style={{ display: 'flex', gap: 8, alignItems: 'center' }}>
          {c.thumbnailUrl && <img src={c.thumbnailUrl} alt="" width={40} height={40} style={{ borderRadius: '50%' }} />}
          <div>
            <div><strong>{c.name}</strong></div>
            <div style={{ fontSize: 12, color: '#aaa' }}>{c.handle ?? ''} · {c.youTubeChannelId}</div>
            {c.lastError && !liveActive && <div style={{ color: '#ff8888', fontSize: 12 }}>Error: {c.lastError}</div>}
          </div>
        </div>
      </td>
      <td className="live-status-cell">
        <div style={{ fontSize: 13 }}>{c.isEnabled ? 'Enabled' : 'Disabled'} · {c.monitorUploads ? 'uploads on' : 'uploads off'} · {c.monitorLive ? 'live on' : 'live off'}</div>
        {liveActive && (
          <>
            <LiveCaptureStatus input={c} />
            {c.liveVideoTitle && c.liveVideoId && (
              <Link to={`/videos/${c.liveVideoId}`} style={{ fontSize: 13 }}>▶ {c.liveVideoTitle}</Link>
            )}
          </>
        )}
      </td>
      <td style={{ fontSize: 13 }}>{formatDate(c.lastScanAtUtc)}<br />ok: {formatDate(c.lastSuccessfulScanAtUtc)}</td>
      <td style={{ fontSize: 13 }}>{c.downloadedCount} dl · {c.duplicateCount} dup · {c.unwatchedCount} unwatched</td>
      <td>
        <div style={{ display: 'flex', gap: 6, flexWrap: 'wrap' }}>
          <button onClick={() => scanChannel(c.id).unwrap().catch((e) => alert(e?.data?.message ?? 'Scan failed'))}>Scan now</button>
          <button onClick={() => updateChannel({ id: c.id, patch: { isEnabled: !c.isEnabled } as any }).unwrap()}>{c.isEnabled ? 'Disable' : 'Enable'}</button>
          <button onClick={() => updateChannel({ id: c.id, patch: { monitorUploads: !c.monitorUploads } as any }).unwrap()}>Uploads {c.monitorUploads ? 'off' : 'on'}</button>
          <button onClick={() => updateChannel({ id: c.id, patch: { monitorLive: !c.monitorLive } as any }).unwrap()}>Live {c.monitorLive ? 'off' : 'on'}</button>
          <span>
            <input aria-label={`Backfill count for ${c.name}`} type="number" min={1} max={50} value={backfillCount[c.id] ?? 5} enterKeyHint="done" onKeyDown={(e) => { if (e.key === 'Enter') (e.target as HTMLInputElement).blur(); }} onChange={(e) => setBackfillCount((m) => ({ ...m, [c.id]: Number(e.target.value) }))} style={{ width: 60 }} />
            <button onClick={() => backfill({ id: c.id, count: backfillCount[c.id] ?? 5 }).unwrap().then((r) => alert(`Queued ${r.queued}`)).catch((e) => alert(e?.data?.message ?? 'Backfill failed'))}>Backfill</button>
          </span>
          {confirmDelete === c.id ? (
            <>
              <button onClick={() => deleteChannel({ id: c.id }).unwrap().then(() => setConfirmDelete(null))}>Confirm unsubscribe (videos kept)</button>
              <button onClick={() => setConfirmDelete(null)}>Cancel</button>
            </>
          ) : (
            <button onClick={() => setConfirmDelete(c.id)}>Unsubscribe</button>
          )}
        </div>
      </td>
    </tr>
  );
}