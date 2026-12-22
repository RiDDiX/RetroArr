import { act, createElement } from 'react';
import { createRoot, type Root } from 'react-dom/client';
import axios, { AxiosError, type InternalAxiosRequestConfig } from 'axios';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';

vi.hoisted(() => {
  localStorage.setItem('RetroArr_api_key', 'stale');
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
});
import apiClient, { getApiKey } from '../../api/client';
import ApiKeyGate from '../ApiKeyGate';

let root: Root;
beforeEach(async () => {
  const host = document.body.appendChild(document.createElement('div'));
  root = createRoot(host);
  await act(async () => root.render(createElement(ApiKeyGate)));
});
afterEach(async () => {
  await act(async () => root.unmount());
  document.body.innerHTML = '';
});

const keyInput = () => document.querySelector<HTMLInputElement>('input[type="text"]');
const refuse = (config: InternalAxiosRequestConfig) => {
  throw new AxiosError('Unauthorized', 'ERR_BAD_REQUEST', config, null, {
    status: 401, statusText: 'Unauthorized', data: { error: 'Missing or invalid API key.' }, headers: { 'www-authenticate': 'ApiKey' }, config,
  });
};

it('opens when the server refuses the stored key, and a wrong pasted key does not close it', async () => {
  const get = vi.spyOn(axios, 'get').mockRejectedValue(new Error('not loopback'));
  apiClient.defaults.adapter = async (config) => refuse(config);
  expect(keyInput()).toBeNull();

  await act(async () => { await apiClient.get('/game/paged').catch(() => {}); });
  expect(getApiKey()).toBeNull();
  expect(keyInput()).not.toBeNull();

  const paste = async (key: string) => {
    const input = keyInput()!;
    await act(async () => {
      Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')!.set!.call(input, key);
      input.dispatchEvent(new Event('input', { bubbles: true }));
    });
    await act(async () => { document.querySelector<HTMLButtonElement>('button.btn-primary')!.click(); });
  };
  await paste('wrong');
  expect(getApiKey()).toBeNull();
  expect(keyInput()).not.toBeNull();

  get.mockResolvedValue({ data: {} });
  await paste('right');
  expect(getApiKey()).toBe('right');
  expect(keyInput()).toBeNull();
});
