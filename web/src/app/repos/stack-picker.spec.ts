import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { StackPicker } from './stack-picker';

describe('StackPicker', () => {
  it('envía solo los marcados que no estaban añadidos', async () => {
    TestBed.configureTestingModule({ providers: [provideHttpClientTesting()] });
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(StackPicker);
    fixture.componentRef.setInput('repoId', 'r1');
    fixture.componentRef.setInput('found', [
      { file: 'db/compose.yaml', name: 'db', running: false, added: true },
      { file: 'web/compose.yaml', name: 'web', running: true, added: false },
    ]);
    await fixture.whenStable();
    const page: HTMLElement = fixture.nativeElement;
    const [db, web] = page.querySelectorAll<HTMLInputElement>('[type=checkbox]');
    expect([db.checked, db.disabled, web.checked, web.disabled]).toEqual([
      true,
      true,
      false,
      false,
    ]);

    const submit = async () => {
      page.querySelector('form')!.dispatchEvent(new Event('submit'));
      await fixture.whenStable();
    };
    await submit();
    expect(page.querySelector('[role=alert]')?.textContent).toContain('Marca al menos un stack');

    web.click();
    await submit();
    expect(http.expectOne('/api/stacks').request.body).toEqual({
      repoId: 'r1',
      stacks: [{ file: 'web/compose.yaml', name: 'web' }],
    });
  });
});
