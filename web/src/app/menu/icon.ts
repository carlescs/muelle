import { Component, computed, input } from '@angular/core';

const circle = (x: number, y: number, r: number) =>
  `M${x - r} ${y}a${r} ${r} 0 1 0 ${2 * r} 0a${r} ${r} 0 1 0 ${-2 * r} 0`;

const PATHS = {
  stacks: 'm12 3 9 5-9 5-9-5zM3 12.5l9 5 9-5M3 17l9 5 9-5',
  updates: 'M12 4v11m-5-5 5 5 5-5M4 20h16',
  settings: 'M4 7h9M17 7h3M4 17h3M11 17h9' + circle(15, 7, 2) + circle(9, 17, 2),
  forward: 'm9 6 6 6-6 6',
  back: 'm15 6-6 6 6 6',
  repos: circle(6, 5, 2) + circle(6, 19, 2) + circle(18, 7, 2) + 'M6 7v10M18 9c0 5-12 2-12 8',
  users:
    circle(9, 8, 3.5) +
    'M2.5 20c0-3.6 2.9-6 6.5-6s6.5 2.4 6.5 6M16 4.8a3.5 3.5 0 0 1 0 6.4M18 14.5c2.2.8 3.5 2.8 3.5 5.5',
  notifications: 'M6 16v-6a6 6 0 0 1 12 0v6l2 2H4zM10 21h4',
  telemetry: 'M3 12h4l3-8 4 16 3-8h4',
  images: 'm12 3 8 4.5v9L12 21l-8-4.5v-9zM4 7.5l8 4.5 8-4.5M12 12v9',
  muelle: circle(12, 5, 2) + 'M12 7v14M8 11h8M4 13c0 5 3.5 8 8 8s8-3 8-8',
  logout: 'M9 4H5v16h4M15 8l4 4-4 4M19 12H9',
};

@Component({
  selector: 'svg[appIcon]',
  host: {
    viewBox: '0 0 24 24',
    fill: 'none',
    stroke: 'currentColor',
    'stroke-width': '1.75',
    'stroke-linecap': 'round',
    'stroke-linejoin': 'round',
    'aria-hidden': 'true',
  },
  template: `<svg:path [attr.d]="path()" />`,
})
export class Icon {
  readonly appIcon = input.required<keyof typeof PATHS>();
  protected readonly path = computed(() => PATHS[this.appIcon()]);
}
