export interface ShelfEntry {
  title: string;
  author?: string;
  url: string;
  source?: string;
  cover?: string;
  tags?: string[];
  category?: string;
  rating?: number;
  added?: number;
  checked_chapters?: number;
  have?: number;
  local_chapters?: number;
  local_file?: string;
  local_epub?: boolean;
  last_check?: number;
  dl_state?: string;
  dl_total?: number;
  dl_written?: number;
  dl_failed?: number[];
  dl_failed_count?: number;
  dl_format?: string;
  dl_updated?: number;
  dl_error?: string;
  download_state?: string;
  download_active?: boolean;
  download_total?: number;
  download_local?: number;
  download_missing?: number;
  download_incomplete?: boolean;
  download_failed_count?: number;
  download_error?: string;
}

export interface Task {
  id: string;
  kind: string;
  title: string;
  state: string;
  done?: number;
  total?: number;
  current?: string;
  added?: number;
  started?: number;
  error?: string;
  logs?: string[];
  out_path?: string;
  book?: string;
  mode?: string;
}

export interface TaskHistoryEntry {
  ts?: number;
  kind?: string;
  title?: string;
  state?: string;
  detail?: string;
  file?: string;
  size?: number;
  source?: string;
  time?: number;
  added?: number;
  done?: number;
  total?: number;
  out_path?: string;
  error?: string;
}

export interface FileEntry {
  name: string;
  size: number;
}

export interface ComicShelfEntry {
  title: string;
  source: string;
  comic_id: string;
  cover?: string;
  added?: number;
  checked_chapters?: number;
  have?: number;
  dl_state?: string;
  dl_total?: number;
  dl_done?: number;
  dl_failed?: number;
  dl_failed_items?: { idx?: number; label?: string; reason?: string }[];
  dl_mode?: string;
  dl_updated?: number;
  dl_error?: string;
  dl_active?: boolean;
  dl_missing?: number;
  partial?: boolean;
}

export interface ComicSource {
  key: string;
  name: string;
  enabled: boolean;
  needs_proxy?: boolean;
  note?: string;
  custom?: boolean;
}

export interface CopyCooldownStatus {
  blocked?: boolean;
  remaining_seconds?: number;
  remaining_minutes?: number;
  until?: number;
  since?: number;
  reason?: string;
}

export interface ComicSearchItem {
  id: string;
  title: string;
  cover?: string;
  lang?: string;
  desc?: string;
  source_key?: string;
}

export interface ComicChapter {
  id: string;
  volume?: string | number;
  chapter?: string | number;
  title?: string;
  lang?: string;
}

export interface ComicSearchProgress {
  state: 'running' | 'done' | 'error';
  done: number;
  total: number;
  sources: { name: string; status: string }[];
  errors: string[];
  batches: { source_key: string; items: ComicSearchItem[] }[];
}

export interface ComicFileGroup {
  title: string;
  dir: string;
  files: number;
  size: number;
  pdfs: string[];
  cover_url: string;
  meta?: {
    mode?: string;
    title?: string;
    source?: string;
    comic_id?: string;
    chapters?: unknown[];
    volumes?: unknown[];
  } | null;
  source?: string;
  comic_id?: string;
  partial?: boolean;
  dl_done?: number;
  dl_total?: number;
  dl_updated?: number;
  dl_mode?: string;
  dl_failed_items?: { idx?: number; label?: string; reason?: string }[];
}

export interface ReaderChapterMeta {
  idx: number;
  title: string;
  volume?: string;
  path?: string;
}

export interface ReaderMeta {
  title: string;
  total?: number;
  chapters: ReaderChapterMeta[];
}

export interface ReaderChapter {
  idx?: number;
  title: string;
  text: string;
  html?: string;
}

export interface Source {
  name: string;
  base?: string;
  enabled?: boolean;
}

