import React, { useEffect, useState } from 'react';
import { collectionsApi, devicesApi, emulatorApi, getErrorMessage, Collection, SyncDevice } from '../../api/client';
import { formatDate } from '../../utils/date';
import { ConfirmDialog, Modal } from '../ui';
import '../CollectionPicker.css';
import './DevicesTab.css';

interface Props {
  language: string;
  t: (key: string) => string;
}

type Draft = { device: SyncDevice; name: string; collectionIds: number[]; biosFiles: string[] };

const toggled = <T,>(list: T[], item: T) => list.includes(item) ? list.filter(i => i !== item) : [...list, item];
const same = <T,>(a: T[], b: T[]) => a.length === b.length && a.every(i => b.includes(i));

const DevicesTab: React.FC<Props> = ({ t }) => {
  const [devices, setDevices] = useState<SyncDevice[] | null>(null);
  const [collections, setCollections] = useState<Collection[]>([]);
  const [bios, setBios] = useState<string[] | null>(null);
  const [newName, setNewName] = useState('');
  const [draft, setDraft] = useState<Draft | null>(null);
  const [pairing, setPairing] = useState<{ name: string; code: string; expiresAt: string } | null>(null);
  const [asking, setAsking] = useState<{ action: 'revoke' | 'delete'; device: SyncDevice } | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const load = async () => {
    const [list, all] = await Promise.all([devicesApi.getAll(), collectionsApi.getAll()]);
    setDevices(list.data);
    setCollections(all.data);
  };

  const run = async (change: () => Promise<unknown>) => {
    setBusy(true);
    setError(null);
    try {
      try { await change(); } finally { await load(); }
    } catch (e) {
      setError(getErrorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  useEffect(() => { run(async () => {}); }, []);

  const edit = (device: SyncDevice) => {
    setError(null);
    setDraft({ device, name: device.name, collectionIds: device.collectionIds, biosFiles: device.biosFiles });
    setBios(null);
    emulatorApi.listBios().then(r => setBios(r.data.files.filter(f => f.present).map(f => f.filename))).catch(e => setError(getErrorMessage(e)));
  };

  const add = (e: React.FormEvent) => {
    e.preventDefault();
    const name = newName.trim();
    if (!name || busy) return;
    run(async () => {
      const { data } = await devicesApi.create(name);
      setNewName('');
      edit(data);
    });
  };

  const save = (e: React.FormEvent) => {
    e.preventDefault();
    if (!draft || !draft.name.trim() || busy) return;
    const { device, name, collectionIds, biosFiles } = draft;
    run(async () => {
      // Only what was changed here: the rest may have been changed elsewhere meanwhile
      await devicesApi.update(device.id, {
        name: name === device.name ? undefined : name,
        // One that was deleted meanwhile has no checkbox any more
        collectionIds: same(collectionIds, device.collectionIds) ? undefined : collectionIds.filter(c => collections.some(x => x.id === c)),
        biosFiles: same(biosFiles, device.biosFiles) ? undefined : biosFiles,
      });
      setDraft(null);
    });
  };

  const pair = (device: SyncDevice) => run(async () => {
    const { data } = await devicesApi.createPairingCode(device.id);
    setPairing({ name: device.name, ...data });
  });

  const closePairing = () => {
    setPairing(null);
    run(async () => {});
  };

  const confirmed = () => {
    if (!asking) return;
    const { action, device } = asking;
    setAsking(null);
    run(() => action === 'revoke' ? devicesApi.revoke(device.id) : devicesApi.delete(device.id));
  };

  const names = (device: SyncDevice) => collections.filter(c => device.collectionIds.includes(c.id)).map(c => c.name).join(', ');
  // A released file that is gone from the server can still be taken back
  const biosChoices = [...new Set([...(bios ?? []), ...(draft?.biosFiles ?? [])])].sort((a, b) => a.localeCompare(b));

  return (
    <div className="settings-section" id="devices">
      <h2>{t('devices')}</h2>
      <p className="settings-description">{t('devicesDesc')}</p>

      {error && !draft && <p className="collection-error" role="alert">{error}</p>}

      <form className="device-add" onSubmit={add}>
        <div className="form-group">
          <label htmlFor="device-new-name">{t('deviceName')}</label>
          <input id="device-new-name" type="text" value={newName} maxLength={100} placeholder="Retroid Pocket 5" onChange={e => setNewName(e.target.value)} />
        </div>
        <button type="submit" className="btn-primary" disabled={busy || !newName.trim()}>{t('deviceAdd')}</button>
      </form>

      {!devices && !error && <p className="collection-note">{t('loading')}</p>}
      {devices?.length === 0 && <p className="collection-note">{t('devicesNone')}</p>}
      <ul className="device-list">
        {devices?.map(device => (
          <li key={device.id} className="device-row">
            <div className="device-info">
              <strong>{device.name}</strong>
              <span>{device.paired ? `${t('devicePaired')} (${formatDate(device.pairedAt)})` : t('deviceNotPaired')}</span>
              {device.pairingExpiresAt && <span>{t('deviceCodeOpen')} {formatDate(device.pairingExpiresAt)}</span>}
              <span>{t('deviceLastSeen')}: {formatDate(device.lastSeenAt) || t('deviceNeverSeen')}</span>
              <span>{t('collections')}: {names(device) || t('deviceNoCollections')}</span>
              {device.biosFiles.length > 0 && <span>BIOS: {device.biosFiles.join(', ')}</span>}
            </div>
            <div className="device-actions">
              <button type="button" className="btn-primary" disabled={busy} onClick={() => pair(device)}>{t('devicePair')}</button>
              <button type="button" className="btn-secondary" disabled={busy} onClick={() => edit(device)}>{t('edit')}</button>
              {(device.paired || device.pairingExpiresAt) && (
                <button type="button" className="btn-secondary" disabled={busy} onClick={() => setAsking({ action: 'revoke', device })}>{t('deviceRevoke')}</button>
              )}
              <button type="button" className="btn-danger" disabled={busy} onClick={() => setAsking({ action: 'delete', device })}>{t('delete')}</button>
            </div>
          </li>
        ))}
      </ul>
      {!!devices?.length && <p className="collection-note">{t('deviceLastSeenHint')}</p>}

      {draft && (
        <Modal isOpen onClose={() => setDraft(null)} title={t('deviceEdit')} maxWidth="520px">
          {error && <p className="collection-error" role="alert">{error}</p>}
          <form className="device-form" onSubmit={save}>
            <div className="form-group">
              <label htmlFor="device-name">{t('deviceName')}</label>
              <input id="device-name" type="text" value={draft.name} maxLength={100} onChange={e => setDraft({ ...draft, name: e.target.value })} />
            </div>
            <fieldset>
              <legend>{t('collections')}</legend>
              <p className="collection-note">{collections.length ? t('deviceCollectionsHint') : t('noCollections')}</p>
              <div className="collection-rows">
                {collections.map(c => (
                  <label key={c.id} className="collection-row">
                    <input type="checkbox" checked={draft.collectionIds.includes(c.id)} onChange={() => setDraft({ ...draft, collectionIds: toggled(draft.collectionIds, c.id) })} />
                    <span className="collection-row-title">{c.name}</span>
                    <span className="collection-row-meta">{c.gameCount}</span>
                  </label>
                ))}
              </div>
            </fieldset>
            <fieldset>
              <legend>{t('deviceBios')}</legend>
              {(bios || biosChoices.length > 0) && <p className="collection-note">{biosChoices.length ? t('deviceBiosHint') : t('deviceBiosNone')}</p>}
              {!bios && !error && <p className="collection-note">{t('loading')}</p>}
              <div className="collection-rows">
                {biosChoices.map(file => (
                  <label key={file} className="collection-row">
                    <input type="checkbox" checked={draft.biosFiles.includes(file)} onChange={() => setDraft({ ...draft, biosFiles: toggled(draft.biosFiles, file) })} />
                    <span className="collection-row-title">{file}</span>
                  </label>
                ))}
              </div>
            </fieldset>
            <div className="device-actions">
              <button type="button" className="btn-secondary" onClick={() => setDraft(null)}>{t('cancel')}</button>
              <button type="submit" className="btn-primary" disabled={busy || !draft.name.trim()}>{t('save')}</button>
            </div>
          </form>
        </Modal>
      )}

      {pairing && (
        <Modal isOpen onClose={closePairing} title={`${t('devicePair')}: ${pairing.name}`} maxWidth="480px">
          <p>{t('devicePairSteps')}</p>
          <dl className="device-pairing">
            <dt>{t('deviceServer')}</dt>
            <dd>{window.location.origin}</dd>
            <dt>{t('deviceCode')}</dt>
            <dd className="device-code">{pairing.code}</dd>
          </dl>
          <p>{t('deviceCodeExpires')} {formatDate(pairing.expiresAt)}</p>
          {window.location.protocol !== 'https:' && <p className="collection-error">{t('deviceNeedsHttps')}</p>}
        </Modal>
      )}

      <ConfirmDialog
        isOpen={asking !== null}
        title={asking?.device.name}
        message={asking?.action === 'delete' ? t('deviceConfirmDelete') : t('deviceConfirmRevoke')}
        confirmLabel={asking?.action === 'delete' ? t('delete') : t('deviceRevoke')}
        cancelLabel={t('cancel')}
        variant="danger"
        onConfirm={confirmed}
        onCancel={() => setAsking(null)}
      />
    </div>
  );
};

export default DevicesTab;
