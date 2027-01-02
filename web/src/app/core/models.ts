// Lo que responde la API (Messages.cs). Lo opcional no se envía si está vacío.

export type Role = 'viewer' | 'operator' | 'admin';

export interface User {
  id: number;
  username: string;
  role: Role;
  disabled: boolean;
  lastLogin?: string | null;
}

export interface Passkey {
  id: string;
  name: string;
  createdAt: string;
  lastUsed?: string | null;
}

export type DeploymentStatus =
  'queued' | 'running' | 'success' | 'failed' | 'interrupted' | 'superseded';

export interface Deployment {
  id: number;
  stack: string;
  status: DeploymentStatus;
  trigger: 'manual' | 'git' | 'ci' | 'rollback' | 'auto-rollback';
  user?: string;
  commit?: string;
  message?: string;
  tag?: string;
  rollbackOf?: number;
  /** Los que se actualizan. Si falta, es el stack entero. */
  services?: string[];
  error?: string;
  created: string;
  started?: string;
  finished?: string;
}

export interface Repo {
  id: string;
  url: string;
  branch: string;
  hookSecret: string;
  head: string;
  lastCheck: string;
  lastError: string;
  hasToken: boolean;
}

export interface StackSummary {
  name: string;
  file: string;
  autoDeploy: boolean;
  /** Hay cambios en Git sin desplegar. */
  pending: boolean;
  /** Servicios con imágenes nuevas. */
  updates: ServiceUpdate[];
  /** Cuándo se buscaron, si se ha hecho ya. */
  updatesChecked: string | null;
  /** Servicios que no se han podido comprobar del todo. */
  unchecked: string[];
  /** Muelle puede abrir pull requests con los tags nuevos. */
  canPropose: boolean;
  /** Servicios que ya no están como los dejó el último despliegue. */
  drift: ServiceDrift[];
  last: Deployment | null;
  /** El último correcto. */
  current: Deployment | null;
}

export interface ServiceDrift {
  service: string;
  what: string;
}

export interface State {
  repos: Repo[];
  stacks: StackSummary[];
  warning: string;
}

export interface Stack {
  name: string;
  file: string;
  env: string;
  tagVar: string;
  autoDeploy: boolean;
  autoRollback: boolean;
  /** Servicios que se actualizan sin corte. */
  rolling: string[];
  hookSecret: string;
}

export interface Container {
  name: string;
  service: string;
  /** Su etiqueta muelle.rolling. Vacía si no la tiene. */
  rolling: '' | 'true' | 'false';
  image: string;
  state: string;
  health: string;
  exitCode: number;
}

export interface ServiceUpdate {
  service: string;
  image: string;
  version?: string;
  rebuilt: boolean;
  latest?: string;
  pinned: boolean;
  newerTag?: string;
  error?: string;
}

/** La actualización del propio Muelle. */
export interface SelfUpdate {
  /** Su imagen, si se ha podido comprobar. */
  found: (ServiceUpdate & { source?: string }) | null;
  /** Por qué no puede actualizarse solo. */
  problem: string;
  /** La que está en marcha o la última. */
  run: {
    phase: 'waiting' | 'preparing' | 'replacing' | 'reverting' | 'done' | 'failed';
    busy: boolean;
    user: string;
    error: string;
    started: string;
    finished: string | null;
  } | null;
  log: string;
}

export interface UpdateCheck {
  checked: string;
  services: ServiceUpdate[];
}

export interface StackDetail {
  stack: Stack;
  summary: StackSummary;
  /** Del más nuevo al más antiguo. */
  deployments: Deployment[];
  updates: UpdateCheck | null;
  containers: Container[] | null;
  dockerError?: string;
}

export interface PullRequest {
  number: number;
  url: string;
  /** Ya estaba abierto. */
  existing: boolean;
}

export interface Release {
  tag_name: string;
  name: string;
  body: string;
  html_url: string;
  published_at: string;
}

export interface ReleaseNotes {
  from?: string;
  to?: string;
  releases: Release[];
  more: boolean;
  url: string;
}

/** Un fichero compose encontrado en un repositorio. */
export interface FoundStack {
  file: string;
  name: string;
  running: boolean;
  added: boolean;
}

export interface NotificationSettings {
  enabled: boolean;
  /** Con el formato de ntfy, en vez de un webhook genérico. */
  ntfy: boolean;
  url: string;
  hasHeaders: boolean;
  deployments: boolean;
  containers: boolean;
  updates: boolean;
  /** Por qué falla el envío. */
  problem: string;
}

export interface TelemetrySettings {
  enabled: boolean;
  endpoint: string;
  http: boolean;
  hasHeaders: boolean;
  /** Por qué falla el envío. */
  problem: string;
}
