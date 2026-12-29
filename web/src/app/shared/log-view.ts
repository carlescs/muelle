import { Component, ElementRef, afterRenderEffect, inject, input } from '@angular/core';

/**
 * Un registro que crece. Sigue el final mientras el usuario no suba. Recibe trozos y no el texto
 * entero para añadir solo lo nuevo, sin perder lo que haya seleccionado.
 */
@Component({
  selector: 'pre[appLog]',
  host: { class: 'log', tabindex: '0', '(scroll)': 'onScroll()' },
  template: `
    @for (chunk of chunks(); track $index) {
      <span [textContent]="chunk"></span>
    } @empty {
      <span [textContent]="placeholder()"></span>
    }
  `,
})
export class LogView {
  readonly chunks = input.required<readonly string[]>();
  readonly placeholder = input('Esperando…');

  private readonly pre = inject<ElementRef<HTMLPreElement>>(ElementRef).nativeElement;
  private atEnd = true;

  constructor() {
    afterRenderEffect({
      write: () => {
        this.chunks();
        if (this.atEnd) this.pre.scrollTop = this.pre.scrollHeight;
      },
    });
  }

  protected onScroll(): void {
    this.atEnd = this.pre.scrollTop + this.pre.clientHeight > this.pre.scrollHeight - 30;
  }
}
