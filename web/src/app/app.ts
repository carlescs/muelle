import { Component, inject } from '@angular/core';
import { RouterOutlet } from '@angular/router';
import { Session } from './core/session';
import { Toaster } from './core/toaster';
import { Entry } from './entry/entry';
import { Menu } from './menu/menu';

@Component({
  selector: 'app-root',
  imports: [Entry, Menu, RouterOutlet],
  template: `
    @if (session.user(); as user) {
      <app-menu class="contents" [user]="user" />
    }
    <main
      class="mx-auto max-w-[1080px] min-w-0 flex-1 pt-5 pr-[max(1rem,env(safe-area-inset-right))] pb-[calc(var(--tabbar)+60px)] pl-[max(1rem,env(safe-area-inset-left))] md:pt-7 md:pr-[max(1.5rem,env(safe-area-inset-right))] md:pb-20 md:pl-6"
    >
      @if (session.user()) {
        <router-outlet />
      } @else if (session.user() === null) {
        <app-entry />
      } @else if (session.problem(); as problem) {
        <div class="notice bad">{{ problem }}</div>
      }
    </main>
    <div id="toast" role="status" aria-live="polite" [class.on]="toaster.visible()">
      {{ toaster.text() }}
    </div>
  `,
})
export class App {
  protected readonly session = inject(Session);
  protected readonly toaster = inject(Toaster);

  constructor() {
    void this.session.load();
  }
}
