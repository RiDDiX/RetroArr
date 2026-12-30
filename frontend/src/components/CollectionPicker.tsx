import React, { useEffect, useState } from 'react';
import { collectionsApi, Collection, getErrorMessage } from '../api/client';
import { useTranslation } from '../i18n/translations';
import { Modal } from './ui';
import './CollectionPicker.css';

interface CollectionPickerProps {
  gameId: number;
  gameTitle: string;
  onClose: () => void;
}

// The collections of one game: a tick adds it, clearing it takes it out
const CollectionPicker: React.FC<CollectionPickerProps> = ({ gameId, gameTitle, onClose }) => {
  const { t } = useTranslation();
  const [collections, setCollections] = useState<Collection[] | null>(null);
  const [newName, setNewName] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const load = async () => setCollections((await collectionsApi.getAll()).data);

  useEffect(() => {
    load().catch(e => setError(getErrorMessage(e)));
  }, []);

  const run = async (change: () => Promise<unknown>) => {
    setBusy(true);
    setError(null);
    try {
      // Reload after a failure too: the collection may exist although adding the game failed
      try { await change(); } finally { await load(); }
    } catch (e) {
      setError(getErrorMessage(e));
    } finally {
      setBusy(false);
    }
  };

  const toggle = (collection: Collection, isIn: boolean) =>
    run(() => isIn ? collectionsApi.removeGame(collection.id, gameId) : collectionsApi.addGame(collection.id, gameId));

  const createAndAdd = (e: React.FormEvent) => {
    e.preventDefault();
    const name = newName.trim();
    if (!name || busy) return;
    run(async () => {
      const { data } = await collectionsApi.create({ name, color: 'var(--ctp-mauve)' });
      setNewName('');
      await collectionsApi.addGame(data.id, gameId);
    });
  };

  return (
    <Modal isOpen onClose={onClose} title={`${t('addToCollection')}: ${gameTitle}`} maxWidth="460px">
      {error && <p className="collection-error" role="alert">{error}</p>}
      {!collections && !error && <p className="collection-note">{t('loading')}</p>}
      {collections?.length === 0 && <p className="collection-note">{t('noCollections')}</p>}
      <div className="collection-rows">
        {collections?.map(collection => {
          const isIn = collection.games.some(g => g.id === gameId);
          return (
            <label key={collection.id} className="collection-row">
              <input type="checkbox" checked={isIn} disabled={busy} onChange={() => toggle(collection, isIn)} />
              <span className="collection-row-title">{collection.name}</span>
              <span className="collection-row-meta">{collection.gameCount}</span>
            </label>
          );
        })}
      </div>
      <form className="collection-new" onSubmit={createAndAdd}>
        <input
          type="text"
          value={newName}
          onChange={e => setNewName(e.target.value)}
          maxLength={100}
          placeholder={t('newCollectionName')}
          aria-label={t('newCollectionName')}
        />
        <button type="submit" className="btn-primary" disabled={busy || !newName.trim()}>{t('createAndAdd')}</button>
      </form>
    </Modal>
  );
};

export default CollectionPicker;
