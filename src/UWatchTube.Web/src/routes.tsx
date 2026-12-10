import React from 'react';
import { Navigate, Route, Routes } from 'react-router-dom';
import { Shell } from './components/Shell';
import { DashboardPage } from './features/dashboard/DashboardPage';
import { LibraryPage } from './features/library/LibraryPage';
import { HistoryPage } from './features/history/HistoryPage';
import { ForumPage } from './features/forum/ForumPage';
import { VideoThreadPage } from './features/forum/VideoThreadPage';
import { UserActivityPage } from './features/forum/UserActivityPage';
import { VideoPlayerPage } from './features/player/VideoPlayerPage';
import { ChannelsPage } from './features/channels/ChannelsPage';
import { PlaylistDetailPage } from './features/playlists/PlaylistDetailPage';
import { PlaylistsPage } from './features/playlists/PlaylistsPage';
import { JobsPage } from './features/jobs/JobsPage';
import { SettingsPage } from './features/settings/SettingsPage';
import { DiagnosticsPage } from './features/diagnostics/DiagnosticsPage';
import { DuplicatesPage } from './features/duplicates/DuplicatesPage';
import { InstallPage } from './features/install/InstallPage';
import { OpencodePage } from './features/opencode/OpencodePage';

export function AppRoutes() {
  return (
    <Routes>
      <Route element={<Shell />}>
        <Route index element={<Navigate to="/library" replace />} />
        <Route path="dashboard" element={<DashboardPage />} />
        <Route path="library" element={<LibraryPage />} />
        <Route path="history" element={<HistoryPage />} />
        <Route path="forum" element={<ForumPage />} />
        <Route path="forum/video/:videoId" element={<VideoThreadPage />} />
        <Route path="forum/user/:author" element={<UserActivityPage />} />
        <Route path="playlists" element={<PlaylistsPage />} />
        <Route path="playlists/:id" element={<PlaylistDetailPage />} />
        <Route path="videos/:id" element={<VideoPlayerPage />} />
        <Route path="channels" element={<ChannelsPage />} />
        <Route path="jobs" element={<JobsPage />} />
        <Route path="settings" element={<SettingsPage />} />
        <Route path="diagnostics" element={<DiagnosticsPage />} />
        <Route path="duplicates" element={<DuplicatesPage />} />
        <Route path="install" element={<InstallPage />} />
        <Route path="opencode" element={<OpencodePage />} />
      </Route>
    </Routes>
  );
}
