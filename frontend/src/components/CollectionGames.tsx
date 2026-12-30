import React, { useEffect, useMemo, useState } from 'react';
import { Link } from 'react-router-dom';
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome';
import { faPlus, faTrash } from '@fortawesome/free-solid-svg-icons';
import { collectionsApi, gamesApi, Collection, GameListDto, PagedResult, getErrorMessage } from '../api/client';
import { useTranslation } from '../i18n/translations';
import { Modal } from './ui';
import './CollectionPicker.css';

interface CollectionGamesProps {
  collection: Collection;
  onChange: () => Promise<void>;
  onClose: () => void;
}

// The games of one collection, with a library search to add more
const CollectionGames: React.FC<CollectionGamesProps> = ({ collection, onChange, onClose }) => {
  const { t } = useTranslation();
  const [search, setSearch] = useState('');
  const [found, setFound] = useState<PagedResult<GameListDto> | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const term = search.trim();

  useEffect(() => {
    setFound(null);
    setError(null);
    if (!term) return;
    let current = true;
    const timer = setTimeout(() => {
      gamesApi.getPaged({ search: term, pageSize: 50 })
        .then(res => { if (current) setFound(res.data); })
        .catch(e => { if (current) setError(getErrorMessage(e)); });
    }, 300);
    return () => { current = false; clearTimeout(timer); };
  }, [term]);

  const run = async (change: Promise<unknown>) => {
    setBusy(true);
    setError(null);
    try {
      await change;
    } catch (e) {
      setError(getErrorMessage(e));
    }
    await onChange();
    setBusy(false);
  };

  const row = (game: { id: number; title: string; coverUrl?: string; year?: number }, platform: string | undefined, action: React.ReactNode) => (
    <div key={game.id} className="collection-row">
      {game.coverUrl ? <img src={game.coverUrl} alt="" loading="lazy" /> : <div className="collection-row-cover">?</div>}
      <Link className="collection-row-title" to={`/game/${game.id}`}>{game.title}</Link>
      <span className="collection-row-meta">{[platform, game.year || null].filter(Boolean).join(' · ')}</span>
      {action}
    </div>
  );

  // Kept while typing in the search: a collection can have thousands of games
  const members = useMemo(() => (
    <div className="collection-rows">
      {collection.games.length === 0 && <p className="collection-note">{t('collectionEmpty')}</p>}
      {collection.games.map(game => row(game, game.platform, (
        <button
          className="btn-secondary"
          disabled={busy}
          title={t('removeFromCollection')}
          aria-label={`${t('removeFromCollection')}: ${game.title}`}
          onClick={() => run(collectionsApi.removeGame(collection.id, game.id))}
        >
          <FontAwesomeIcon icon={faTrash} />
        </button>
      )))}
    </div>
  ), [collection, busy, t]);

  return (
    <Modal isOpen onClose={onClose} title={collection.name} maxWidth="640px">
      {error && <p className="collection-error" role="alert">{error}</p>}
      <input
        type="search"
        className="collection-search"
        value={search}
        onChange={e => setSearch(e.target.value)}
        placeholder={t('searchGamesToAdd')}
        aria-label={t('searchGamesToAdd')}
        autoFocus
      />
      {found && (
        <div className="collection-rows collection-found">
          {found.totalItems === 0 && <p className="collection-note">{t('noGamesFound')} &quot;{term}&quot;</p>}
          {found.items.map(game => row(game, game.platformName, collection.games.some(c => c.id === game.id) ? (
            <span className="collection-note">{t('inThisCollection')}</span>
          ) : (
            <button className="btn-secondary" disabled={busy} onClick={() => run(collectionsApi.addGame(collection.id, game.id))}>
              <FontAwesomeIcon icon={faPlus} /> {t('add')}
            </button>
          )))}
          {found.totalItems > found.items.length && <p className="collection-note">{found.items.length} / {found.totalItems}</p>}
        </div>
      )}
      <h4 className="collection-heading">{t('inThisCollection')} ({collection.gameCount})</h4>
      {members}
    </Modal>
  );
};

export default CollectionGames;
