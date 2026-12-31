import { icon } from './art.js';
import type { RidersFacts } from './facts.js';

type StringFactKey =
  | 'status' | 'problems' | 'position' | 'chase' | 'hostiles' | 'depth'
  | 'time' | 'worldTime' | 'notice' | 'action' | 'prompt' | 'exhibit'
  | 'summary' | 'ready' | 'haul' | 'bank';

export interface MountedHud {
  readonly element: HTMLDivElement;
  draw(facts: RidersFacts): void;
}

/** The in-view HUD: vitals, hands, numbered hotbar strip, the chase, the world's time, notices, prompts, and the run summary. */
export function mountHud(document: Document): MountedHud {
  const element = document.createElement('div');
  element.className = 'hud';
  element.innerHTML = `
    <header class="dev"><h1>Rusty Riders</h1><div class="status" data-fact="status"></div><div class="problems" data-fact="problems"></div>
      <div class="keys"><span><kbd>WASD</kbd>move</span><span><kbd>Shift</kbd>sprint</span><span><kbd>Space</kbd>jump</span><span><kbd>T</kbd>wait</span><span><kbd>R</kbd>reload</span><span><kbd>E</kbd>use</span><span><kbd>1–9</kbd>hotbar</span><span><kbd>I</kbd>pack</span><span><kbd>U</kbd>arrange</span><span><kbd>C</kbd>character</span><span><kbd>Esc</kbd>options</span><span><kbd>F</kbd>fly</span><span><kbd>\` / F2</kbd>dev</span><span><kbd>N B V G K</kbd>scenes</span></div><div class="position" data-fact="position"></div></header>
    <div class="banner redbar"><i class="orn rail"></i><i class="orn left"></i><i class="orn right"></i><div class="chase" data-fact="chase"></div><div class="line"><span class="hostiles" data-fact="hostiles"></span><span class="depth" data-fact="depth"></span></div></div>
    <div class="clock"><i class="orn ring"></i><div class="state" data-fact="time"></div><div class="world" data-fact="worldTime"></div></div>
    <div class="notice" data-fact="notice"></div>
    <div class="reticle"></div>
    <div class="action"><span data-fact="action"></span><div class="progress"><i></i></div></div>
    <div class="prompt chip" data-fact="prompt"></div>
    <output class="exhibit chip" data-fact="exhibit" aria-live="polite"></output>
    <div class="summary panel" data-fact="summary"></div>
    <div class="vitals">
      <i class="orn rail"></i><i class="orn corner"></i>
      <div class="health"><div class="bar"><i></i></div><span class="value"></span></div>
      <div class="tracks"></div>
      <div class="effects"></div>
    </div>
    <div class="hotbar framed">
      <div class="hand" data-hand><div class="socket"><i class="orn ring"></i></div><div class="name"></div><div class="load"></div><kbd>LMB</kbd></div>
      <div class="hand ready"><div class="socket"><i class="orn ring"></i></div><div class="name" data-fact="ready"></div><kbd>Q</kbd></div>
      <div class="strip" aria-label="Hotbar slots"></div>
      <div class="run"><div data-fact="haul"></div><div data-fact="bank"></div></div>
    </div>
`;

  const fields = [...element.querySelectorAll<HTMLElement>('[data-fact]')];
  const healthFill = element.querySelector<HTMLElement>('.health i')!;
  const healthValue = element.querySelector<HTMLElement>('.health .value')!;
  const tracks = element.querySelector<HTMLElement>('.tracks')!;
  const effects = element.querySelector<HTMLElement>('.effects')!;
  const clock = element.querySelector<HTMLElement>('.clock')!;
  const action = element.querySelector<HTMLElement>('.action')!;
  const progress = element.querySelector<HTMLElement>('.action i')!;
  const hand = element.querySelector<HTMLElement>('.hand[data-hand]')!;
  const handSocket = hand.querySelector<HTMLElement>('.socket')!;
  const handName = hand.querySelector<HTMLElement>('.name')!;
  const handLoad = hand.querySelector<HTMLElement>('.load')!;
  const ready = element.querySelector<HTMLElement>('.hand.ready')!;
  const readySocket = ready.querySelector<HTMLElement>('.socket')!;
  const strip = element.querySelector<HTMLElement>('.strip')!;
  let readyIcon: string | null = null;
  let handIcon: string | null = null;
  let stripKey = '';

  // A socket keeps its ring ornament; only the icon after it changes.
  const setIcon = (socket: HTMLElement, image: HTMLElement): void => {
    const ring = socket.firstElementChild;
    if (ring) socket.replaceChildren(ring, image);
    else socket.replaceChildren(image);
  };

  function draw(facts: RidersFacts): void {
    for (const field of fields) {
      const key = field.dataset.fact as StringFactKey | undefined;
      if (key) field.textContent = facts[key] ?? '';
    }
    const share = facts.healthMax > 0 ? Math.max(0, Math.min(1, facts.health / facts.healthMax)) : 0;
    healthFill.style.width = `${share * 100}%`;
    healthValue.textContent = `${facts.health} / ${facts.healthMax}`;

    tracks.replaceChildren(...(facts.tracks ?? []).map((track) => {
      const row = document.createElement('div');
      row.className = 'track';
      row.innerHTML = '<span class="label"></span><div class="bar"><i></i></div><span class="value"></span>';
      row.querySelector('.label')!.textContent = track.name;
      row.querySelector<HTMLElement>('i')!.style.width = `${track.max > 0 ? Math.min(1, track.value / track.max) * 100 : 0}%`;
      row.querySelector('.value')!.textContent = String(track.value);
      return row;
    }));

    effects.replaceChildren(...(facts.effects ?? []).map((effect) => {
      const chip = document.createElement('span');
      chip.className = 'effect';
      chip.textContent = `${effect.mark} ${effect.text}`;
      return chip;
    }));

    clock.toggleAttribute('data-held', facts.held === true);
    action.toggleAttribute('data-active', Boolean(facts.action));
    progress.style.width = `${Math.max(0, Math.min(1, facts.actionProgress ?? 0)) * 100}%`;

    if (facts.hand) {
      if (handIcon !== facts.hand.icon) {
        handIcon = facts.hand.icon;
        setIcon(handSocket, icon(document, handIcon));
      }
      handName.textContent = facts.hand.name;
      handLoad.textContent = facts.hand.size > 0 ? `${facts.hand.loaded}/${facts.hand.size}` : '';
      hand.toggleAttribute('data-acting', facts.hand.acting === true);
    }

    if (readyIcon !== facts.readyIcon) {
      readyIcon = facts.readyIcon;
      setIcon(readySocket, icon(document, readyIcon));
    }
    ready.toggleAttribute('data-empty', !facts.readyIcon);

    const populated = (facts.hotbarStrip ?? []).filter((slot) => slot.name !== '');
    const nextStripKey = JSON.stringify(populated);
    if (nextStripKey !== stripKey) {
      stripKey = nextStripKey;
      strip.replaceChildren(...populated.map((slot) => {
        const cell = document.createElement('div');
        cell.className = 'strip-slot';
        cell.toggleAttribute('data-active', slot.active);
        const key = document.createElement('kbd');
        key.textContent = String(slot.slot);
        cell.append(key, icon(document, slot.icon, 'icon'));
        if (slot.count > 1) {
          const count = document.createElement('span');
          count.className = 'strip-count';
          count.textContent = String(slot.count);
          cell.append(count);
        }
        cell.title = slot.name;
        return cell;
      }));
    }
  }

  return { element, draw };
}
