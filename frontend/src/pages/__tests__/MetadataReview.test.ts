import { act, createElement } from 'react';
import { createRoot } from 'react-dom/client';
import type { InternalAxiosRequestConfig } from 'axios';
import { expect, it, vi } from 'vitest';

vi.hoisted(() => {
  localStorage.setItem('RetroArr_api_key', 'key');
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
});
import apiClient from '../../api/client';
import MetadataReview from '../MetadataReview';

it('shows only the candidates of the game that is open', async () => {
  const item = (gameId: number) => ({ gameId, title: `Game ${gameId}`, platformId: 1, reviewReason: 'x', added: '' });
  const candidate = (title: string) => [{ igdbId: 1, title, alternativeNames: [], platforms: [], score: 1, source: 'IGDB' }];
  const replies: Record<string, { ok: (data: unknown) => void; fail: (e: Error) => void }> = {};
  apiClient.defaults.adapter = async (config: InternalAxiosRequestConfig) => {
    const data = config.url === '/metadata/review'
      ? [item(1), item(2), item(3)]
      : await new Promise((ok, fail) => { replies[config.url!.split('/')[3]] = { ok, fail }; });
    return { data, status: 200, statusText: 'OK', headers: {}, config };
  };
  const host = document.body.appendChild(document.createElement('div'));
  await act(async () => createRoot(host).render(createElement(MetadataReview)));
  const review = (row: number) => act(async () => { host.querySelectorAll<HTMLButtonElement>('.review-row .btn-review')[row].click(); });

  await review(0);
  await review(1);
  await review(2);
  await act(async () => replies['1'].ok(candidate('Match for 1')));
  expect(host.querySelector('.candidate-title')).toBeNull();
  expect(host.querySelector('.candidates-loading')).not.toBeNull();
  await act(async () => replies['2'].fail(new Error('late')));
  expect(host.querySelector('.review-error')).toBeNull();

  await act(async () => replies['3'].ok(candidate('Match for 3')));
  expect(host.querySelector('.candidate-title')!.textContent).toContain('Match for 3');

  // Closed while loading: the failure of a request nobody waits for is not shown
  await review(0);
  await act(async () => { host.querySelector<HTMLButtonElement>('.modal-close')!.click(); });
  await act(async () => replies['1'].fail(new Error('late')));
  expect(host.querySelector('.review-error')).toBeNull();
});
