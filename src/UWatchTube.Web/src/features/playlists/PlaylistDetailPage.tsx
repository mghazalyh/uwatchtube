import React, { useState } from 'react';
import { Link, useParams } from 'react-router-dom';
import { usePlaylistQuery } from '../../api/api';
import { VideoCard } from '../../components/VideoCard';
import { ApiError, Loading } from '../../components/Shell';

type SortKey = 'uploadDate' | 'progress';

export function PlaylistDetailPage() {
  const { id = '' } = useParams();
  const [sort, setSort] = useState<SortKey>('uploadDate');
  const [direction, setDirection] = useState<'asc' | 'desc'>('desc');
  const { data, error, isLoading, refetch } = usePlaylistQuery({ id, sort, direction });

  if (isLoading) return <Loading />;
  if (error || !data) return <ApiError message="Failed to load playlist." onRetry={refetch} />;

  return (
    <div>
      <Link to="/playlists">← Playlists</Link>
      <h1>{data.playlist.name}</h1>
      {data.playlist.description && <p>{data.playlist.description}</p>}
      <div className="filters">
        <select aria-label="Playlist sort" value={sort} onChange={(e) => setSort(e.target.value as SortKey)}>
          <option value="uploadDate">Upload date</option>
          <option value="progress">Watch progress</option>
        </select>
        <select aria-label="Playlist direction" value={direction} onChange={(e) => setDirection(e.target.value as 'asc' | 'desc')}>
          <option value="desc">Descending</option>
          <option value="asc">Ascending</option>
        </select>
      </div>
      {data.items.length === 0 && <p>No videos in this playlist yet. Add some from the Library.</p>}
      <div className="grid">
        {data.items.map((v) => <VideoCard key={v.id} video={v} playlistId={id} />)}
      </div>
    </div>
  );
}
