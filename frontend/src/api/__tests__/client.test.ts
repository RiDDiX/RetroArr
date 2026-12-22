import { beforeEach, describe, expect, it, vi } from 'vitest';
import axios, { AxiosError, AxiosHeaders, type AxiosAdapter, type InternalAxiosRequestConfig } from 'axios';

const KEY = 'RetroArr_api_key';

// client.ts keeps the key and the bootstrap promise in module state, so each test loads a fresh copy
async function load(bootstrapKey: string | null) {
  vi.resetModules();
  vi.restoreAllMocks();
  const get = vi.spyOn(axios, 'get').mockImplementation(async () => {
    if (!bootstrapKey) throw new Error('not loopback');
    return { data: { apiKey: bootstrapKey } };
  });
  const mod = await import('../client');
  return { ...mod, get };
}

function unauthorized(config: InternalAxiosRequestConfig, headers = { 'www-authenticate': 'ApiKey' }) {
  return new AxiosError('Unauthorized', 'ERR_BAD_REQUEST', config, null, {
    status: 401, statusText: 'Unauthorized', data: {}, headers, config,
  });
}

const sentKey = (config: InternalAxiosRequestConfig) => AxiosHeaders.from(config.headers).get('X-Api-Key') as string | undefined;

// A server that only takes `valid`; returns the keys it was sent
function serve(apiClient: { defaults: { adapter?: unknown } }, valid: string) {
  const seen: Array<string | undefined> = [];
  apiClient.defaults.adapter = (async (config: InternalAxiosRequestConfig) => {
    seen.push(sentKey(config));
    if (sentKey(config) !== valid) throw unauthorized(config);
    return { data: 'ok', status: 200, statusText: 'OK', headers: {}, config };
  }) as AxiosAdapter;
  return seen;
}

describe('api key storage', () => {
  beforeEach(() => localStorage.clear());

  it('round-trips through localStorage', async () => {
    const { getApiKey, setApiKey } = await load(null);
    expect(getApiKey()).toBeNull();
    setApiKey('abc');
    expect(getApiKey()).toBe('abc');
    expect(localStorage.getItem(KEY)).toBe('abc');
    setApiKey(null);
    expect(getApiKey()).toBeNull();
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('starts from a stored key', async () => {
    localStorage.setItem(KEY, 'stored');
    const { getApiKey } = await load(null);
    expect(getApiKey()).toBe('stored');
  });
});

describe('401 interceptor', () => {
  beforeEach(() => localStorage.clear());

  it('retries once with the bootstrapped key', async () => {
    localStorage.setItem(KEY, 'stale');
    const { default: apiClient, getApiKey } = await load('fresh');
    const seen = serve(apiClient, 'fresh');

    const resp = await apiClient.get('/x');

    expect(resp.data).toBe('ok');
    expect(seen).toEqual(['stale', 'fresh']);
    expect(getApiKey()).toBe('fresh');
  });

  it('drops a stored key the server refuses and says so', async () => {
    localStorage.setItem(KEY, 'stale');
    const { default: apiClient, getApiKey, get } = await load(null);
    const seen = serve(apiClient, 'rotated');
    const keys: Array<string | null> = [];
    const onChange = () => keys.push(getApiKey());
    window.addEventListener('RetroArr_apiKey_changed', onChange);

    await expect(apiClient.get('/x')).rejects.toMatchObject({ response: { status: 401 } });
    window.removeEventListener('RetroArr_apiKey_changed', onChange);

    expect(seen).toEqual(['stale']);
    expect(get).toHaveBeenCalledTimes(1);
    expect(keys).toEqual([null]);
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('keeps a newer key when an older one is refused late', async () => {
    localStorage.setItem(KEY, 'stale');
    const { default: apiClient, getApiKey, setApiKey } = await load(null);
    apiClient.defaults.adapter = (async (config: InternalAxiosRequestConfig) => {
      if (sentKey(config) !== 'pasted') {
        setApiKey('pasted'); // the user was faster than this answer
        throw unauthorized(config);
      }
      return { data: 'ok', status: 200, statusText: 'OK', headers: {}, config };
    }) as AxiosAdapter;

    expect((await apiClient.get('/x')).data).toBe('ok');
    expect(getApiKey()).toBe('pasted');
  });

  it('takes the key another tab stored instead of dropping it', async () => {
    localStorage.setItem(KEY, 'stale');
    const { default: apiClient, getApiKey } = await load(null);
    const seen = serve(apiClient, 'other-tab');
    localStorage.setItem(KEY, 'other-tab');

    expect((await apiClient.get('/x')).data).toBe('ok');
    expect(seen).toEqual(['stale', 'other-tab']);
    expect(getApiKey()).toBe('other-tab');
  });

  it('keeps the key on a 401 that is not the server\'s own', async () => {
    localStorage.setItem(KEY, 'good');
    const { default: apiClient, getApiKey } = await load(null);
    apiClient.defaults.adapter = (async (config: InternalAxiosRequestConfig) => {
      throw unauthorized(config, { 'www-authenticate': 'Basic' });
    }) as AxiosAdapter;

    await expect(apiClient.get('/x')).rejects.toMatchObject({ response: { status: 401 } });
    expect(getApiKey()).toBe('good');
  });

  it('gives up when no key can be bootstrapped, after one attempt', async () => {
    const { default: apiClient } = await load(null);
    let calls = 0;
    apiClient.defaults.adapter = (async (config: InternalAxiosRequestConfig) => {
      calls++;
      throw unauthorized(config);
    }) as AxiosAdapter;

    await expect(apiClient.get('/x')).rejects.toMatchObject({ response: { status: 401 } });
    expect(calls).toBe(1);
  });

  it('does not loop when the retry is refused too', async () => {
    const { default: apiClient } = await load('fresh');
    let calls = 0;
    apiClient.defaults.adapter = (async (config: InternalAxiosRequestConfig) => {
      calls++;
      throw unauthorized(config);
    }) as AxiosAdapter;

    await expect(apiClient.get('/x')).rejects.toMatchObject({ response: { status: 401 } });
    expect(calls).toBe(2);
  });
});
