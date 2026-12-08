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
  /** A public demo instance: visitors can sign in as a read-only viewer without a password. */
  demo?: boolean;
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

/** An ingest key for OpenTelemetry SDKs and Collectors (GET /api/v1/ingest-keys). The secret is never listed. */
export interface IngestKey {
  id: string;
  name: string;
  key_prefix: string;
  created_by: string | null;
  created_at: string;
  last_used_at: string | null;
  revoked_at: string | null;
}

export interface IngestKeyListResponse {
  keys: IngestKey[];
}

/** One audit log entry (GET /api/v1/audit-events), newest first. */
export interface AuditEvent {
  id: number;
  at: string;
  actor: string;
  actor_user_id: string | null;
  ip_address: string | null;
  action: string;
  target_type: string | null;
  target_id: string | null;
  target_name: string | null;
  details: Record<string, string> | null;
}

export interface AuditEventsResponse {
  events: AuditEvent[];
  next_cursor: string | null;
}

/** GET/PUT /api/v1/settings/retention (admin). */
export interface RetentionSettings {
  logs_days: number;
  logs_days_source: 'ui' | 'config';
  logs_days_updated_at: string | null;
  logs_days_updated_by: string | null;
  metrics_days: number;
  alert_history_days: number;
  audit_days: number;
  storage: { table: string; rows: number; bytes_on_disk: number }[];
}

/** GET /api/v1/version. `release` is false for development builds (version 0.0.0-dev). */
export interface VersionInfo {
  version: string;
  commit: string | null;
  release: boolean;
}

/** Returned once by POST /api/v1/enrollment-tokens. */
export interface CreatedEnrollmentToken {
  id: string;
  token: string;
  expires_at: string;
  max_uses: number | null;
}

/** Returned once by POST /api/v1/ingest-keys. */
export interface CreatedIngestKey {
  key: IngestKey;
  secret: string;
}

// ---------------------------------------------------------------- alerting (ADR-017)

export type Severity = 'critical' | 'warning' | 'info';
export type AlertState = 'pending' | 'firing' | 'no_data';
export type SignalUnit = 'percent' | 'seconds' | 'ratio' | 'value';
export type Aggregation = 'avg' | 'max' | 'min' | 'last';
export type Operator = 'above' | 'below';
export type ChannelType = 'email' | 'slack' | 'teams' | 'webhook';

export interface SignalInfo {
  id: string;
  label: string;
  unit: SignalUnit;
  uses_window: boolean;
  description: string;
  default_operator: Operator;
  default_threshold: number;
  filter_keys: string[];
}

export interface AlertRule {
  id: string;
  name: string;
  description: string | null;
  enabled: boolean;
  severity: Severity;
  signal: string;
  metric: string | null;
  filters: Record<string, string>;
  aggregation: Aggregation;
  window_seconds: number;
  operator: Operator;
  threshold: number;
  for_seconds: number;
  host_ids: string[];
  channel_ids: string[];
  /** Firing notification repeated this often while the alert keeps firing; null sends it once. */
  repeat_interval_seconds: number | null;
  /** Log search counted by the log_count signal. */
  query: string | null;
  unit: SignalUnit;
  created_at: string;
  updated_at: string;
  last_evaluated_at: string | null;
  last_error: string | null;
  firing: number;
  pending: number;
  no_data: number;
}

export type AlertRuleInput = Pick<
  AlertRule,
  'name' | 'severity' | 'signal' | 'aggregation' | 'window_seconds' | 'operator' | 'threshold' | 'for_seconds' | 'host_ids' | 'channel_ids' | 'filters'
> & { description?: string | null; enabled?: boolean; metric?: string | null; repeat_interval_seconds?: number | null; query?: string | null };

export interface ActiveAlert {
  id: string;
  rule_id: string;
  rule_name: string;
  severity: Severity;
  signal: string;
  unit: SignalUnit;
  state: AlertState;
  value: number | null;
  operator: Operator;
  threshold: number;
  host_id: string | null;
  host_name: string | null;
  labels: Record<string, string>;
  active_since: string;
  fired_at: string | null;
  last_evaluated_at: string;
  silenced: boolean;
}

export interface ActiveAlertsResponse {
  alerts: ActiveAlert[];
  firing: number;
  pending: number;
  no_data: number;
}

export interface AlertEvent {
  id: string;
  rule_id: string;
  rule_name: string;
  severity: Severity;
  from_state: string;
  to_state: string;
  value: number | null;
  threshold: number;
  unit: SignalUnit | null;
  host_id: string | null;
  host_name: string | null;
  labels: Record<string, string>;
  at: string;
  silenced: boolean;
}

export interface AlertHistoryResponse {
  events: AlertEvent[];
  next_cursor: string | null;
}

export interface Channel {
  id: string;
  name: string;
  type: ChannelType;
  send_all: boolean;
  enabled: boolean;
  addresses: string[];
  url_hint: string | null;
  has_secret: boolean;
  created_at: string;
  updated_at: string;
  last_status: 'pending' | 'sent' | 'failed' | null;
  last_at: string | null;
  last_error: string | null;
}

export interface ChannelInput {
  name: string;
  type?: ChannelType;
  send_all: boolean;
  enabled: boolean;
  addresses?: string[];
  url?: string;
  secret?: string;
}

export interface ChannelListResponse {
  channels: Channel[];
  encrypted_at_rest: boolean;
  email_configured: boolean;
}

export interface Delivery {
  id: string;
  channel_id: string;
  channel_name: string | null;
  kind: string;
  status: 'pending' | 'sent' | 'failed';
  attempts: number;
  last_error: string | null;
  title: string;
  created_at: string;
  sent_at: string | null;
  next_attempt_at: string;
}

export interface Silence {
  id: string;
  rule_id: string | null;
  rule_name: string | null;
  host_id: string | null;
  host_name: string | null;
  starts_at: string;
  ends_at: string;
  comment: string;
  created_by: string;
  created_at: string;
  active: boolean;
}

// ---------- Logs (ADR-018) ----------

export type LogLevel = 'trace' | 'debug' | 'info' | 'warn' | 'error' | 'fatal' | 'unknown';

export interface LogRecord {
  id: string;
  /** RFC 3339 with nanoseconds. */
  time: string;
  observed_time: string;
  host_id: string;
  host_name: string;
  service: string;
  source: string;
  level: LogLevel;
  severity_number: number;
  severity_text: string;
  body: string;
  trace_id: string | null;
  span_id: string | null;
  attributes: Record<string, string>;
}

export interface LogSearchResponse {
  from: string;
  to: string;
  records: LogRecord[];
  next_cursor: string | null;
}

export interface LogHistogramResponse {
  from: string;
  to: string;
  step_seconds: number;
  timestamps: number[];
  counts: Partial<Record<LogLevel, number[]>>;
  total: number;
}

export interface FacetValue {
  value: string;
  label: string;
  count: number;
}

export interface LogFacetsResponse {
  from: string;
  to: string;
  hosts: FacetValue[];
  services: FacetValue[];
  sources: FacetValue[];
  levels: FacetValue[];
}