export interface SourceItem extends Source {
  custom?: boolean;
  search_ok?: boolean;
  render?: boolean;
  charset?: string;
  search?: Record<string, unknown> | null;
  api_rules?: Record<string, unknown> | null;
  verify_ssl?: boolean;
  [key: string]: unknown;
}

export interface SourceCandidate {
  name: string;
  base: string;
  status: string;
  charset?: string;
  verify_ssl?: boolean;
  [key: string]: unknown;
}

export interface SourceSyncStatus {
  running?: boolean;
  stage?: string;
  processed?: number;
  total?: number;
  ok?: number;
  candidates?: number;
  error?: string;
  message?: string;
  sub_name?: string;
}

export interface SourceHealthStatus {
  running?: boolean;
  total?: number;
  dead?: string[];
  error?: string;
}

export interface VerifiedSite {
  host: string;
  name?: string;
  url?: string;
  ts?: number;
  last_ok?: number;
  last_check?: number;
  status?: string;
  error?: string;
  expired?: boolean;
}

export interface PendingVerify {
  host: string;
  url?: string;
  name?: string;
}

export interface VerifyCapability {
  playwright?: boolean;
  version?: string;
  error?: string;
  channels?: string[];
  installed_browsers?: string[];
  driver?: boolean;
  driver_src?: string;
  driver_dir?: string;
  temp_writable?: boolean;
}

/** 自动验证组件（Playwright node 驱动）的按需下载状态。 */
export interface VerifyDriverState {
  ok?: boolean;
  ready: boolean;
  dir?: string;
  version?: string;
  downloading?: boolean;
  received?: number;
  total?: number;
  error?: string;
  started?: boolean;
}

export interface OpdsItem {
  title: string;
  href: string;
  epub: string;
  cover?: string;
  desc?: string;
  is_nav: boolean;
}

export interface ComicBaseMatch {
  key: string;
  name: string;
  base: string;
  old_base: string;
  applied?: boolean;
}

export interface Subscription {
  name: string;
  url: string;
  file?: string;
  remark?: string;
  resolved?: string;
  added?: number;
  last_sync?: number | null;
  status?: string;
  count?: number;
  unmatched?: number;
  pending?: { ts?: number; matches?: ComicBaseMatch[] } | null;
}

export interface SearchBook {
  title: string;
  author?: string;
  url: string;
  source: string;
  cover?: string;
  desc?: string;
  raw_title?: string;
}

export interface BookmarkMark {
  ch: number;
  scroll?: number;
  name?: string;
  chapter?: string;
  ts?: number;
}

export interface BookmarkRow extends BookmarkMark {
  key: string;
  book?: string;
  mode?: string;
}

export interface DiscoverItem {
  title: string;
  url: string;
  source: string;
  base?: string;
  cover?: string;
}

export interface DiscoverState {
  running: boolean;
  items: DiscoverItem[];
  sources: { name: string; ok: boolean; count: number; error?: string }[];
  updated?: number;
  error?: string;
}

export interface RecommendItem {
  title: string;
  url: string;
  source: string;
  base?: string;
  cover?: string;
  genre?: string;
  epub?: string;
  href?: string;
  desc?: string;
  category?: string;
  list?: string;
}

export interface RecommendGenre {
  key: string;
  name: string;
  count: number;
}

export interface RecommendWebState {
  running: boolean;
  items: RecommendItem[];
  sources: { name: string; ok: boolean; count: number; error?: string }[];
  genres: RecommendGenre[];
  updated?: number;
  error?: string;
}

export interface LightListOption {
  key: string;
  name: string;
}

export interface RecommendLightState {
  key: string;
  running: boolean;
  items: RecommendItem[];
  lists: LightListOption[];
  updated?: number;
  error?: string;
}

export interface SearchProgress {
  state: 'running' | 'done' | 'error' | 'paused' | 'cancelled';
  done: number;
  total: number;
  sources: { name: string; status: string }[];
  error?: string;
  paused?: boolean;
  books: SearchBook[];
  skipped?: number;
  searchable?: number;
  enabled?: number;
  timed_out?: boolean;
}
