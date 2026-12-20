import { beforeEach, describe, expect, it, vi } from 'vitest';
import { invoke } from '@tauri-apps/api/core';
import type { ProviderSnapshot, StatusSnapshotNotification } from '../src/api';
import { StatusPanel } from '../src/status';

vi.mock('@tauri-apps/api/core', () => ({ invoke: vi.fn() }));
vi.mock('../src/api', () => ({ statusRefresh: vi.fn().mockResolvedValue(undefined) }));

function snapshot(state: ProviderSnapshot['state']): StatusSnapshotNotification {
  return {
    providers: ['github', 'ado', 'git'].map((provider) => ({
      provider,
      state,
      detail: null,
      pullRequests: [],
      issues: [],
      runs: [],
    })),
  };
}

describe('Status panel Keychain controls', () => {
  let host: HTMLElement;
  let panel: StatusPanel;
  const shell = vi.mocked(invoke);

  beforeEach(() => {
    shell.mockReset();
    host = document.createElement('div');
    panel = new StatusPanel(host);
  });

  function card(provider: string): HTMLElement {
    return [...host.querySelectorAll<HTMLElement>('section')].find(
      (section) => section.querySelector('.status-name')?.textContent === provider,
    )!;
  }

  function button(provider: string, label: string): HTMLButtonElement {
    return [...card(provider).querySelectorAll('button')].find(
      (element) => element.textContent === label,
    )!;
  }

  function status(provider: string): string | null | undefined {
    return card(provider).querySelector('[role=status]')?.textContent;
  }

  it('reads both provider cards and clears the selected credential while offline', async () => {
    const stored = new Set(['github', 'ado']);
    shell.mockImplementation(async (command, args) => {
      const provider = (args as { provider: string }).provider;
      if (command === 'credential_clear') {
        stored.delete(provider);
        return;
      }
      return { store: stored.has(provider) ? 'configured' : 'not-configured', retryClear: false };
    });
    panel.update(snapshot('error'));
    panel.toggle();
    expect(status('github')).toBe('Checking Keychain…');
    expect(button('github', 'Clear').disabled).toBe(true);
    await vi.waitFor(() => expect(status('ado')).toBe('Credential stored in Keychain'));
    expect(status('github')).toBe('Credential stored in Keychain');
    expect(card('git').querySelector('.status-token')).toBeNull();

    button('ado', 'Clear').click();
    await vi.waitFor(() => expect(status('ado')).toBe('No credential stored in Keychain'));
    expect(shell).toHaveBeenCalledWith('credential_clear', { provider: 'ado' });
    expect(button('ado', 'Clear').hidden).toBe(true);
    expect(status('github')).toBe('Credential stored in Keychain');
  });

  it('keeps Clear and Retry Clear available across missing and partial snapshots', async () => {
    let stored = true;
    let rejectDelivery!: (reason: Error) => void;
    let clearAttempts = 0;
    shell.mockImplementation(async (command, args) => {
      const provider = (args as { provider: string }).provider;
      if (command === 'credential_clear') {
        stored = false;
        if (++clearAttempts === 1) {
          await new Promise<void>((_resolve, reject) => {
            rejectDelivery = reject;
          });
        }
        return;
      }
      return {
        store: stored || provider === 'ado' ? 'configured' : 'not-configured',
        retryClear: provider === 'github' && clearAttempts === 1,
      };
    });
    panel.toggle();
    await vi.waitFor(() => expect(status('github')).toBe('Credential stored in Keychain'));
    expect(card('github').querySelector('.status-state')?.textContent).toBe(
      'Waiting for provider status…',
    );
    expect(button('ado', 'Clear').hidden).toBe(false);

    const clear = button('github', 'Clear');
    clear.click();
    expect(clear.disabled).toBe(true);
    const [, ado] = snapshot('error').providers;
    panel.update({ providers: [ado] });
    expect(button('github', 'Clear')).toBe(clear);
    expect(clear.disabled).toBe(true);
    expect(card('github').querySelector('.status-state')?.textContent).toBe(
      'Provider status unavailable',
    );

    rejectDelivery(new Error('private delivery details'));
    await vi.waitFor(() => expect(status('github')).toBe('No credential stored in Keychain'));
    expect(button('github', 'Retry Clear')).toBe(clear);
    expect(clear.hidden).toBe(false);
    expect(card('github').querySelector('[role=alert]')?.textContent).toContain(
      'Removal from the running app is unconfirmed.',
    );

    panel.update(snapshot('error'));
    expect([...host.querySelectorAll('.status-name')].map((node) => node.textContent)).toEqual([
      'github',
      'ado',
      'git',
    ]);
    expect(card('github').querySelector('.status-state')?.textContent).toBe('error');
    expect(button('github', 'Retry Clear')).toBe(clear);
    clear.click();
    await vi.waitFor(() => expect(button('github', 'Clear')?.hidden).toBe(true));
    expect(shell.mock.calls.filter(([command]) => command === 'credential_clear')).toEqual([
      ['credential_clear', { provider: 'github' }],
      ['credential_clear', { provider: 'github', retryDelivery: true }],
    ]);
    expect(button('ado', 'Clear').hidden).toBe(false);
  });

  it('masks and clears input and serializes save through a snapshot and reopen', async () => {
    let finishSave!: () => void;
    let stored = false;
    shell.mockImplementation(async (command) => {
      if (command === 'credential_save') {
        await new Promise<void>((resolve) => {
          finishSave = resolve;
        });
        stored = true;
        return;
      }
      return { store: stored ? 'configured' : 'not-configured', retryClear: false };
    });
    panel.update(snapshot('not-configured'));
    panel.toggle();
    await vi.waitFor(() => expect(status('github')).toBe('No credential stored in Keychain'));
    const field = card('github').querySelector('input')!;
    expect(field.type).toBe('password');
    field.value = 'synthetic-test-value';
    button('github', 'Save').click();
    expect(field.value).toBe('');
    expect(shell).toHaveBeenCalledWith('credential_save', {
      provider: 'github',
      token: 'synthetic-test-value',
    });

    panel.update(snapshot('auth-failed'));
    panel.toggle();
    panel.toggle();
    expect(button('github', 'Save').disabled).toBe(true);
    expect(
      shell.mock.calls.filter(
        ([command, args]) =>
          command === 'credential_status' && (args as { provider: string }).provider === 'github',
      ),
    ).toHaveLength(1);
    finishSave();
    await vi.waitFor(() => expect(status('github')).toBe('Credential stored in Keychain'));
    expect(button('github', 'Clear').disabled).toBe(false);
  });

  it('allows retrying a failed Clear after Keychain deletion, including after panel recreation', async () => {
    let stored = false;
    let clearAttempts = 0;
    shell.mockImplementation(async (command, args) => {
      const provider = (args as { provider: string }).provider;
      if (provider === 'ado') return { store: 'not-configured', retryClear: false };
      if (command === 'credential_save') {
        stored = true;
        throw new Error('private delivery details');
      }
      if (command === 'credential_clear') {
        stored = false;
        if (++clearAttempts <= 2) throw new Error('private delivery details');
        return;
      }
      return {
        store: stored ? 'configured' : 'not-configured',
        retryClear: clearAttempts > 0 && clearAttempts <= 2,
      };
    });
    panel.update(snapshot('not-configured'));
    panel.toggle();
    await vi.waitFor(() => expect(status('github')).toBe('No credential stored in Keychain'));
    card('github').querySelector('input')!.value = 'synthetic-test-value';
    button('github', 'Save').click();
    await vi.waitFor(() => expect(status('github')).toBe('Credential stored in Keychain'));
    expect(card('github').querySelector('[role=alert]')?.textContent).toBe('Save failed.');

    button('github', 'Clear').click();
    await vi.waitFor(() => expect(status('github')).toBe('No credential stored in Keychain'));
    expect(card('github').querySelector('[role=alert]')?.textContent).toBe(
      'Clear failed. Removal from the running app is unconfirmed.',
    );
    expect(host.textContent).not.toContain('private delivery details');
    expect(button('ado', 'Clear').hidden).toBe(true);

    host.replaceChildren();
    panel = new StatusPanel(host);
    panel.update(snapshot('error'));
    panel.toggle();
    await vi.waitFor(() => expect(status('github')).toBe('No credential stored in Keychain'));
    expect(button('github', 'Retry Clear').hidden).toBe(false);
    button('github', 'Retry Clear').click();
    await vi.waitFor(() => expect(button('github', 'Retry Clear').disabled).toBe(false));
    expect(card('github').querySelector('[role=alert]')?.textContent).toContain(
      'Removal from the running app is unconfirmed.',
    );
    button('github', 'Retry Clear').click();
    await vi.waitFor(() => expect(button('github', 'Clear')?.hidden).toBe(true));
    expect(shell.mock.calls.filter(([command]) => command === 'credential_clear')).toEqual([
      ['credential_clear', { provider: 'github' }],
      ['credential_clear', { provider: 'github', retryDelivery: true }],
      ['credential_clear', { provider: 'github', retryDelivery: true }],
    ]);
    expect(card('github').querySelector('[role=alert]')?.textContent).toBe('');
  });

  it('keeps a local retry after deletion fails and Keychain is unavailable', async () => {
    let attempts = 0;
    shell.mockImplementation(async (command) => {
      if (command === 'credential_clear') {
        if (++attempts === 1) throw new Error('Keychain deletion failed');
        return;
      }
      const store =
        attempts === 0 ? 'configured' : attempts === 1 ? 'store-unavailable' : 'not-configured';
      return { store, retryClear: false };
    });
    panel.toggle();
    await vi.waitFor(() => expect(status('github')).toBe('Credential stored in Keychain'));
    button('github', 'Clear').click();
    await vi.waitFor(() => expect(status('github')).toBe('Keychain unavailable'));
    expect(button('github', 'Retry Clear').hidden).toBe(false);
    button('github', 'Retry Clear').click();
    await vi.waitFor(() => expect(button('github', 'Clear')?.hidden).toBe(true));
    expect(shell.mock.calls.filter(([command]) => command === 'credential_clear')).toEqual([
      ['credential_clear', { provider: 'github' }],
      ['credential_clear', { provider: 'github' }],
    ]);
  });

  it.each([
    ['notStored', true],
    ['deliveryFailed', false],
    ['unknown', false],
  ] as const)('handles failed deletion followed by Save failure (%s)', async (failure, retry) => {
    let attempted = false;
    shell.mockImplementation(async (command, args) => {
      if (command === 'credential_clear') {
        attempted = true;
        throw new Error('Keychain unavailable');
      }
      if (command === 'credential_save') throw failure;
      const unavailable = attempted && (args as { provider: string }).provider === 'github';
      return { store: unavailable ? 'store-unavailable' : 'configured', retryClear: false };
    });
    panel.update(snapshot('auth-failed'));
    panel.toggle();
    await vi.waitFor(() => expect(status('github')).toBe('Credential stored in Keychain'));
    button('github', 'Clear').click();
    await vi.waitFor(() => expect(status('github')).toBe('Keychain unavailable'));
    expect(button('github', 'Retry Clear').hidden).toBe(false);
    card('github').querySelector('input')!.value = 'synthetic-replacement';
    button('github', 'Save').click();
    await vi.waitFor(() => expect(status('github')).toBe('Keychain unavailable'));
    const message = card('github').querySelector('[role=alert]')?.textContent;
    expect(message).toContain('Save failed.');
    expect(message?.includes('Removal from the running app is unconfirmed.')).toBe(retry);
    expect(button('github', retry ? 'Retry Clear' : 'Clear').hidden).toBe(!retry);
    expect(button('ado', 'Clear').hidden).toBe(false);
    expect(card('ado').querySelector('[role=alert]')?.textContent).toBe('');
  });

  it('retries delivery without deleting a saved replacement after a failed save delivery', async () => {
    let replacementSaved = false;
    let pendingDelivery = true;
    shell.mockImplementation(async (command) => {
      if (command === 'credential_save') {
        replacementSaved = true;
        throw new Error('sidecar delivery failed');
      }
      if (command === 'credential_clear') {
        pendingDelivery = false;
        return;
      }
      return {
        store: replacementSaved ? 'configured' : 'not-configured',
        retryClear: pendingDelivery,
      };
    });
    panel.toggle();
    await vi.waitFor(() => expect(button('github', 'Retry Clear')?.hidden).toBe(false));
    card('github').querySelector('input')!.value = 'synthetic-replacement';
    button('github', 'Save').click();
    await vi.waitFor(() => expect(status('github')).toBe('Credential stored in Keychain'));
    expect(card('github').querySelector('[role=alert]')?.textContent).toContain(
      'Save failed. The running app may still be using the previous credential.',
    );

    host.replaceChildren();
    panel = new StatusPanel(host);
    panel.toggle();
    await vi.waitFor(() => expect(status('github')).toBe('Credential stored in Keychain'));
    expect(card('github').querySelector('[role=alert]')?.textContent).toContain(
      'Retry Clear leaves the stored credential intact.',
    );
    button('github', 'Retry Clear').click();
    await vi.waitFor(() => expect(status('github')).toBe('Credential stored in Keychain'));
    expect(shell).toHaveBeenCalledWith('credential_clear', {
      provider: 'github',
      retryDelivery: true,
    });
    expect(button('github', 'Clear').hidden).toBe(false);
    expect(card('github').querySelector('[role=alert]')?.textContent).toBe('');
  });

  it('distinguishes a failed or unavailable Keychain read from an absent credential', async () => {
    shell
      .mockResolvedValueOnce({ store: 'store-unavailable', retryClear: false })
      .mockRejectedValueOnce(new Error('unavailable'));
    panel.update(snapshot('not-configured'));
    panel.toggle();
    await vi.waitFor(() => expect(status('ado')).toBe('Keychain unavailable'));
    expect(status('github')).toBe('Keychain unavailable');
    expect(button('github', 'Clear').hidden).toBe(true);
    expect(button('ado', 'Clear').hidden).toBe(true);
  });
});
