import React, { useEffect, useRef, useState } from 'react';

interface TranscriptLine {
  seq: number;
  kind: string;
  text: string;
  at: string;
  done?: boolean;
}

interface SessionSummary {
  id: string;
  title: string;
  model?: string | null;
  agent?: string | null;
  variant?: string | null;
  createdAtUtc: string;
  status: string;
  runStartedAtUtc?: string | null;
  opencodeSessionId?: string | null;
  lineCount: number;
}

interface ModelInfo {
  id: string;
  provider: string;
  name: string;
}

const TOKEN_KEY = 'uwt-opencode-token';

function headers(token: string): HeadersInit {
  return { 'Content-Type': 'application/json', 'X-Opencode-Token': token };
}

/** In-app opencode shell: sessions, model/agent/variant pickers, streaming transcript. */
export function OpencodePage() {
  const [enabled, setEnabled] = useState<boolean | null>(null);
  const [token, setToken] = useState(() => sessionStorage.getItem(TOKEN_KEY) ?? '');
  const [authed, setAuthed] = useState(false);
  const [models, setModels] = useState<ModelInfo[]>([]);
  const [agents, setAgents] = useState<string[]>([]);
  const [sessions, setSessions] = useState<SessionSummary[]>([]);
  const [activeId, setActiveId] = useState<string | null>(null);
  const [activeRunStarted, setActiveRunStarted] = useState<string | null>(null);
  const [lines, setLines] = useState<TranscriptLine[]>([]);
  const [status, setStatus] = useState('idle');
  const [input, setInput] = useState('');
  const [newTitle, setNewTitle] = useState('');
  const [newModel, setNewModel] = useState('');
  const [newAgent, setNewAgent] = useState('build');
  const [newVariant, setNewVariant] = useState('');
  const [available, setAvailable] = useState<{ opencodeSessionId: string; title: string; updatedMs: number }[]>([]);
  const [attachId, setAttachId] = useState('');
  const [attachFork, setAttachFork] = useState(true);
  const [error, setError] = useState('');
  const [now, setNow] = useState(() => Date.now());
  const bottomRef = useRef<HTMLDivElement>(null);
  const esRef = useRef<EventSource | null>(null);

  useEffect(() => {
    fetch('/api/v1/opencode/status')
      .then((r) => (r.ok ? r.json() : { enabled: false }))
      .then((j) => setEnabled(!!j.enabled))
      .catch(() => setEnabled(false));
  }, []);

  useEffect(() => {
    bottomRef.current?.scrollIntoView({ behavior: 'smooth', block: 'end' });
  }, [lines]);

  useEffect(() => () => esRef.current?.close(), []);

  // Tick while any session runs so the elapsed timer stays live.
  useEffect(() => {
    if (!sessions.some((s) => s.status === 'running') && status !== 'running') return;
    const t = setInterval(() => setNow(Date.now()), 1000);
    return () => clearInterval(t);
  }, [sessions, status]);

  const api = async (path: string, init?: RequestInit) => {
    const r = await fetch(`/api/v1/opencode${path}`, {
      ...init,
      headers: { ...headers(token), ...(init?.headers ?? {}) },
    });
    if (r.status === 401) {
      setAuthed(false);
      throw new Error('Bad token.');
    }
    if (!r.ok) {
      const j = await r.json().catch(() => ({}));
      throw new Error((j as { message?: string }).message ?? `Request failed (${r.status}).`);
    }
    return r.json();
  };

  const connect = async () => {
    setError('');
    try {
      const [m, a, s, av] = await Promise.all([
        api('/models'),
        api('/agents'),
        api('/sessions'),
        api('/sessions/available').catch(() => []),
      ]);
      setModels(m as ModelInfo[]);
      setAgents(a as string[]);
      setSessions(s as SessionSummary[]);
      setAvailable(av as { opencodeSessionId: string; title: string; updatedMs: number }[]);
      if ((m as ModelInfo[]).length > 0 && !newModel) setNewModel((m as ModelInfo[])[0].id);
      sessionStorage.setItem(TOKEN_KEY, token);
      setAuthed(true);
    } catch (e: any) {
      setError(e.message);
    }
  };

  const refreshSessions = async () => {
    try {
      const s = await api('/sessions');
      setSessions(s as SessionSummary[]);
    } catch { /* keep stale list */ }
  };

  const openSession = async (id: string) => {
    esRef.current?.close();
    setActiveId(id);
    setLines([]);
    setStatus('idle');
    try {
      const full = await api(`/sessions/${id}`);
      setLines((full as { lines: TranscriptLine[] }).lines ?? []);
      setStatus((full as { status: string }).status ?? 'idle');
      setActiveRunStarted((full as { runStartedAtUtc?: string | null }).runStartedAtUtc ?? null);
      streamFrom(id, 0);
    } catch (e: any) {
      setError(e.message);
    }
  };

  const streamFrom = (id: string, from: number) => {
    esRef.current?.close();
    const es = new EventSource(
      `/api/v1/opencode/sessions/${id}/events?from=${from}&token=${encodeURIComponent(token)}`,
    );
    esRef.current = es;
    es.onmessage = (ev) => {
      const line = JSON.parse(ev.data) as TranscriptLine;
      setLines((prev) => {
        if (prev.some((l) => l.seq === line.seq)) return prev;
        return [...prev, line].sort((a, b) => a.seq - b.seq);
      });
      if (line.done) {
        es.close();
        setStatus('idle');
        setActiveRunStarted(null);
        refreshSessions();
      }
    };
    es.onerror = () => {
      es.close();
      refreshSessions();
    };
  };

  const createSession = async () => {
    setError('');
    try {
      const s = await api('/sessions', {
        method: 'POST',
        body: JSON.stringify({ model: newModel || null, agent: newAgent, variant: newVariant || null, title: newTitle || null }),
      });
      setNewTitle('');
      await refreshSessions();
      await openSession((s as SessionSummary).id);
    } catch (e: any) {
      setError(e.message);
    }
  };

  const attach = async () => {
    if (!attachId) return;
    setError('');
    try {
      const s = await api('/sessions/attach', {
        method: 'POST',
        body: JSON.stringify({ opencodeSessionId: attachId, fork: attachFork }),
      });
      await refreshSessions();
      const av = await api('/sessions/available').catch(() => []);
      setAvailable(av as { opencodeSessionId: string; title: string; updatedMs: number }[]);
      await openSession((s as SessionSummary).id);
    } catch (e: any) {
      setError(e.message);
    }
  };

  const send = async () => {
    if (!activeId || !input.trim()) return;
    const text = input.trim();
    setInput('');
    setError('');
    try {
      await api(`/sessions/${activeId}/prompt`, { method: 'POST', body: JSON.stringify({ text }) });
      setStatus('running');
      setActiveRunStarted(new Date().toISOString());
      streamFrom(activeId, lines.length > 0 ? lines[lines.length - 1].seq : 0);
    } catch (e: any) {
      setError(e.message);
    }
  };

  const stop = async () => {
    if (!activeId) return;
    try {
      await api(`/sessions/${activeId}/stop`, { method: 'POST' });
    } catch (e: any) {
      setError(e.message);
    }
  };

  if (enabled === null) return <p>Loading…</p>;
  if (!enabled) {
    return (
      <div>
        <h1>Opencode shell</h1>
        <p>
          Disabled: set the <code>UWatchTube__OpencodeToken</code> environment variable on the
          server and restart. The token is the login for this page — anyone holding it gets
          shell-equivalent access to the machine, so keep it secret.
        </p>
      </div>
    );
  }

  if (!authed) {
    return (
      <div>
        <h1>Opencode shell</h1>
        <p>Enter the server token to connect. It stays in this tab&apos;s session storage only.</p>
        <div style={{ display: 'flex', gap: 8 }}>
          <input
            aria-label="Opencode token"
            type="password"
            value={token}
            onChange={(e) => setToken(e.target.value)}
            onKeyDown={(e) => { if (e.key === 'Enter') connect(); }}
            placeholder="opencode token"
            style={{ width: 320 }}
          />
          <button onClick={connect}>Connect</button>
        </div>
        {error && <p style={{ color: '#ff7b7b' }}>{error}</p>}
      </div>
    );
  }

  const active = sessions.find((s) => s.id === activeId);

  return (
    <div>
      <h1>Opencode shell</h1>
      <div style={{ display: 'flex', gap: 16, alignItems: 'flex-start' }}>
        <aside style={{ width: 240, flexShrink: 0 }}>
          <h2 style={{ fontSize: 15 }}>Sessions</h2>
          <div style={{ display: 'flex', flexDirection: 'column', gap: 4, marginBottom: 12 }}>
            <input aria-label="Session title" placeholder="Title (optional)" value={newTitle} onChange={(e) => setNewTitle(e.target.value)} />
            <select aria-label="Model" value={newModel} onChange={(e) => setNewModel(e.target.value)}>
              <option value="">Server default</option>
              {models.map((m) => <option key={m.id} value={m.id}>{m.id}</option>)}
            </select>
            <select aria-label="Agent" value={newAgent} onChange={(e) => setNewAgent(e.target.value)}>
              {agents.length === 0 && <option value="build">build</option>}
              {agents.map((a) => <option key={a} value={a}>{a}</option>)}
            </select>
            <input aria-label="Variant" placeholder="Variant (e.g. high, max)" value={newVariant} onChange={(e) => setNewVariant(e.target.value)} />
            <button onClick={createSession}>+ New session</button>
          </div>
          <h2 style={{ fontSize: 15 }}>Attach existing</h2>
          <p style={{ fontSize: 11, color: '#aaa' }}>
            On-disk opencode sessions (incl. ones from other terminals). Fork clones it —
            the original is never touched.
          </p>
          <div style={{ display: 'flex', flexDirection: 'column', gap: 4, marginBottom: 12 }}>
            <input
              aria-label="Existing session"
              list="opencode-available"
              placeholder="Pick or paste ses_… id"
              value={attachId}
              onChange={(e) => setAttachId(e.target.value)}
            />
            <datalist id="opencode-available">
              {available.map((a) => (
                <option key={a.opencodeSessionId} value={a.opencodeSessionId}>
                  {a.title} · {a.updatedMs ? new Date(a.updatedMs).toLocaleString() : ''}
                </option>
              ))}
            </datalist>
            <label style={{ display: 'inline-flex', gap: 4, alignItems: 'center', fontSize: 12 }}>
              <input type="checkbox" aria-label="Fork on attach" checked={attachFork} onChange={(e) => setAttachFork(e.target.checked)} />
              Fork (safe)
            </label>
            <button onClick={attach} disabled={!attachId}>Attach</button>
          </div>
          <div style={{ display: 'flex', flexDirection: 'column', gap: 4 }}>
            {sessions.map((s) => (
              <button
                key={s.id}
                onClick={() => openSession(s.id)}
                style={{
                  textAlign: 'left',
                  background: s.id === activeId ? '#333' : undefined,
                  border: '1px solid #555',
                  borderRadius: 6,
                  padding: '6px 8px',
                }}
              >
                <div style={{ fontWeight: 700, fontSize: 13 }}>{s.title}</div>
                <div style={{ fontSize: 11, color: '#aaa' }}>
                  {s.model ?? 'default'} · {s.agent ?? 'build'} · {s.status}
                  {s.status === 'running' && s.runStartedAtUtc ? ` (${elapsed(s.runStartedAtUtc, now)})` : ''}
                </div>
              </button>
            ))}
            {sessions.length === 0 && <p style={{ fontSize: 13 }}>No sessions yet.</p>}
          </div>
        </aside>
        <section style={{ flex: 1, minWidth: 0 }}>
          {!active && <p>Select or create a session to start.</p>}
          {active && (
            <>
              <h2 style={{ fontSize: 16 }}>
                {active.title}{' '}
                <span style={{ fontSize: 12, color: status === 'running' ? '#7dff9b' : '#aaa' }}>
                  ● {status}
                  {status === 'running' && activeRunStarted ? ` (${elapsed(activeRunStarted, now)})` : ''}
                </span>
              </h2>
              <div
                aria-label="Transcript"
                style={{
                  background: '#111', border: '1px solid #444', borderRadius: 8,
                  padding: 12, height: '55vh', overflowY: 'auto', fontFamily: 'monospace',
                  fontSize: 12.5, whiteSpace: 'pre-wrap', wordBreak: 'break-word',
                }}
              >
                {lines.map((l) => (
                  <div key={l.seq} style={lineStyle(l.kind)}>
                    {l.kind === 'prompt' ? `❯ ${l.text}` : l.text}
                  </div>
                ))}
                <div ref={bottomRef} />
              </div>
              <div style={{ display: 'flex', gap: 8, marginTop: 8 }}>
                <textarea
                  aria-label="Prompt"
                  value={input}
                  onChange={(e) => setInput(e.target.value)}
                  onKeyDown={(e) => {
                    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) send();
                  }}
                  placeholder="Prompt opencode… (Ctrl+Enter to send)"
                  rows={3}
                  style={{ flex: 1 }}
                />
                <div style={{ display: 'flex', flexDirection: 'column', gap: 8 }}>
                  <button onClick={send} disabled={status === 'running' || !input.trim()}>Send</button>
                  <button onClick={stop} disabled={status !== 'running'}>Stop</button>
                </div>
              </div>
            </>
          )}
          {error && <p style={{ color: '#ff7b7b' }}>{error}</p>}
        </section>
      </div>
    </div>
  );
}

function elapsed(sinceIso: string, nowMs: number): string {
  const s = Math.max(0, Math.floor((nowMs - new Date(sinceIso).getTime()) / 1000));
  const m = Math.floor(s / 60);
  return `${m}:${String(s % 60).padStart(2, '0')}`;
}

function lineStyle(kind: string): React.CSSProperties {
  switch (kind) {
    case 'prompt': return { color: '#7fb3ff', fontWeight: 700, marginTop: 8 };
    case 'text': return { color: '#e8e8e8' };
    case 'tool': return { color: '#c9a6ff' };
    case 'step': return { color: '#777', fontStyle: 'italic' };
    case 'error': return { color: '#ff7b7b' };
    case 'done': return { color: '#7dff9b' };
    default: return { color: '#aaa' };
  }
}
