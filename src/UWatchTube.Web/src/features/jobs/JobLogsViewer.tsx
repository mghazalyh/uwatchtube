import React, { useMemo, useState } from 'react';
import { useJobLogsQuery } from '../../api/api';
import { formatDate } from '../../api/types';
import { Loading } from '../../components/Shell';

interface Props {
  jobId: string;
  jobActive: boolean;
  onClose: () => void;
}

const LEVELS = ['All', 'Information', 'Warning', 'Error'] as const;

function levelColor(level: string): string {
  const l = (level || '').toLowerCase();
  if (l.includes('error') || l.includes('fail') || l.includes('critical')) return '#ff7b7b';
  if (l.includes('warn')) return '#ffd166';
  return '#9ec49e';
}

/**
 * Structured job-log viewer: level filter, text search, newest-first toggle,
 * and live polling while the job is still active.
 */
export function JobLogsViewer({ jobId, jobActive, onClose }: Props) {
  const [level, setLevel] = useState<(typeof LEVELS)[number]>('All');
  const [search, setSearch] = useState('');
  const [newestFirst, setNewestFirst] = useState(false);
  const logs = useJobLogsQuery(jobId, { pollingInterval: jobActive ? 3000 : 0 });

  const rows = useMemo(() => {
    let list = logs.data ?? [];
    if (level !== 'All') list = list.filter((l) => (l.level || '').toLowerCase() === level.toLowerCase());
    const q = search.trim().toLowerCase();
    if (q) list = list.filter((l) => `${l.message ?? ''} ${l.level ?? ''}`.toLowerCase().includes(q));
    const sorted = [...list].sort((a, b) => Date.parse(a.timestampUtc) - Date.parse(b.timestampUtc));
    return newestFirst ? sorted.reverse() : sorted;
  }, [logs.data, level, search, newestFirst]);

  const counts = useMemo(() => {
    const all = logs.data ?? [];
    return {
      total: all.length,
      errors: all.filter((l) => /error|fail|critical/i.test(l.level || '')).length,
      warnings: all.filter((l) => /warn/i.test(l.level || '')).length,
    };
  }, [logs.data]);

  return (
    <div style={{ marginTop: 12 }}>
      <h3>
        Logs for {jobId.slice(0, 8)} ({counts.total} entries
        {counts.errors > 0 && ` · ${counts.errors} errors`}
        {counts.warnings > 0 && ` · ${counts.warnings} warnings`})
        <button onClick={onClose} style={{ marginLeft: 8 }}>Close</button>
      </h3>
      <div className="filters">
        <select aria-label="Log level filter" value={level} onChange={(e) => setLevel(e.target.value as typeof level)}>
          {LEVELS.map((l) => <option key={l} value={l}>{l === 'All' ? 'All levels' : l}</option>)}
        </select>
        <input aria-label="Search logs" placeholder="Search messages…" value={search} enterKeyHint="search" onKeyDown={(e) => { if (e.key === 'Enter') (e.target as HTMLInputElement).blur(); }} onChange={(e) => setSearch(e.target.value)} />
        <label style={{ display: 'flex', gap: 4, alignItems: 'center', fontSize: 13 }}>
          <input type="checkbox" checked={newestFirst} onChange={(e) => setNewestFirst(e.target.checked)} />
          Newest first
        </label>
        {jobActive && <span style={{ fontSize: 12, color: '#aaa' }}>live · refreshing</span>}
      </div>
      {logs.isLoading ? <Loading /> : rows.length === 0 ? (
        <p>{(logs.data ?? []).length === 0 ? 'No logs' : 'No logs match the current filters.'}</p>
      ) : (
        <pre
          aria-label="Job log entries"
          style={{ background: '#111', padding: 10, borderRadius: 6, maxHeight: 400, overflow: 'auto', fontSize: 12 }}
        >
          {rows.map((l) => (
            <div key={l.id}>
              <span style={{ color: '#888' }}>[{formatDate(l.timestampUtc)}]</span>{' '}
              <span style={{ color: levelColor(l.level), fontWeight: 700 }}>{l.level}</span>{' '}
              <span>{l.message}</span>
            </div>
          ))}
        </pre>
      )}
    </div>
  );
}
