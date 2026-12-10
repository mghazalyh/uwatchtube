import React from 'react';
import { useDeleteStorageFileMutation, useDiagnosticsQuery, useHealthQuery, useRepairFaststartMutation, useServiceStatusQuery, useStorageAuditQuery, useVerifyLibraryMutation } from '../../api/api';
import { formatBytes } from '../../api/types';
import { ApiError, Loading } from '../../components/Shell';

export function DiagnosticsPage() {
  const diag = useDiagnosticsQuery();
  const health = useHealthQuery();
  const [verify, verifyState] = useVerifyLibraryMutation();
  if (diag.isLoading) return <Loading />;
  if (diag.error || !diag.data) return <ApiError message="Failed to load diagnostics." onRetry={diag.refetch} />;
  const d = diag.data;
  return (
    <div>
      <h1>Diagnostics</h1>
      <p>Health: {health.data?.status ?? '…'} · Version: {d.version}</p>
      <table>
        <tbody>
          <tr><td>Database</td><td>{d.databaseOk ? 'OK' : 'FAIL'} · {d.databaseInfo}</td></tr>
          <tr><td>Provider</td><td>{d.databaseProvider}{d.databaseServer ? ` · ${d.databaseServer}` : ''}{d.databaseName ? ` / ${d.databaseName}` : ''}</td></tr>
          <tr><td>Media root</td><td>{d.mediaRoot} · {d.mediaRootWritable ? 'writable' : 'NOT writable'}</td></tr>
          <tr><td>Storage</td><td>{d.storageState ?? 'unknown'}{d.storageReason && d.storageReason !== 'available' ? ` · ${d.storageReason}` : ''} · NAS mount {d.nasMountActive ? 'active' : 'missing'} · identity {d.nasIdentityVerified ? 'verified' : 'unverified'}</td></tr>
          <tr><td>Free disk</td><td>{d.freeDiskBytes != null ? formatBytes(d.freeDiskBytes) : 'unknown'}</td></tr>
          <tr><td>Media availability</td><td>{d.videosAvailable ?? 0} available · {d.videosUnavailableDueToStorage ?? 0} awaiting storage · {d.videosWithMediaMissing} missing</td></tr>
          <tr><td>Storage verification</td><td>{d.storageVerified ? 'verified' : 'not verified'}{d.lastStorageVerifiedAt ? ` · ${new Date(d.lastStorageVerifiedAt).toLocaleString()}` : ''} · stream {d.lastSyntheticStreamOk === true ? '206 OK' : d.lastSyntheticStreamOk === false ? 'FAILED' : 'not run'}{d.storageDegradedReason ? ` · DEGRADED: ${d.storageDegradedReason}` : ''}</td></tr>
          {d.storageState && d.storageState !== 'Healthy' ? (
            <tr><td>Storage recovery</td><td>{d.lastMountError ?? 'reconnecting'} · attempts {d.mountAttemptCount ?? 0}{d.nextMountRetryAt ? ` · next ${new Date(d.nextMountRetryAt).toLocaleTimeString()}` : ''} · stray local files {d.strayLocalMediaFiles ?? 0} · paused jobs {d.pausedStorageJobs ?? 0}</td></tr>
          ) : null}
          <tr><td>yt-dlp</td><td>{d.ytDlpFound ? `found · ${d.ytDlpVersion}` : 'MISSING'}</td></tr>
          <tr><td>ffmpeg</td><td>{d.ffmpegFound ? `found · ${(d.ffmpegVersion ?? '').slice(0, 80)}` : 'MISSING'}</td></tr>
          <tr><td>ffprobe</td><td>{d.ffprobeFound ? `found · ${(d.ffprobeVersion ?? '').slice(0, 80)}` : 'MISSING'}</td></tr>
          <tr><td>YouTube API</td><td>{d.youTubeApiConfigured ? 'configured' : 'NOT configured'}</td></tr>
          <tr><td>Media file missing</td><td>{d.videosWithMediaMissing}</td></tr>
          <tr><td>Thumbnail missing</td><td>{d.videosWithThumbnailMissing}</td></tr>
          <tr><td>Thumbnail failed</td><td>{d.videosWithThumbnailFailed}</td></tr>
          <tr><td>Requiring repair</td><td>{d.videosRequiringRepair}</td></tr>
          <tr><td>Scheduler</td><td>{d.schedulerStatus} · last tick {d.lastSchedulerTick ? new Date(d.lastSchedulerTick).toLocaleString() : '—'} · next {d.nextSchedulerTick ? new Date(d.nextSchedulerTick).toLocaleString() : '—'}</td></tr>
          <tr><td>Workers</td><td>{d.workerCounts} general · {d.downloadConcurrency} download · {d.liveRecordingConcurrency} live</td></tr>
          <tr><td>Running</td><td>{d.runningDownloads} downloads · {d.runningLiveRecordings} live recordings</td></tr>
        </tbody>
      </table>
      <h2>Running jobs ({d.runningJobs.length})</h2>
      <div style={{ margin: '10px 0' }}>
        <button disabled={verifyState.isLoading} onClick={() => verify().unwrap().catch(() => {})}>
          Verify / Repair Library
        </button>
      </div>
      <ul>
        {d.runningJobs.map((j) => <li key={j.id}>{j.type} · {Math.round(j.progressPercent)}% · {j.progressText ?? ''}</li>)}
      </ul>
      <ServicesSection />
      <StorageAuditSection />
    </div>
  );
}


