import { act, createElement } from 'react';
import { createRoot } from 'react-dom/client';
import { MemoryRouter } from 'react-router-dom';
import type { InternalAxiosRequestConfig } from 'axios';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';

vi.hoisted(() => {
  localStorage.setItem('RetroArr_api_key', 'key');
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
});
import apiClient, { Collection } from '../../api/client';
import CollectionPicker from '../CollectionPicker';
import CollectionGames from '../CollectionGames';
import Collections from '../../pages/Collections';

const library = [{ id: 1, title: 'Mario', platformName: 'NES' }, { id: 2, title: 'Mario Kart', platformName: 'SNES' }];
let rows: { id: number; name: string; games: { id: number; title: string }[] }[];
let calls: string[];
let root: ReturnType<typeof createRoot>;
let host: HTMLElement;

beforeEach(() => {
  rows = [{ id: 5, name: 'Picks', games: [{ id: 1, title: 'Mario' }] }];
  calls = [];
  // A small server: the dialogs must show what it holds after each change
  apiClient.defaults.adapter = async (config: InternalAxiosRequestConfig) => {
    const method = config.method!;
    const body = config.data ? JSON.parse(config.data) : null;
    const [, , id, , gameId] = config.url!.split('/');
    const row = rows.find(r => r.id === Number(id));
    if (method !== 'get') calls.push(`${method} ${config.url} ${config.data ?? ''}`.trim());
    let data: unknown = null;
    if (config.url === '/game/paged') data = { items: library, totalItems: library.length };
    else if (method === 'get') data = rows.map(r => ({ ...r, gameCount: r.games.length }));
    else if (method === 'delete') row!.games = row!.games.filter(g => g.id !== Number(gameId));
    else if (row) row.games.push(library.find(g => g.id === body.gameId)!);
    else rows.push(data = { id: 6, name: body.name, games: [] } as (typeof rows)[number]);
    return { data, status: 200, statusText: 'OK', headers: {}, config };
  };
  host = document.body.appendChild(document.createElement('div'));
  root = createRoot(host);
});
afterEach(async () => { await act(async () => root.unmount()); host.remove(); });

const type = (input: HTMLInputElement, text: string) => act(async () => {
  Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, text);
  input.dispatchEvent(new Event('input', { bubbles: true }));
});
const button = (text: string) => [...host.querySelectorAll('button')].find(b => b.textContent!.trim() === text || b.title === text)!;

it('adds a game to a collection, takes it out and creates a new one', async () => {
  await act(async () => root.render(createElement(CollectionPicker, { gameId: 2, gameTitle: 'Mario Kart', onClose: () => {} })));
  const box = () => host.querySelector<HTMLInputElement>('input[type=checkbox]')!;
  expect(box().checked).toBe(false);
  await act(async () => box().click());
  expect(box().checked).toBe(true);
  await act(async () => box().click());
  expect(box().checked).toBe(false);

  await type(host.querySelector<HTMLInputElement>('.collection-new input')!, ' Racing ');
  await act(async () => button('Create and add').click());
  expect(calls).toEqual([
    'post /collection/5/games {"gameId":2}',
    'delete /collection/5/games/2',
    'post /collection {"name":"Racing","color":"var(--ctp-mauve)"}',
    'post /collection/6/games {"gameId":2}',
  ]);
  expect([...host.querySelectorAll<HTMLInputElement>('input[type=checkbox]')].map(b => b.checked)).toEqual([false, true]);
});

it('adds and removes games on the Collections page', async () => {
  await act(async () => root.render(createElement(MemoryRouter, null, createElement(Collections))));
  await act(async () => button('Add games').click());
  const titles = (list: string) => [...host.querySelectorAll(`${list} a.collection-row-title`)].map(a => a.textContent);
  const members = '.modal .collection-rows:not(.collection-found)';
  expect(titles(members)).toEqual(['Mario']);

  await type(host.querySelector<HTMLInputElement>('.collection-search')!, 'mario');
  await act(() => new Promise<void>(done => { setTimeout(done, 350); }));
  const found = () => [...host.querySelectorAll('.collection-found .collection-row')].map(r => r.lastElementChild!.textContent!.trim());
  expect(titles('.collection-found')).toEqual(['Mario', 'Mario Kart']);
  expect(found()).toEqual(['In this collection', 'Add']);
  await act(async () => button('Add').click());
  expect(found()).toEqual(['In this collection', 'In this collection']);
  expect(titles(members)).toEqual(['Mario', 'Mario Kart']);

  await act(async () => button('Remove from collection').click());
  expect(titles(members)).toEqual(['Mario Kart']);
  expect(calls).toEqual(['post /collection/5/games {"gameId":2}', 'delete /collection/5/games/1']);
});

it('does not build the rows of all members again on each key typed', async () => {
  let built = 0;
  const member = { id: 1, get title() { built++; return 'Mario'; } };
  const collection = { id: 5, name: 'Picks', gameCount: 1, games: [member] } as unknown as Collection;
  await act(async () => root.render(createElement(MemoryRouter, null, createElement(CollectionGames, { collection, onChange: async () => {}, onClose: () => {} }))));
  expect(built).toBeGreaterThan(0);
  const before = built;
  await type(host.querySelector<HTMLInputElement>('.collection-search')!, 'm');
  expect(built).toBe(before);
});
