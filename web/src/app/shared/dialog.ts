import { Component, ElementRef, afterNextRender, input, output, viewChild } from '@angular/core';

/** Un diálogo modal: se abre al crearlo. Quien lo usa lo quita al recibir closed. */
@Component({
  selector: 'app-dialog',
  template: `
    <dialog
      #dialog
      [attr.role]="role()"
      [attr.aria-label]="heading()"
      [attr.aria-describedby]="describedBy()"
      (close)="closed.emit()"
    >
      <ng-content />
    </dialog>
  `,
})
export class Dialog {
  readonly heading = input.required<string>();
  readonly role = input<'alertdialog'>();
  readonly describedBy = input<string>();
  readonly closed = output<void>();

  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');

  constructor() {
    afterNextRender(() => this.dialog().nativeElement.showModal());
  }

  close(): void {
    this.dialog().nativeElement.close();
  }
}
