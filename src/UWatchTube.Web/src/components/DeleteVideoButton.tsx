import React, { useState } from 'react';
import { useDeleteVideoMutation } from '../api/api';

/**
 * Delete a video record, optionally with its NAS media/thumbnail/caption
 * files. Record-only deletes leave files on disk, where they surface in the
 * Diagnostics storage audit as orphans for later cleanup.
 */
export function DeleteVideoButton({ videoId, videoTitle, onDeleted }: { videoId: string; videoTitle: string; onDeleted?: () => void }) {
  const [confirming, setConfirming] = useState(false);
  const [deleteMedia, setDeleteMedia] = useState(false);
  const [remove, state] = useDeleteVideoMutation();

  if (!confirming) {
    return <button aria-label={`Delete ${videoTitle}`} onClick={() => setConfirming(true)}>Delete</button>;
  }
  return (
    <span style={{ display: 'inline-flex', gap: 6, alignItems: 'center', flexWrap: 'wrap' }}>
      <span style={{ fontSize: 13 }}>Delete “{videoTitle}”?</span>
      <label style={{ display: 'inline-flex', gap: 4, alignItems: 'center', fontSize: 13 }}>
        <input
          type="checkbox"
          aria-label="Also delete media file from NAS"
          checked={deleteMedia}
          onChange={(e) => setDeleteMedia(e.target.checked)}
        />
        Also delete media file from NAS
      </label>
      <button
        aria-label={`Confirm delete ${videoTitle}`}
        disabled={state.isLoading}
        onClick={() => remove({ id: videoId, deleteMedia }).unwrap()
          .then((r: any) => { setConfirming(false); onDeleted?.(); alert(r?.filesDeleted > 0 ? `Deleted record + ${r.filesDeleted} file(s).` : 'Deleted record. Media files kept on NAS.'); })
          .catch((e: any) => alert(e?.data?.message ?? 'Delete failed'))}
      >
        Confirm delete
      </button>
      <button onClick={() => setConfirming(false)}>Cancel</button>
    </span>
  );
}
