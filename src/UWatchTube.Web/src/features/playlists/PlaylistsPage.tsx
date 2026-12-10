import React, { useState } from 'react';
import { Link } from 'react-router-dom';
import { useCreatePlaylistMutation, useDeletePlaylistMutation, usePlaylistsQuery } from '../../api/api';
import { formatDate, formatDuration } from '../../api/types';
import { ApiError, Loading } from '../../components/Shell';

export function PlaylistsPage() {
  const { data, error, isLoading, refetch } = usePlaylistsQuery();
  const [createPlaylist, createState] = useCreatePlaylistMutation();
  const [deletePlaylist] = useDeletePlaylistMutation();
  const [name, setName] = useState('');
  const [confirmDelete, setConfirmDelete] = useState<string | null>(null);

  if (isLoading) return <Loading />;
  if (error || !data) return <ApiError message="Failed to load playlists." onRetry={refetch} />;

  const submit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!name.trim()) return;
    try {
      await createPlaylist({ name: name.trim() }).unwrap();
      setName('');
    } catch (err: any) {
      alert(err?.data?.message ?? 'Create failed');
    }
  };

  return (
    <div>
      <h1>Playlists</h1>
      <form onSubmit={submit} style={{ display: 'flex', gap: 8, marginBottom: 12 }}>
        <input aria-label="Playlist name" placeholder="New playlist name" value={name} enterKeyHint="done" onChange={(e) => setName(e.target.value)} style={{ minWidth: 240 }} />
        <button className="primary" type="submit" disabled={createState.isLoading}>Create</button>
      </form>
      {data.length === 0 && <p>No playlists yet.</p>}
      <div className="grid">
        {data.map((p) => (
          <div className="card" key={p.id} data-testid="playlist-card">
            <div className="card-body">
              <div><Link to={`/playlists/${p.id}`} style={{ color: '#fff', fontWeight: 600 }}>{p.name}</Link></div>
              <div style={{ fontSize: 13, color: '#aaa' }}>
                {p.videoCount} videos · {p.watchedCount} watched · {formatDuration(p.totalDurationSeconds)}
              </div>
              <div style={{ fontSize: 12, color: '#aaa' }}>Updated {formatDate(p.updatedAtUtc)}</div>
              <div style={{ display: 'flex', gap: 6, marginTop: 8 }}>
                <Link to={`/playlists/${p.id}`}>Open</Link>
                {confirmDelete === p.id ? (
                  <>
                    <button onClick={() => deletePlaylist(p.id).unwrap().then(() => setConfirmDelete(null)).catch((e: any) => alert(e?.data?.message ?? 'Delete failed'))}>Confirm</button>
                    <button onClick={() => setConfirmDelete(null)}>Cancel</button>
                  </>
                ) : (
                  <button onClick={() => setConfirmDelete(p.id)}>Delete</button>
                )}
              </div>
            </div>
          </div>
        ))}
      </div>
    </div>
  );
}
