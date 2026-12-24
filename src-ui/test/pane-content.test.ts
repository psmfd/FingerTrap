import { readFileSync } from 'node:fs';
import { beforeEach, describe, expect, it, vi } from 'vitest';

// jsdom does not reliably provide requestAnimationFrame; markDirty's
// rAF-coalesced flush needs one.
globalThis.requestAnimationFrame ??= (cb: FrameRequestCallback): number =>
  setTimeout(() => cb(performance.now()), 0) as unknown as number;

vi.mock('../src/api', () => ({
  rpcExtensionUiResponse: vi.fn(() => Promise.resolve()),
  rpcSpawn: vi.fn(() => Promise.resolve({ piVersion: '0.84.2', capabilities: [] })),
  rpcKill: vi.fn(() => Promise.resolve()),
  rpcPrompt: vi.fn(() => Promise.resolve({ success: true })),
  rpcSteer: vi.fn(() => Promise.resolve({ success: true })),
  rpcFollowUp: vi.fn(() => Promise.resolve({ success: true })),
  rpcAbort: vi.fn(() => Promise.resolve({ success: true })),
  rpcGetState: vi.fn(() => Promise.resolve({ success: false })),
  rpcGetMessages: vi.fn(() => Promise.resolve({ success: false })),
  rpcGetSessionStats: vi.fn(() => Promise.resolve({ success: false })),
  rpcGetAvailableModels: vi.fn(() => Promise.resolve({ success: false })),
  rpcGetAvailableThinkingLevels: vi.fn(() => Promise.resolve({ success: false })),
  rpcSetModel: vi.fn(() => Promise.resolve({ success: true })),
  rpcSetThinkingLevel: vi.fn(() => Promise.resolve({ success: true })),
}));

import * as api from '../src/api';
import { RpcPaneContent } from '../src/pane-content';
import { PaneRegistry } from '../src/registry';

function event(eventType: string, payload: Record<string, unknown>, truncated = false) {
  return { sessionId: 's1', eventType, event: payload, truncated };
}

