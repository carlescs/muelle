import { Component } from '@angular/core';

/** Sin HTTPS el navegador descarta la cookie de sesión y se volvería a la entrada sin explicación. */
@Component({
  selector: 'app-https-notice',
  template: `
    @if (!secure) {
      <div class="notice bad">
        Abre Muelle con https://. Sin cifrar, el navegador no guarda la sesión y no podrás entrar.
      </div>
    }
  `,
})
export class HttpsNotice {
  protected readonly secure = window.isSecureContext;
}
