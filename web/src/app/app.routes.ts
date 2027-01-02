import { Routes, UrlSegment } from '@angular/router';
import { AccountPage } from './account/account-page';
import { NotificationsPage } from './notifications/notifications-page';
import { RegistryPage } from './registry/registry-page';
import { ReposPage } from './repos/repos-page';
import { SelfUpdatePage } from './self-update/self-update-page';
import { SetupRepoPage } from './setup/setup-repo-page';
import { SetupStacksPage } from './setup/setup-stacks-page';
import { StackPage } from './stack/stack-page';
import { StacksPage } from './stacks/stacks-page';
import { TelemetryPage } from './telemetry/telemetry-page';
import { UpdatesPage } from './updates/updates-page';
import { UsersPage } from './users/users-page';

// El nombre sale de la dirección y acaba en la ruta de la API: con «..» un enlace preparado
// dirigiría las peticiones a otra parte. Es la misma regla que aplica el servidor.
const STACK_NAME = /^[a-z0-9][a-z0-9_-]{0,62}$/;
const validStackName = (_: unknown, segments: UrlSegment[]) => STACK_NAME.test(segments[1].path);

// Sin carga diferida a propósito: son pocas páginas pequeñas y, con ella, una pestaña abierta
// durante una actualización de Muelle pediría ficheros que el servidor nuevo ya no tiene.
export const routes: Routes = [
  { path: '', pathMatch: 'full', component: StacksPage },
  { path: 'stack/:name', canMatch: [validStackName], component: StackPage },
  { path: 'updates', component: UpdatesPage },
  { path: 'repos', component: ReposPage },
  { path: 'users', component: UsersPage },
  { path: 'notifications', component: NotificationsPage },
  { path: 'telemetry', component: TelemetryPage },
  { path: 'registry', component: RegistryPage },
  { path: 'muelle', component: SelfUpdatePage },
  { path: 'account', component: AccountPage },
  { path: 'setup/repo', component: SetupRepoPage },
  { path: 'setup/stacks/:id', component: SetupStacksPage },
  { path: '**', redirectTo: '' },
];
