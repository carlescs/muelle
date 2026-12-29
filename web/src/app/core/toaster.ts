import { Service, signal } from '@angular/core';

/** El aviso flotante. */
@Service()
export class Toaster {
  readonly text = signal('');
  readonly visible = signal(false);
  private timer?: ReturnType<typeof setTimeout>;

  show(text: string): void {
    this.text.set(text);
    this.visible.set(true);
    clearTimeout(this.timer);
    this.timer = setTimeout(() => this.visible.set(false), 5000);
  }
}