function ServicesSection() {
  const q = useServiceStatusQuery();
  if (q.isLoading) return <p>Loading services…</p>;
  if (q.error || !q.data) return <p>Services: unavailable right now.</p>;
  const s = q.data;
  const bad = s.serverCopies !== 1 || s.services.some((x) => !x.loaded) || !s.mediaBrowsable;
  return (
    <>
      <h2>Services {bad ? '⚠ check' : '✓ all good'}</h2>
      <table>
        <tbody>
          {s.services.map((x) => (
            <tr key={x.label}>
              <td>{x.label.replace('com.uwatchtube.', '')}</td>
              <td>{x.loaded ? `${x.state}${x.pid ? ` · pid ${x.pid}` : ''}` : 'NOT LOADED'}</td>
            </tr>
          ))}
          <tr><td>server copies</td><td>{s.serverCopies === 1 ? '1 ✓' : `${s.serverCopies} ⚠ must be 1`}</td></tr>
          <tr><td>public URL</td><td>{s.tunnelUrl ? <a href={s.tunnelUrl} target="_blank" rel="noreferrer">{s.tunnelUrl}</a> : 'none on file'}</td></tr>
          <tr><td>Media</td><td>{s.mediaBrowsable ? 'browsable ✓' : 'DOWN'}</td></tr>
        </tbody>
      </table>
    </>
  );
}

function StorageAuditSection() {
  const [run, setRun] = React.useState(false);
  const audit = useStorageAuditQuery(undefined, { skip: !run });
  const [remove] = useDeleteStorageFileMutation();
  const [repair, repairState] = useRepairFaststartMutation();
  const del = (relativePath: string) => {
    if (!window.confirm(`Delete file from NAS?\n${relativePath}`)) return;
    remove(relativePath).unwrap().catch((e: any) => alert(e?.data?.message ?? 'Delete failed'));
  };
  const fileRow = (f: { relativePath: string; sizeBytes: number; modifiedUtc?: string | null }) => (
    <li key={f.relativePath} style={{ marginBottom: 4, fontSize: 13 }}>
      <code>{f.relativePath}</code> · {formatBytes(f.sizeBytes)}{' '}
      <button aria-label={`Delete file ${f.relativePath}`} onClick={() => del(f.relativePath)}>Delete file</button>
    </li>
  );
  return (
    <div>
      <h2>Storage audit</h2>
      {!run ? (
        <button onClick={() => setRun(true)}>Scan for orphans + multi-file videos</button>
      ) : audit.isLoading ? <Loading /> : audit.error || !audit.data ? (
        <ApiError message="Audit failed." onRetry={audit.refetch} />
      ) : (
        <div>
          <p style={{ fontSize: 13, color: '#aaa' }}>
            {audit.data.truncated ? 'Truncated at 20,000 files — ' : ''}
            {audit.data.orphans.length} orphan file(s), {audit.data.multiFile.length} multi-file video(s), {audit.data.tempLeftovers.length} temp leftover(s).
            Dot-directories (e.g. .emergency-live) and video subtitle files are never flagged.
            <button onClick={() => audit.refetch()} style={{ marginLeft: 8 }}>Re-scan</button>
            <button
              disabled={repairState.isLoading}
              onClick={() => repair().unwrap()
                .then((r: any) => alert(`Queued faststart repair for ${r?.queued ?? 0} file(s).`))
                .catch((e: any) => alert(e?.data?.message ?? 'Repair failed'))}
              style={{ marginLeft: 8 }}
              title="Lossless moov-first remux (no re-encode) so browsers start playback instantly"
            >
              Repair streaming (faststart)
            </button>
          </p>
          <h3>Orphan files (no video references them)</h3>
          {audit.data.orphans.length === 0 ? <p>None.</p> : <ul>{audit.data.orphans.map(fileRow)}</ul>}
          <h3>Videos with extra files (partials, fragments, dupes)</h3>
          {audit.data.multiFile.length === 0 ? <p>None.</p> : (
            <ul>
              {audit.data.multiFile.map((m, i) => (
                <li key={m.videoId ?? i} style={{ marginBottom: 8 }}>
                  <strong>{m.title ?? m.youtubeVideoId ?? m.videoId}</strong>
                  <ul>{m.extraFiles.map(fileRow)}</ul>
                </li>
              ))}
            </ul>
          )}
          <h3>Temp leftovers</h3>
          {audit.data.tempLeftovers.length === 0 ? <p>None.</p> : <ul>{audit.data.tempLeftovers.map(fileRow)}</ul>}
        </div>
      )}
    </div>
  );
}
