import { mountHud } from './hud.js';
import { mountInventoryScreen } from './inventory-screen.js';
import { mountSheetScreen } from './sheet-screen.js';
import { mountMenuScreen } from './menu-screen.js';
import { createPauseFlow } from './pause.js';
import { createDeveloperShell } from './developer.js';

/**
 * Composition, navigation and focus only. The HUD, main menu and each screen own their markup and drawing; the Engine
 * owns the canvas, pointer lock, input delivery, lifecycle and projection transport, and the C# owners own all game
 * state. The product opens on the Main Menu (`facts.menu.open`), Esc opens/closes the menu in play, I and C pause for
 * the inventory/character screens, and ` / ~ (or F2) docks the Engine developer console/workbench without pausing play.
 */
const SCREEN_KEYS = { KeyI: 'inventory', KeyC: 'sheet' };
const DEVELOPER_KEYS = new Set(['Backquote', 'F2']);

export function mountProductUi(root, context) {
  const document = root.ownerDocument;
  const layer = document.createElement('section');
  layer.className = 'riders-ui';
  layer.innerHTML = `<link rel="stylesheet" href="${new URL('./riders.css', import.meta.url)}">`;
  layer.style.setProperty('--art', `url("${new URL('./art/', import.meta.url).href}")`);

  const hud = mountHud(document);
  hud.element.hidden = true;

  const screens = Object.fromEntries([
    mountInventoryScreen(document, context?.intents),
    mountSheetScreen(document),
  ].map(view => [view.name, view]));

  const claimMenu = data => {
    try {
      context?.intents?.claim('riders.menu', { kind: 'product-payload', contract: 'riders.menu.v1', data });
    } catch (error) {
      console.warn('menu claim refused', error);
    }
  };

  let screen = null;
  let menuOpen = true;
  let menuResumable = false;
  let enteringPlay = false;
  let enterTimer = null;
  let disposed = false;
  let latest = null;
  let mode = null;

  const needsCursor = () => menuOpen || screen !== null || developer.isOpen;
  const syncInteraction = (focus = false) => {
    if (disposed) return;
    const next = needsCursor() ? 'interface' : 'gameplay';
    const resuming = next === 'gameplay' && mode === 'interface';
    if (next !== mode) {
      mode = next;
      context?.ui?.setInteractionMode?.(next);
    }
    if (next === 'gameplay' && (focus || resuming)) context?.ui?.focusGameplay?.();
  };

  const enterPlayFromMenu = () => {
    // Request gameplay focus inside the user click gesture so browser pointer lock takes cleanly on the first click.
    enteringPlay = true;
    menuOpen = false;
    clearTimeout(enterTimer);
    enterTimer = setTimeout(() => { enteringPlay = false; }, 500);
    menuHost.hidden = true;
    hud.element.hidden = false;
    syncInteraction(true);
  };

  const menu = mountMenuScreen(document, {
    claim: claimMenu,
    onEnterPlay: enterPlayFromMenu,
    onOpenDeveloper: () => void toggleDeveloper(),
  });

  const menuHost = document.createElement('div');
  menuHost.className = 'foreground menu-foreground';
  menuHost.setAttribute('data-rusty-ui-interactive', '');
  menuHost.append(menu.element);

  const foreground = document.createElement('div');
  foreground.className = 'foreground';
  foreground.hidden = true;
  foreground.setAttribute('data-rusty-ui-interactive', '');
  foreground.append(...Object.values(screens).map(view => view.element));

  const developerHost = document.createElement('div');
  developerHost.className = 'developer-host';

  layer.append(hud.element, foreground, menuHost, developerHost);
  root.append(layer);

  const developer = createDeveloperShell(developerHost, {
    viewport: context?.viewport,
    onClose: () => syncInteraction(),
  });

  const toggleDeveloper = async () => {
    if (developer.isOpen) {
      developer.close();
      return;
    }
    if (disposed) return;
    mode = 'interface';
    context?.ui?.setInteractionMode?.('interface');
    await developer.open();
    syncInteraction();
  };

  const present = next => {
    for (const view of Object.values(screens)) view.leave();
    screen = next;
    foreground.hidden = next === null;
    for (const view of Object.values(screens)) view.element.hidden = view.name !== next;
    syncInteraction(next === null);
    if (next !== null) {
      if (latest) screens[next].draw(latest);
      screens[next].enter();
    }
  };

  const pause = createPauseFlow(context?.lifecycle, () => {});
  const show = async next => {
    if (disposed || pause.snapshot().pending) return;
    if (next === null) {
      if (await pause.resume() && !disposed) present(null);
    } else {
      present(next);
      await pause.pause();
    }
  };

  const typing = () => {
    const active = document.activeElement;
    if (!active) return false;
    const tag = active.tagName;
    return tag === 'INPUT' || tag === 'TEXTAREA' || active.isContentEditable === true;
  };

  const onKey = event => {
    if (event.ctrlKey || event.altKey || event.metaKey || event.repeat) return;
    if (DEVELOPER_KEYS.has(event.code) && (event.code !== 'Backquote' || !typing())) {
      event.preventDefault();
      event.stopPropagation();
      void toggleDeveloper();
      return;
    }
    if (event.code === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      if (developer.isOpen) {
        developer.close();
      } else if (screen !== null) {
        void show(null);
      } else if (menuOpen) {
        if (menuResumable) enterPlayFromMenu(), claimMenu({ action: 'resume' });
      } else {
        claimMenu({ action: 'openMenu' });
      }
      return;
    }
    if (menuOpen || developer.isOpen) return;
    const target = SCREEN_KEYS[event.code];
    if (target && (screen === null || screen === target)) {
      event.preventDefault();
      event.stopPropagation();
      void show(screen === target ? null : target);
    }
  };

  // In pointer-locked play, browsers spend Esc on releasing the pointer lock before keydown reaches the page.
  let pointerWasLocked = document.pointerLockElement !== null;
  const onPointerLockChange = () => {
    const locked = document.pointerLockElement !== null;
    if (pointerWasLocked && !locked && mode === 'gameplay' && !needsCursor() && !enteringPlay) {
      claimMenu({ action: 'openMenu' });
    }
    pointerWasLocked = locked;
  };

  let titleFont = '';
  const draw = envelope => {
    const facts = envelope?.value;
    if (disposed || facts === undefined || facts === null) return;
    latest = facts;
    if (facts.titleFont && facts.titleFont !== titleFont && typeof FontFace === 'function') {
      titleFont = facts.titleFont;
      new FontFace('Alagard', `url("${titleFont}")`).load().then(face => document.fonts.add(face), error => console.warn('title font', error));
    }
    if (facts.menu) {
      const serverMenuOpen = facts.menu.open === true;
      menuResumable = facts.menu.resumable === true;
      if (!serverMenuOpen && enteringPlay) {
        enteringPlay = false;
        clearTimeout(enterTimer);
      }
      if (!enteringPlay) {
        const changed = menuOpen !== serverMenuOpen;
        menuOpen = serverMenuOpen;
        menuHost.hidden = !menuOpen;
        hud.element.hidden = menuOpen && !menuResumable;
        if (changed) {
          if (menuOpen && screen !== null) void show(null);
          syncInteraction();
          if (menuOpen) menu.focusPrimary();
        }
      }
      menu.draw(facts);
    }
    hud.draw(facts);
    if (screen !== null) screens[screen].draw(facts);
  };

  syncInteraction();
  document.addEventListener('keydown', onKey, true);
  document.addEventListener('pointerlockchange', onPointerLockChange);
  const unsubscribe = context?.projection?.subscribe?.(draw);
  draw(context?.projection?.current?.());

  return Object.freeze({
    dispose() {
      disposed = true;
      clearTimeout(enterTimer);
      unsubscribe?.();
      pause.dispose();
      developer.dispose();
      document.removeEventListener('keydown', onKey, true);
      document.removeEventListener('pointerlockchange', onPointerLockChange);
      layer.remove();
    },
  });
}
