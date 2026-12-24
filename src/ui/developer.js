/**
 * The Engine developer shell, docked at the left beside play: Console first (opened with ` / ~ or F2, matching
 * rusty-dagger and rusty-wandering), plus the first-person workbench (the tunables panel over C# HeldWorkbench),
 * grip inspection views (`main-grip` and `off-grip`), scene tree and metrics. Offered only where the host runs its
 * debug service (`rusty dev --live-debug`); if unavailable, displays a clear dismissible notice instead of failing
 * silently. However it closes (its own Close, ` / ~, F2 or Esc), the motion viewer returns the hands to what they
 * hold and `onClose` restores interaction mode.
 *
 * Provenance: rusty-fptester `src/ui/developer.js` and rusty-dagger/rusty-wandering `Backquote` tabbed console model.
 */

/** Whether the Engine's debug service runs, asked through the Engine's own client (a streamed page or a window alike). */
export async function developerStatus(loadPanel = () => import('@rusty-engine/live-debug')) {
  try {
    const { createLiveDebugHttpTransport } = await loadPanel();
    const catalog = await createLiveDebugHttpTransport().catalog();
    return catalog.available === true ? null : 'the host serves no live-debug catalog';
  } catch (error) {
    return error instanceof Error ? error.message : 'live-debug service unreachable';
  }
}

export function createDeveloperShell(host, { viewport = null, onClose = () => {}, loadPanel = () => import('@rusty-engine/live-debug') } = {}) {
  let current = null;
  let notice = null;

  const clearNotice = () => {
    notice?.remove();
    notice = null;
  };

  const showNotice = text => {
    clearNotice();
    const box = host.ownerDocument.createElement('div');
    box.className = 'developer-error';
    box.setAttribute('role', 'alert');
    box.setAttribute('data-rusty-ui-interactive', '');
    const msg = host.ownerDocument.createElement('span');
    msg.textContent = text;
    const dismiss = host.ownerDocument.createElement('button');
    dismiss.type = 'button';
    dismiss.textContent = 'Dismiss';
    dismiss.addEventListener('click', () => { clearNotice(); onClose(); });
    box.append(msg, dismiss);
    host.append(box);
    notice = box;
  };

  const close = () => {
    clearNotice();
    const previous = current;
    current = null;
    if (!previous) return;
    previous.shell?.close();
    void previous.transport?.execute('riders.dev.motion.off').catch(() => {});
    onClose();
  };

  return {
    get isOpen() { return current !== null || notice !== null; },
    async open() {
      if (current) return;
      clearNotice();
      const refusal = await developerStatus(loadPanel);
      if (refusal !== null) {
        showNotice(`Developer console needs --live-debug (start with: rusty dev --live-debug). (${refusal})`);
        return;
      }
      const session = { shell: null, transport: null };
      current = session;
      try {
        const { mountDeveloperShell, createLiveDebugHttpTransport } = await loadPanel();
        if (current !== session) return;
        session.transport = createLiveDebugHttpTransport();
        session.shell = mountDeveloperShell(host, {
          side: 'left',
          presentation: 'tabs',
          transport: session.transport,
          onClose: () => { if (current === session) close(); },
          panels: [
            { kind: 'console' },
            { kind: 'tunables', title: 'Workbench' },
            ...(viewport ? [
              { kind: 'view', title: 'Main grip', options: { viewport, id: 'main', subject: 'target main-grip', framings: ['side', 'front', 'top', 'close'] } },
              { kind: 'view', title: 'Off grip', options: { viewport, id: 'off', subject: 'target off-grip', framings: ['side', 'front', 'top', 'close'] } }
            ] : []),
            { kind: 'scene' },
            { kind: 'metrics' }
          ]
        });
        await session.shell.open();
        if (current !== session) session.shell.close();
      } catch (error) {
        if (current !== session) return;
        current = null;
        showNotice(`Developer shell unavailable: ${error instanceof Error ? error.message : 'could not load the Engine panel'}`);
      }
    },
    close,
    dispose: close
  };
}
