import { act, createElement } from 'react';
import { createRoot } from 'react-dom/client';
import type { InternalAxiosRequestConfig } from 'axios';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';

vi.hoisted(() => {
  localStorage.setItem('RetroArr_api_key', 'key');
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
});
import apiClient, { SyncDevice } from '../../api/client';
import { t } from '../../i18n/translations';
import DevicesTab from '../settings/DevicesTab';

let rows: SyncDevice[];
let calls: string[];
let collections: { id: number; name: string; gameCount: number }[];
let biosFails: boolean;
let root: ReturnType<typeof createRoot>;
let host: HTMLElement;

beforeEach(async () => {
  rows = [];
  calls = [];
  collections = [{ id: 7, name: 'RP5 – Offline', gameCount: 2 }, { id: 8, name: 'TV', gameCount: 5 }];
  biosFails = false;
  // A small server: the tab must show what it holds after each change
  apiClient.defaults.adapter = async (config: InternalAxiosRequestConfig) => {
    const method = config.method!;
    const body = config.data ? JSON.parse(config.data) : null;
    const [, kind, id, action] = config.url!.split('/');
    const row = rows.find(r => r.id === Number(id));
    if (method !== 'get') calls.push(`${method} ${config.url} ${config.data ?? ''}`.trim());
    let data: unknown = null;
    if (kind === 'collection') data = collections;
    else if (kind === 'emulator' && biosFails) throw new Error('no answer');
    else if (kind === 'emulator') data = { files: [{ filename: 'scph5501.bin', present: true }, { filename: 'gba_bios.bin', present: false }] };
    else if (method === 'get') data = rows.map(r => ({ ...r }));
    else if (method === 'delete') rows = rows.filter(r => r !== row);
    else if (action === 'pairing-code') { row!.pairingExpiresAt = '2026-12-29T12:10:00Z'; data = { code: 'K7QF-M2XP', expiresAt: row!.pairingExpiresAt }; }
    else if (action === 'revoke') Object.assign(row!, { paired: false, pairedAt: null, pairingExpiresAt: null });
    else if (row) data = Object.assign(row, body);
    else rows.push(data = { id: 3, name: body.name, paired: false, collectionIds: [], biosFiles: [] } as SyncDevice);
    return { data, status: 200, statusText: 'OK', headers: {}, config };
  };
  host = document.body.appendChild(document.createElement('div'));
  root = createRoot(host);
  await act(async () => root.render(createElement(DevicesTab, { language: 'en', t: key => t(key as Parameters<typeof t>[0], 'en') })));
});
afterEach(async () => { await act(async () => root.unmount()); host.remove(); });

const type = (input: HTMLInputElement, text: string) => act(async () => {
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, text);
  input.dispatchEvent(new Event('input', { bubbles: true }));
});
const click = (text: string, within: ParentNode = host) =>
  act(async () => [...within.querySelectorAll<HTMLElement>('button, label')].find(b => b.textContent!.trim().startsWith(text))!.click());
const modal = () => host.querySelector('.modal')!;
const info = () => host.querySelector('.device-info')?.textContent;

it('adds a device, assigns a collection and a BIOS file and shows a pairing code once', async () => {
  await type(host.querySelector<HTMLInputElement>('#device-new-name')!, ' Retroid Pocket 5 ');
  await click('Add device');
  // Nothing is ticked before the user does it, and only files that are there can be
  expect([...modal().querySelectorAll<HTMLInputElement>('input[type=checkbox]')].map(b => b.checked)).toEqual([false, false, false]);
  await click('RP5', modal());
  await click('scph5501.bin', modal());
  await click('Save', modal());
  expect(host.querySelector('.modal')).toBeNull();
  expect(info()).toContain('Collections: RP5 – Offline');
  expect(info()).toContain('BIOS: scph5501.bin');
  expect(info()).toContain('Last contact: never');

  await click('Pair');
  expect(modal().textContent).toContain('K7QF-M2XP');
  expect(modal().textContent).toContain('only connects over HTTPS');
  await act(async () => modal().querySelector<HTMLElement>('.modal-close')!.click());
  expect(host.textContent).not.toContain('K7QF-M2XP');
  expect(info()).toContain('Not pairedCode open until');
  expect(calls).toEqual([
    'post /device {"name":"Retroid Pocket 5"}',
    'put /device/3 {"collectionIds":[7],"biosFiles":["scph5501.bin"]}',
    'post /device/3/pairing-code',
  ]);
});

it('asks before it revokes the access or deletes the device', async () => {
  rows = [{ id: 4, name: 'Odin', paired: true, pairedAt: '2026-12-01T00:00:00Z', lastSeenAt: '2026-12-02T00:00:00Z', collectionIds: [8], biosFiles: [] }];
  await act(async () => root.unmount());
  root = createRoot(host);
  await act(async () => root.render(createElement(DevicesTab, { language: 'en', t: key => t(key as Parameters<typeof t>[0], 'en') })));

  await click('Revoke access');
  await click('Cancel', modal());
  expect(calls).toEqual([]);
  await click('Revoke access');
  await click('Revoke access', modal());
  expect(info()).toContain('Not paired');
  // Without access or an open code there is nothing to revoke
  expect(host.textContent).not.toContain('Revoke access');

  await click('Delete');
  await click('Delete', modal());
  expect(calls).toEqual(['post /device/4/revoke', 'delete /device/4']);
  expect(host.textContent).toContain('No devices yet');
});

it('keeps the edit dialog usable when a collection is gone or the BIOS list fails', async () => {
  rows = [{ id: 4, name: 'Odin', paired: false, collectionIds: [7, 8], biosFiles: [] }];
  await act(async () => root.unmount());
  root = createRoot(host);
  await act(async () => root.render(createElement(DevicesTab, { language: 'en', t: key => t(key as Parameters<typeof t>[0], 'en') })));

  biosFails = true;
  await click('Edit');
  expect(modal().querySelector('[role=alert]')!.textContent).toContain('no answer');
  expect(modal().textContent).not.toContain('There are no BIOS files');
  await click('Cancel', modal());

  biosFails = false;
  collections = collections.slice(1);
  await click('Edit');
  expect(modal().textContent).toContain('scph5501.bin');
  await click('Save', modal());
  await click('Edit');
  await click('TV', modal());
  await click('Save', modal());
  expect(calls.at(-1)).toBe('put /device/4 {"collectionIds":[]}');
});

it('sends only what was changed, so a change made elsewhere meanwhile stays', async () => {
  rows = [{ id: 4, name: 'Odin', paired: false, collectionIds: [7, 8], biosFiles: ['scph5501.bin'] }];
  await act(async () => root.unmount());
  root = createRoot(host);
  await act(async () => root.render(createElement(DevicesTab, { language: 'en', t: key => t(key as Parameters<typeof t>[0], 'en') })));

  await click('Edit');
  Object.assign(rows[0], { collectionIds: [8], biosFiles: [] });
  await type(host.querySelector<HTMLInputElement>('#device-name')!, 'Odin 2');
  await click('Save', modal());
  expect(calls).toEqual(['put /device/4 {"name":"Odin 2"}']);
  expect(info()).toContain('Odin 2');
  expect(info()).toContain('Collections: TV');
});
