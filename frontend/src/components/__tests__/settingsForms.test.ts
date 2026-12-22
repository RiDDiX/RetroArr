import { act, createElement, type FunctionComponent } from 'react';
import { createRoot, type Root } from 'react-dom/client';
import type { InternalAxiosRequestConfig } from 'axios';
import { afterEach, describe, expect, it, vi } from 'vitest';

vi.hoisted(() => {
  localStorage.setItem('RetroArr_api_key', 'key');
  (globalThis as { IS_REACT_ACT_ENVIRONMENT?: boolean }).IS_REACT_ACT_ENVIRONMENT = true;
});
import apiClient from '../../api/client';
import ProxySettings from '../ProxySettings';
import LoggingTab from '../settings/LoggingTab';
import MonitorSettingsTab from '../settings/MonitorSettingsTab';
import WebhooksTab from '../settings/WebhooksTab';

type Tab = FunctionComponent<{ language: string; t: (key: string) => string }>;

let root: Root;
afterEach(async () => {
  await act(async () => root.unmount());
  document.body.innerHTML = '';
});

// Renders a tab against a server that answers GETs from `answers` (missing: 500) and records what is saved
async function render(tab: Tab, answers: Record<string, unknown>) {
  const saved: Record<string, unknown>[] = [];
  apiClient.defaults.adapter = async (config: InternalAxiosRequestConfig) => {
    if (config.method === 'get' && !(config.url! in answers)) throw new Error('unavailable');
    const data = config.method === 'get' ? answers[config.url!] : JSON.parse(config.data);
    if (config.method !== 'get') saved.push(data);
    return { data, status: 200, statusText: 'OK', headers: {}, config };
  };
  root = createRoot(document.body.appendChild(document.createElement('div')));
  await act(async () => root.render(createElement(tab, { language: 'en', t: (k: string) => k })));
  return saved;
}

async function setValue(input: HTMLInputElement | HTMLTextAreaElement, value: string) {
  await act(async () => {
    Object.getOwnPropertyDescriptor(Object.getPrototypeOf(input), 'value')!.set!.call(input, value);
    input.dispatchEvent(new Event('input', { bubbles: true }));
  });
}

const click = (text: string) => act(async () => {
  [...document.querySelectorAll('button')].find(b => b.textContent!.trim().toLowerCase() === text)!.click();
});

describe('comma lists', () => {
  const lists = { verifiedSources: ['one'], trustedReleaseGroups: ['one'], hackPatchTokens: ['one'] };
  const tabs: Array<[field: string, tab: Tab, answers: Record<string, unknown>, position: number]> = [
    ['verifiedSources', MonitorSettingsTab, { '/settings/monitor': lists }, 0],
    ['trustedReleaseGroups', MonitorSettingsTab, { '/settings/monitor': lists }, 1],
    ['hackPatchTokens', MonitorSettingsTab, { '/settings/monitor': lists }, 2],
    ['bypassList', ProxySettings, { '/settings/proxy': { enabled: true, bypassList: ['one'] } }, 0],
    ['redactHeaders', LoggingTab, { '/settings/logging': { settings: { redactHeaders: ['one'] }, logFiles: [] } }, 0],
  ];

  it.each(tabs)('%s can be typed key by key and is split when saved', async (field, tab, answers, position) => {
    const saved = await render(tab, answers);
    const input = [...document.querySelectorAll<HTMLInputElement>('input[type="text"]')].filter(i => i.value === 'one')[position];
    for (const key of ', two , three,') await setValue(input, input.value + key);
    expect(input.value).toBe('one, two , three,');
    await click('save');
    expect(saved[0][field]).toEqual(['one', 'two', 'three']);
  });
});

describe('webhooks', () => {
  const row = { id: 3, name: 'n', url: 'https://x', method: 'POST', events: 1, eventsList: [], enabled: true };
  const list = { '/webhook': [row], '/webhook/events': [] };

  it('an emptied template is cleared on the server, stored headers are left alone', async () => {
    const saved = await render(WebhooksTab, { ...list, '/webhook/3': { ...row, headers: '{"Authorization":"***"}', payloadTemplate: '{data}' } });
    await click('edit');
    const template = document.querySelector('textarea')!;
    expect(template.value).toBe('{data}');
    await setValue(template, '');
    await click('save');
    expect(saved[0].payloadTemplate).toBe('');
    expect(saved[0]).not.toHaveProperty('headers');
  });

  it('a webhook that could not be loaded is not opened with an empty template', async () => {
    await render(WebhooksTab, list);
    await click('edit');
    expect(document.querySelector<HTMLInputElement>('#webhook-name')!.value).toBe('');
    expect(document.querySelector('.alert-error')).not.toBeNull();
  });
});
