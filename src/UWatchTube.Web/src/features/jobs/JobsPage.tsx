import React, { useState } from 'react';
import { useCancelJobMutation, useClearJobsMutation, useJobsQuery, useRetryJobMutation } from '../../api/api';
import { formatDate, jobDisplayTitle } from '../../api/types';
import { ApiError, Loading } from '../../components/Shell';
import { liveInputFromJob, LiveCaptureStatus } from '../live/LiveCaptureStatus';
import { LiveNowPanel } from '../live/LiveNowPanel';
import { JobLogsViewer } from './JobLogsViewer';

const TABS = ['', 'Running', 'Queued', 'Failed', 'Succeeded', 'Canceled'];

export function JobsPage() {
  const [status, setStatus] = useState('');
  const { data, error, isLoading, refetch } = useJobsQuery(status ? { status } : {}, { pollingInterval: 3000 });
  // Dedicated fetch for the LIVE NOW panel so it never depends on which jobs
  // currently happen to be on the first table page.
  const liveJobs = useJobsQuery({ type: 'RecordLiveStream', pageSize: '50' }, { pollingInterval: 3000 });
  const [cancelJob] = useCancelJobMutation();
  const [retryJob] = useRetryJobMutation();
  const [clearJobs, clearState] = useClearJobsMutation();
  const [confirmClear, setConfirmClear] = useState(false);
  const [logJob, setLogJob] = useState<string | null>(null);

  if (isLoading) return <Loading />;
  if (error || !data) return <ApiError message="Failed to load jobs." onRetry={refetch} />;

  return (
    <div>
      <h1>Jobs</h1>
      <LiveNowPanel
        rows={(liveJobs.data?.items ?? [])
          .map((j) => ({ ...liveInputFromJob(j), id: j.id, name: j.channelName ?? j.type, liveVideoId: j.videoId ?? undefined, liveVideoTitle: j.videoTitle ?? j.type }))}
      />
      <div className="filters" role="tablist">
        {TABS.map((t) => (
          <button key={t || 'all'} role="tab" aria-selected={status === t} onClick={() => setStatus(t)}>{t || 'All'}</button>
        ))}
        {confirmClear ? (
          <>
            <button
              disabled={clearState.isLoading}
              onClick={() => clearJobs(status ? { status } : {}).unwrap().then((r) => { setConfirmClear(false); alert(`Cleared ${r.deleted} finished jobs`); }).catch((e) => alert(e?.data?.message ?? 'Clear failed'))}
            >
              Confirm clear{status ? ` ${status}` : ' finished'}
            </button>
            <button onClick={() => setConfirmClear(false)}>Cancel</button>
          </>
        ) : (
          <button onClick={() => setConfirmClear(true)}>Clear jobs</button>
        )}
      </div>
      <table>
        <thead><tr><th>Job</th><th>Status</th><th>Progress</th><th>Created</th><th>Attempt</th><th>Error</th><th>Actions</th></tr></thead>
        <tbody>
          {data.items.map((j) => (
            <tr key={j.id}>
              <td>
                <div>{jobDisplayTitle(j)}</div>
                <div style={{ fontSize: 11, color: '#aaa' }}>{j.type} · {j.id.slice(0, 8)} · pri {j.priority}</div>
              </td>
              <td>
                <div>{j.status}</div>
                {j.type === 'RecordLiveStream' && <LiveCaptureStatus input={liveInputFromJob(j)} />}
              </td>
              <td>
                <div>{Math.round(j.progressPercent)}%{j.progressText ? ` · ${j.progressText}` : ''}</div>
                <div className="progress-bar"><div className="progress-fill" style={{ width: `${Math.min(100, j.progressPercent)}%` }} /></div>
              </td>
              <td style={{ fontSize: 12 }}>{formatDate(j.createdAtUtc)}<br />start: {formatDate(j.startedAtUtc)}</td>
              <td>{j.attemptCount}/{j.maxAttempts}</td>
              <td style={{ fontSize: 12, maxWidth: 220, overflow: 'hidden', textOverflow: 'ellipsis' }}>{j.lastError ?? ''}</td>
              <td>
                <div style={{ display: 'flex', gap: 6 }}>
                  <button onClick={() => setLogJob(j.id)}>Logs</button>
                  {(j.status === 'Running' || j.status === 'Queued' || j.status === 'RetryWaiting') && (
                    <button onClick={() => cancelJob(j.id).unwrap().catch((e) => alert(e?.data?.message ?? 'Cancel failed'))}>Cancel</button>
                  )}
                  {(j.status === 'Failed' || j.status === 'Canceled' || j.status === 'Interrupted') && (
                    <button onClick={() => retryJob(j.id).unwrap().catch((e) => alert(e?.data?.message ?? 'Retry failed'))}>Retry</button>
                  )}
                </div>
              </td>
            </tr>
          ))}
        </tbody>
      </table>
      {logJob && (() => {
        const job = data.items.find((j) => j.id === logJob);
        const active = job != null && ['Running', 'Queued', 'RetryWaiting'].includes(job.status);
        return <JobLogsViewer jobId={logJob} jobActive={active} onClose={() => setLogJob(null)} />;
      })()}
    </div>
  );
}
