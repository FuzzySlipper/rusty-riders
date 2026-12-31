import { icon } from './art.js';
import type { RidersFacts } from './facts.js';

export interface MountedSheetScreen {
  readonly name: 'sheet';
  readonly element: HTMLElement;
  draw(facts: RidersFacts): void;
  enter(): void;
  leave(): void;
}

/** The character sheet: attributes, derived stats with what they are made of, and resistances by damage kind. */
export function mountSheetScreen(document: Document): MountedSheetScreen {
  const element = document.createElement('section');
  element.className = 'screen panel sheet-screen';
  element.setAttribute('aria-label', 'Character');
  element.innerHTML = `
    <i class="orn crest"></i>
    <div class="body">
    <h2>Rider</h2>
    <div class="columns">
      <div><h3>Attributes</h3><dl class="attributes"></dl><h3>Resistances</h3><div class="resistances"></div></div>
      <div><h3>Derived</h3><dl class="derived"></dl></div>
    </div>
    <footer><kbd>C</kbd> or <kbd>Esc</kbd> back to the rift</footer>
    </div>`;

  const attributesEl = element.querySelector<HTMLElement>('.attributes')!;
  const derivedEl = element.querySelector<HTMLElement>('.derived')!;
  const resistancesEl = element.querySelector<HTMLElement>('.resistances')!;

  const row = (name: string, value: string, detail?: string): DocumentFragment => {
    const fragment = document.createDocumentFragment();
    const term = document.createElement('dt');
    term.textContent = name;
    const description = document.createElement('dd');
    description.textContent = value;
    if (detail) {
      const small = document.createElement('small');
      small.textContent = detail;
      description.append(small);
    }
    fragment.append(term, description);
    return fragment;
  };

  const number = (value: number): string => (Math.round(value * 100) / 100).toString();

  function draw(facts: RidersFacts): void {
    const sheet = facts.sheet;
    if (!sheet) return;
    attributesEl.replaceChildren(...sheet.attributes.map((a) => row(a.name, number(a.value))));
    derivedEl.replaceChildren(...sheet.derived.map((d) => row(d.name, number(d.value), d.detail)));
    resistancesEl.replaceChildren(...sheet.resistances.map((r) => {
      const chip = document.createElement('div');
      chip.className = 'resistance';
      chip.append(icon(document, r.icon));
      const label = document.createElement('span');
      label.textContent = `${r.name} ${Math.round(r.value * 100)}%`;
      chip.append(label);
      return chip;
    }));
  }

  return { name: 'sheet', element, draw, enter() {}, leave() {} };
}
