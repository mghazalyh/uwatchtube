import { configureStore, createSlice, type PayloadAction } from '@reduxjs/toolkit';
import { api } from '../api/api';

interface PlayerState {
  currentVideoId: string | null;
  lastSavedPosition: number;
  isPlaying: boolean;
}

const playerSlice = createSlice({
  name: 'player',
  initialState: { currentVideoId: null, lastSavedPosition: 0, isPlaying: false } as PlayerState,
  reducers: {
    setCurrentVideo(state, action: PayloadAction<string | null>) {
      state.currentVideoId = action.payload;
    },
    setSavedPosition(state, action: PayloadAction<number>) {
      state.lastSavedPosition = action.payload;
    },
    setPlaying(state, action: PayloadAction<boolean>) {
      state.isPlaying = action.payload;
    },
  },
});

interface UiState {
  librarySearch: string;
  libraryChannel: string;
  libraryWatched: string;
}

const uiSlice = createSlice({
  name: 'ui',
  initialState: { librarySearch: '', libraryChannel: '', libraryWatched: '' } as UiState,
  reducers: {
    setSearch(state, action: PayloadAction<string>) {
      state.librarySearch = action.payload;
    },
    setChannel(state, action: PayloadAction<string>) {
      state.libraryChannel = action.payload;
    },
    setWatched(state, action: PayloadAction<string>) {
      state.libraryWatched = action.payload;
    },
  },
});

export const { setCurrentVideo, setSavedPosition, setPlaying } = playerSlice.actions;
export const { setSearch, setChannel, setWatched } = uiSlice.actions;

export const store = configureStore({
  reducer: {
    [api.reducerPath]: api.reducer,
    player: playerSlice.reducer,
    ui: uiSlice.reducer,
  },
  middleware: (g) => g().concat(api.middleware),
});

export type RootState = ReturnType<typeof store.getState>;
export type AppDispatch = typeof store.dispatch;