describe('RpcPaneContent extension UI routing', () => {
  let pane: RpcPaneContent;

  const overlayRoot = (): HTMLElement =>
    pane.container.querySelector<HTMLElement>('.ui-request-overlay')!;
  const overlayBody = (): HTMLElement =>
    pane.container.querySelector<HTMLElement>('.ui-request-body')!;

  beforeEach(() => {
    vi.clearAllMocks();
    pane = new RpcPaneContent('s1');
    document.body.appendChild(pane.container);
  });

  it('routes an interactive request to the overlay and answers on resolve', async () => {
    pane.appendEvent(
      event('extension_ui_request', {
        type: 'extension_ui_request',
        id: 'ui_1',
        method: 'confirm',
        title: 'guard: proceed?',
        message: 'really?',
      }),
    );

    expect(overlayRoot().hidden).toBe(false);
    overlayBody().dispatchEvent(new KeyboardEvent('keydown', { key: 'y', bubbles: true }));

    expect(api.rpcExtensionUiResponse).toHaveBeenCalledWith({
      sessionId: 's1',
      requestId: 'ui_1',
      confirmed: true,
    });
    // The decision survives as a transcript audit line after the modal
    // closes (the flush is rAF-coalesced, hence the wait).
    await vi.waitFor(() => {
      expect(pane.container.querySelector('.rpc-output')!.textContent).toContain(
        '[ui: confirm "guard: proceed?" → confirmed]',
      );
    });
    expect(overlayRoot().hidden).toBe(true);
  });

  it('auto-cancels a truncated interactive request via the marker identity', () => {
    pane.appendEvent(
      event(
        'extension_ui_request',
        {
          type: 'rpc_event_truncated',
          originalType: 'extension_ui_request',
          originalBytes: 9999999,
          originalId: 'ui_9',
          originalMethod: 'editor',
        },
        true,
      ),
    );

    expect(api.rpcExtensionUiResponse).toHaveBeenCalledWith({
      sessionId: 's1',
      requestId: 'ui_9',
      cancelled: true,
    });
    expect(overlayRoot().hidden).toBe(true);
  });

  it('auto-cancels a malformed interactive request that still carries an id', () => {
    pane.appendEvent(
      event('extension_ui_request', {
        type: 'extension_ui_request',
        id: 'ui_2',
        method: 'select',
        title: 'pick',
        options: [],
      }),
    );

    expect(api.rpcExtensionUiResponse).toHaveBeenCalledWith({
      sessionId: 's1',
      requestId: 'ui_2',
      cancelled: true,
    });
    expect(overlayRoot().hidden).toBe(true);
  });

  it('notify renders a system block with the wire severity', async () => {
    pane.appendEvent(
      event('extension_ui_request', {
        type: 'extension_ui_request',
        id: 'ui_3',
        method: 'notify',
        message: 'heads <b>up</b>',
        notifyType: 'warning',
      }),
    );

    await vi.waitFor(() => {
      expect(pane.container.querySelector('.t-system.t-warning')).not.toBeNull();
    });
    const block = pane.container.querySelector('.t-system.t-warning')!;
    expect(block.textContent).toBe('heads <b>up</b>');
    expect(block.querySelector('b')).toBeNull();
  });

  it('set_editor_text replaces the composer draft', () => {
    const draft = pane.container.querySelector<HTMLTextAreaElement>('.rpc-composer textarea')!;
    draft.value = 'typing…';

    pane.appendEvent(
      event('extension_ui_request', {
        type: 'extension_ui_request',
        id: 'ui_4',
        method: 'set_editor_text',
        text: 'pushed text',
      }),
    );

    expect(draft.value).toBe('pushed text');
  });

  it('setTitle invokes the onTitle callback for live tab rename (#133)', () => {
    const onTitle = vi.fn();
    pane.onTitle = onTitle;

    pane.appendEvent(
      event('extension_ui_request', {
        type: 'extension_ui_request',
        id: 'ui_t',
        method: 'setTitle',
        title: 'my session',
      }),
    );

    expect(onTitle).toHaveBeenCalledWith('my session');
  });

  it('setStatus and setWidget land in the keyed strips', () => {
    pane.appendEvent(
      event('extension_ui_request', {
        type: 'extension_ui_request',
        id: 'ui_5',
        method: 'setStatus',
        statusKey: 'guard',
        statusText: 'armed',
      }),
    );
    pane.appendEvent(
      event('extension_ui_request', {
        type: 'extension_ui_request',
        id: 'ui_6',
        method: 'setWidget',
        widgetKey: 'dash',
        widgetLines: ['ci: green'],
        widgetPlacement: 'aboveEditor',
      }),
    );

    expect(pane.container.querySelector('.strip-below .strip-status')!.textContent).toBe('armed');
    expect(pane.container.querySelector('.strip-above .strip-widget')!.textContent).toBe(
      'ci: green',
    );
  });

  it('dispose drops a pending dialog without answering it', () => {
    pane.appendEvent(
      event('extension_ui_request', {
        type: 'extension_ui_request',
        id: 'ui_7',
        method: 'confirm',
        title: 'pending',
        message: '',
      }),
    );
    expect(overlayRoot().hidden).toBe(false);

    pane.dispose();

    expect(overlayRoot().hidden).toBe(true);
    expect(api.rpcExtensionUiResponse).not.toHaveBeenCalled();
  });
});

