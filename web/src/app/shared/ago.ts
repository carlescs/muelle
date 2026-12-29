import { Pipe, PipeTransform, Service, inject, signal } from '@angular/core';

const format = new Intl.RelativeTimeFormat('es', { numeric: 'auto' });
const UNITS: [Intl.RelativeTimeFormatUnit, number][] = [
  ['day', 86400],
  ['hour', 3600],
  ['minute', 60],
];

@Service()
export class Clock {
  readonly now = signal(Date.now());

  constructor() {
    setInterval(() => this.now.set(Date.now()), 30_000);
  }
}

/** «hace 5 minutos». No es puro para que el texto avance con el reloj. */
@Pipe({ name: 'ago', pure: false })
export class AgoPipe implements PipeTransform {
  private readonly clock = inject(Clock);

  transform(time: string): string {
    this.clock.now(); // vuelve a pintar cuando avanza; la hora exacta es la de ahora
    const seconds = (Date.parse(time) - Date.now()) / 1000;
    const unit = UNITS.find(([, size]) => Math.abs(seconds) >= size);
    return unit ? format.format(Math.round(seconds / unit[1]), unit[0]) : 'ahora mismo';
  }
}
