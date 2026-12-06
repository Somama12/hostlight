// Types mirror the JSON returned by hostlight-server (/api/v1, snake_case).

export type HostStatus = 'online' | 'stale' | 'offline' | 'pending' | 'revoked';

export interface FilesystemUsage {
  mountpoint: string;
  device: string;
  type: string;
  used_bytes: number;
  available_bytes: number;
  utilization: number | null;
}

/** Latest values. null means "no data", which the UI shows differently from 0. */
export interface HostSummary {
  cpu_utilization: number | null;
  memory_utilization: number | null;
  memory_used_bytes: number | null;
  memory_total_bytes: number | null;
  memory_available_bytes: number | null;
  swap_used_bytes: number | null;
  swap_total_bytes: number | null;
  swap_utilization: number | null;
  load_1m: number | null;
  load_5m: number | null;
  load_15m: number | null;
  uptime_seconds: number | null;
  logical_cpus: number | null;
  processes_running: number | null;
  max_filesystem_utilization: number | null;
  filesystems: FilesystemUsage[];
  last_sample_at: string | null;
}

export interface Host {
  id: string;
  host_name: string;
  status: HostStatus;
  last_seen_at: string | null;
  last_heartbeat_at: string | null;
  enrolled_at: string;
  revoked_at: string | null;
  machine_id: string | null;
  os_name: string | null;
  os_version: string | null;
  os_description: string | null;
  kernel_version: string | null;
  arch: string | null;
  cpu_model: string | null;
  logical_cpus: number;
  memory_bytes: number;
  agent_version: string | null;
  summary: HostSummary | null;
}

export interface HostListResponse {
  hosts: Host[];
  next_cursor: string | null;
  metrics_available: boolean;
  warnings: string[];
}

export interface HostDetailResponse {
  host: Host;
  metrics_available: boolean;
  warnings: string[];
}

export interface SeriesResult {
  metric: string;
  unit: string;
  kind: 'gauge' | 'sum' | 'rate';
  labels: Record<string, string>;
  values: (number | null)[];
}

export interface TimeseriesResponse {
  host_id: string;
  from: string;
  to: string;
  step_seconds: number;
  /** Unix seconds, one per point. */
  timestamps: number[];
  series: SeriesResult[];
  truncated: boolean;
}

/** RFC 9457 problem details as produced by the server. */
export interface ProblemDetails {
  title?: string;
  status?: number;
  detail?: string;
  trace_id?: string;
}

export type Role = 'admin' | 'viewer';

/** The signed-in user (GET /api/v1/auth/session). */
export interface CurrentUser {
  id: string;
  user_name: string;
  display_name: string;
  role: Role;
}

export interface SessionResponse {
  setup_required: boolean;
  user: CurrentUser | null;
}

/** A user as listed for administrators (GET /api/v1/users). */
export interface User {
  id: string;
  user_name: string;
  display_name: string;
  role: Role;
  created_at: string;
  last_login_at: string | null;
}

export interface UserListResponse {
  users: User[];
}
