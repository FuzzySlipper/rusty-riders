import type { RidersFacts } from './facts.js';

export interface MenuClaimPayload {
  readonly action: string;
  readonly rig?: string;
}

export interface MenuScreenCallbacks {
  readonly claim: (data: MenuClaimPayload) => void;
  readonly onEnterPlay: () => void;
  readonly onOpenOptions: () => void;
  readonly onOpenDeveloper: () => void;
}

export interface MountedMenuScreen {
  readonly element: HTMLElement;
  draw(facts: RidersFacts): void;
  focusPrimary(): void;
}

/**
 * Main and pause menu: shown on load so the player is not dropped straight into play, and reachable from the Engine
 * Options menu or Escape when appropriate. Offers Rift Run entry/resume, Engine Options (controls, look, interface),
 * plus Debug & Test destinations (Combat Range, Art Gallery, FP arm rig selector, and Developer Menu).
 */
export function mountMenuScreen(
  document: Document,
  { claim, onEnterPlay, onOpenOptions, onOpenDeveloper }: MenuScreenCallbacks,
): MountedMenuScreen {
  const element = document.createElement('section');
  element.className = 'screen panel menu-screen';
  element.setAttribute('role', 'dialog');
  element.setAttribute('aria-label', 'Main menu');
  element.innerHTML = `
    <i class="orn crest"></i>
    <div class="body">
      <h2>Rift Riders</h2>
      <p class="menu-subtitle" data-menu-status></p>
      <nav class="menu-actions" aria-label="Play">
        <button type="button" class="menu-btn primary" data-action="resume" hidden>Resume</button>
        <button type="button" class="menu-btn primary" data-action="play">Play Rift Run</button>
        <button type="button" class="menu-btn" data-action="restart" hidden>Restart Run</button>
        <button type="button" class="menu-btn" data-options>Options <small>controls, look &amp; video</small></button>
      </nav>
      <h3>Debug &amp; Test</h3>
      <div class="menu-debug">
        <button type="button" class="menu-btn" data-action="range">Combat Range <small>passive targets &amp; physics clutter</small></button>
        <button type="button" class="menu-btn" data-action="gallery">Art Gallery <small>converted combat assets</small></button>
        <label class="menu-field">
          <span>FP Arm Rig</span>
          <select name="armRig" data-arm-rig></select>
        </label>
        <button type="button" class="menu-btn" data-developer>Developer Menu <kbd>\`</kbd></button>
      </div>
      <div class="menu-footer-actions">
        <button type="button" class="menu-btn quiet" data-action="quit" hidden>Quit</button>
      </div>
      <footer data-menu-hint><kbd>\`</kbd> or <kbd>F2</kbd> developer menu · <kbd>Esc</kbd> options in play</footer>
    </div>`;

  const status = element.querySelector<HTMLElement>('[data-menu-status]')!;
  const resumeBtn = element.querySelector<HTMLButtonElement>('[data-action="resume"]')!;
  const playBtn = element.querySelector<HTMLButtonElement>('[data-action="play"]')!;
  const restartBtn = element.querySelector<HTMLButtonElement>('[data-action="restart"]')!;
  const optionsBtn = element.querySelector<HTMLButtonElement>('[data-options]')!;
  const rangeBtn = element.querySelector<HTMLButtonElement>('[data-action="range"]')!;
  const galleryBtn = element.querySelector<HTMLButtonElement>('[data-action="gallery"]')!;
  const quitBtn = element.querySelector<HTMLButtonElement>('[data-action="quit"]')!;
  const devBtn = element.querySelector<HTMLButtonElement>('[data-developer]')!;
  const rigSelect = element.querySelector<HTMLSelectElement>('[data-arm-rig]')!;
  const hint = element.querySelector<HTMLElement>('[data-menu-hint]')!;

  const enterAction = (action: string): void => {
    claim({ action });
    onEnterPlay();
  };

  resumeBtn.addEventListener('click', () => enterAction('resume'));
  playBtn.addEventListener('click', () => enterAction('play'));
  restartBtn.addEventListener('click', () => enterAction('restart'));
  optionsBtn.addEventListener('click', () => onOpenOptions());
  rangeBtn.addEventListener('click', () => enterAction('range'));
  galleryBtn.addEventListener('click', () => enterAction('gallery'));
  quitBtn.addEventListener('click', () => claim({ action: 'quit' }));
  devBtn.addEventListener('click', () => onOpenDeveloper());
  rigSelect.addEventListener('change', () => {
    if (rigSelect.value) claim({ action: 'armRig', rig: rigSelect.value });
  });

  let knownRigs = '';

  function draw(facts: RidersFacts): void {
    const menu = facts.menu;
    if (!menu) return;
    const resumable = menu.resumable === true;
    const scene = menu.scene ?? 'level';

    status.textContent = resumable
      ? (facts.status || (scene === 'range' ? 'Combat Range' : scene === 'gallery' ? 'Art Gallery' : 'Rift Run'))
      : 'Choose a mode or test scene';

    resumeBtn.hidden = !resumable;
    if (resumable) {
      resumeBtn.textContent = scene === 'range' ? 'Resume Combat Range'
        : scene === 'gallery' ? 'Resume Art Gallery'
        : 'Resume Rift Run';
    }
    playBtn.hidden = resumable && scene === 'level';
    playBtn.textContent = resumable ? 'Return to Rift Run' : 'Play Rift Run';
    playBtn.classList.toggle('primary', !resumable);
    restartBtn.hidden = !resumable;

    rangeBtn.toggleAttribute('data-current', resumable && scene === 'range');
    galleryBtn.toggleAttribute('data-current', resumable && scene === 'gallery');
    quitBtn.hidden = menu.canQuit !== true;

    const rigs = Array.isArray(menu.armRigs) ? menu.armRigs : [];
    const rigKey = rigs.join(',');
    if (rigKey !== knownRigs) {
      knownRigs = rigKey;
      rigSelect.replaceChildren(...rigs.map((id) => {
        const opt = document.createElement('option');
        opt.value = id;
        opt.textContent = id;
        return opt;
      }));
    }
    if (menu.armRig && rigSelect.value !== menu.armRig) rigSelect.value = menu.armRig;

    hint.innerHTML = resumable
      ? '<kbd>Esc</kbd> resume · <kbd>`</kbd> or <kbd>F2</kbd> developer menu'
      : '<kbd>`</kbd> or <kbd>F2</kbd> developer menu · <kbd>Esc</kbd> options in play';
  }

  return {
    element,
    draw,
    focusPrimary() {
      const target = !resumeBtn.hidden ? resumeBtn : playBtn;
      target?.focus();
    },
  };
}