describe('RpcPaneContent session resume (FT-2 slice 5)', () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it('threads sessionPath into rpcSpawn and seeds history from getMessages', async () => {
    vi.mocked(api.rpcGetMessages).mockResolvedValue({
      success: true,
      data: {
        messages: [
          { role: 'user', content: 'earlier question' },
          { role: 'assistant', content: [{ type: 'text', text: 'earlier answer' }] },
        ],
      },
    } as never);

    const pane = new RpcPaneContent('s1');
    document.body.appendChild(pane.container);
    await pane.open({ sessionPath: '/s/one.jsonl' });
    // seed() runs unawaited by design; flush the promise chain + the
    // rAF-coalesced view flush (shimmed onto setTimeout above).
    await new Promise((resolve) => setTimeout(resolve, 5));

    expect(api.rpcSpawn).toHaveBeenCalledWith({
      sessionId: 's1',
      cwd: undefined,
      sessionPath: '/s/one.jsonl',
    });
    expect(api.rpcGetMessages).toHaveBeenCalledWith({ sessionId: 's1' });
    // The transcript flush is rAF-coalesced — wait for it like the audit-line
    // test above does.
    await vi.waitFor(() => {
      expect(pane.container.textContent).toContain('earlier question');
      expect(pane.container.textContent).toContain('earlier answer');
    });
  });

  it('a fresh (non-resume) open never fetches history', async () => {
    const pane = new RpcPaneContent('s2');
    document.body.appendChild(pane.container);
    await pane.open({});
    await new Promise((resolve) => setTimeout(resolve, 5));

    expect(api.rpcGetMessages).not.toHaveBeenCalled();
  });
});

describe('RPC launch identity', () => {
  it('drains a final transcript event on the exited pane until replacement', async () => {
    const registry = new PaneRegistry(document.createElement('div'), vi.fn());
    const first = await registry.open({ kind: 'pi-rpc' });
    const sessionId = first.sessionId;
    registry.handleRpcEvent({
      ...event('message_start', {
        type: 'message_start',
        message: { role: 'assistant', content: [] },
      }),
      sessionId,
    });
    registry.handleRpcExit({ sessionId, exitCode: 0, stderrTail: '' });
    registry.handleRpcEvent({
      ...event('extension_ui_request', {
        type: 'extension_ui_request',
        id: 'late',
        method: 'confirm',
        title: 'Late request',
        message: 'Continue?',
      }),
      sessionId,
    });
    expect(first.content.container.querySelector<HTMLElement>('.ui-request-overlay')!.hidden).toBe(
      true,
    );
    const warning = {
      ...event('extension_ui_request', {
        type: 'extension_ui_request',
        method: 'notify',
        notifyType: 'warning',
        message: 'queued warning',
      }),
      sessionId,
    };
    registry.handleRpcEvent(warning);
    await vi.waitFor(() =>
      expect(first.content.container.querySelector('.t-warning')?.textContent).toBe(
        'queued warning',
      ),
    );
    const final = {
      ...event('message_end', {
        type: 'message_end',
        message: { role: 'assistant', content: [{ type: 'text', text: 'final reply' }] },
      }),
      sessionId,
    };
    registry.handleRpcEvent(final);
    await vi.waitFor(() => expect(first.content.container.textContent).toContain('final reply'));
    const old = vi.spyOn(first.content as RpcPaneContent, 'appendEvent');
    const current = await registry.replaceExitedRpc(first);
    const active = vi.spyOn(current.content as RpcPaneContent, 'appendEvent');
    registry.handleRpcEvent(final);
    registry.handleRpcEvent(warning);
    expect(old).not.toHaveBeenCalled();
    expect(active).not.toHaveBeenCalled();
    registry.close(sessionId);
  });

  it('rejects late events and exits across repeated replacements in one layout slot', async () => {
    vi.clearAllMocks();
    const host = document.body.appendChild(document.createElement('div'));
    const registry = new PaneRegistry(host, vi.fn());
    const first = await registry.open({ kind: 'pi-rpc' });
    const sibling = await registry.split('row', { kind: 'pi-rpc' });
    sibling.content.focus();
    const focused = document.activeElement;
    expect(sibling.content.container.contains(focused)).toBe(true);
    const tab = registry.tabs()[0].id;
    const sendExit = (sessionId: string) =>
      registry.handleRpcExit({ sessionId, exitCode: 1, stderrTail: 'retired child' });
    const sendEvent = (sessionId: string) =>
      registry.handleRpcEvent({ ...event('turn_start', { type: 'turn_start' }), sessionId });

    await expect(registry.replaceExitedRpc(first)).rejects.toThrow();
    sendExit(first.sessionId);
    const second = await registry.replaceExitedRpc(first);
    const secondId = vi.mocked(api.rpcSpawn).mock.calls.at(-1)![0].sessionId;
    expect(secondId).not.toBe(first.sessionId);
    sendExit(secondId);
    const current = await registry.replaceExitedRpc(second);
    const currentId = vi.mocked(api.rpcSpawn).mock.calls.at(-1)![0].sessionId;
    expect(new Set([first.sessionId, secondId, currentId]).size).toBe(3);
    expect(current.sessionId).toBe(first.sessionId);
    expect(registry.active()).toBe(sibling);
    expect(document.activeElement).toBe(focused);
    expect(registry.tabs()[0].id).toBe(tab);

    const append = vi.spyOn(current.content as RpcPaneContent, 'appendEvent');
    const notice = vi.spyOn(current.content, 'writeSystemMessage');
    for (const stale of [first.sessionId, secondId]) {
      sendEvent(stale);
      sendExit(stale);
    }
    expect(append).not.toHaveBeenCalled();
    expect(notice).not.toHaveBeenCalled();
    expect(current.state).toBe('running');
    sendEvent(currentId);
    expect(append).toHaveBeenCalledOnce();
    sendExit(currentId);
    sendExit(currentId);
    expect(append).toHaveBeenCalledOnce();
    expect(notice).toHaveBeenCalledTimes(2);
    expect(current.state).toBe('exited');
    await expect(registry.replaceExitedRpc(first)).rejects.toThrow();
    expect(sibling.state).toBe('running');
    registry.close(current.sessionId);
    expect(api.rpcKill).toHaveBeenCalledWith({ sessionId: currentId });
    registry.close(sibling.sessionId);
    host.remove();
  });
});

// Only the combined CI runner supplies this ephemeral sidecar trace.
const tracePath = process.env.FT_TEST_PANE_TRACE;
if (tracePath) {
  it('renders one recovered Pi turn after interrupted replacements', async () => {
    const trace = JSON.parse(readFileSync(tracePath, 'utf8'));
    const { writerExit, retiredExit, replacement, delayedEvent, messages } = trace;
    expect(delayedEvent.sessionId).toBe(writerExit.sessionId);
    expect(delayedEvent.eventType).toBe('message_start');
    expect(new Set([writerExit.sessionId, retiredExit.sessionId, replacement]).size).toBe(3);
    const registry = new PaneRegistry(document.createElement('div'), vi.fn());
    const uuid = vi.spyOn(crypto, 'randomUUID');
    try {
      uuid.mockReturnValueOnce(writerExit.sessionId);
      const writer = await registry.open({ kind: 'pi-rpc' });
      registry.handleRpcExit(writerExit);
      uuid.mockReturnValueOnce(retiredExit.sessionId);
      const retired = await registry.replaceExitedRpc(writer);
      registry.handleRpcExit(retiredExit);
      uuid.mockReturnValueOnce(replacement);
      vi.mocked(api.rpcGetMessages).mockResolvedValueOnce({
        success: true,
        data: { messages },
      } as never);
      const current = await registry.replaceExitedRpc(retired, {
        sessionPath: '/synthetic/fixture',
      });
      expect(current.rpcLaunchId).toBe(replacement);
      expect(api.rpcGetMessages).toHaveBeenCalledWith({ sessionId: replacement });
      const append = vi.spyOn(current.content as RpcPaneContent, 'appendEvent');
      registry.handleRpcEvent(delayedEvent);
      registry.handleRpcExit(writerExit);
      registry.handleRpcExit(retiredExit);
      expect(append).not.toHaveBeenCalled();
      expect(current.state).toBe('running');
      await vi.waitFor(() => {
        const text = current.content.container.textContent ?? '';
        expect(text.match(/Offline turn/g)).toHaveLength(1);
        expect(text.match(/Offline reply/g)).toHaveLength(1);
        expect(text).not.toContain('retired marker');
      });
      registry.close(current.sessionId);
    } finally {
      uuid.mockRestore();
    }
  });
}
