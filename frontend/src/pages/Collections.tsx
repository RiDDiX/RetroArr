import React, { useState, useEffect } from 'react';
import { collectionsApi, Collection, getErrorMessage } from '../api/client';
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome';
import { 
  faFolder, 
  faPlus, 
  faEdit, 
  faTrash,
  faGamepad,
  faCheck
} from '@fortawesome/free-solid-svg-icons';
import { Modal } from '../components/ui';
import CollectionGames from '../components/CollectionGames';
import { useTranslation } from '../i18n/translations';
import './Collections.css';

const Collections: React.FC = () => {
  const { t } = useTranslation();
  const [collections, setCollections] = useState<Collection[]>([]);
  const [loading, setLoading] = useState(true);
  const [showCreateModal, setShowCreateModal] = useState(false);
  const [editingCollection, setEditingCollection] = useState<Collection | null>(null);
  const [openId, setOpenId] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [formData, setFormData] = useState({
    name: '',
    description: '',
    color: 'var(--ctp-mauve)'
  });

  useEffect(() => {
    loadCollections();
    // Debounced like Library: a scan fires this per batch
    let debounceTimer: ReturnType<typeof setTimeout> | null = null;
    const handleLibraryUpdate = () => {
      if (debounceTimer) clearTimeout(debounceTimer);
      debounceTimer = setTimeout(loadCollections, 2000);
    };
    window.addEventListener('LIBRARY_UPDATED_EVENT', handleLibraryUpdate);
    return () => {
      window.removeEventListener('LIBRARY_UPDATED_EVENT', handleLibraryUpdate);
      if (debounceTimer) clearTimeout(debounceTimer);
    };
  }, []);

  const loadCollections = async () => {
    try {
      const response = await collectionsApi.getAll();
      setCollections(response.data);
    } catch (error) {
      console.error('Failed to load collections:', error);
    } finally {
      setLoading(false);
    }
  };

  const handleCreate = async () => {
    if (!formData.name.trim()) return;

    setError(null);
    try {
      await collectionsApi.create(formData);
      loadCollections();
      setShowCreateModal(false);
      setFormData({ name: '', description: '', color: 'var(--ctp-mauve)' });
    } catch (e) {
      setError(getErrorMessage(e, 'Failed to create collection'));
    }
  };

  const handleUpdate = async () => {
    if (!editingCollection || !formData.name.trim()) return;

    setError(null);
    try {
      await collectionsApi.update(editingCollection.id, formData);
      loadCollections();
      setEditingCollection(null);
      setFormData({ name: '', description: '', color: 'var(--ctp-mauve)' });
    } catch (e) {
      setError(getErrorMessage(e, 'Failed to update collection'));
    }
  };

  const handleDelete = async (id: number) => {
    if (!window.confirm('Are you sure you want to delete this collection?')) return;

    setError(null);
    try {
      await collectionsApi.delete(id);
      loadCollections();
    } catch (e) {
      setError(getErrorMessage(e, 'Failed to delete collection'));
    }
  };

  const openEditModal = (collection: Collection) => {
    setError(null);
    setEditingCollection(collection);
    setFormData({
      name: collection.name,
      description: collection.description || '',
      color: collection.color || 'var(--ctp-mauve)'
    });
  };

  const openCreateModal = () => { setError(null); setShowCreateModal(true); };
  const closeModal = () => { setShowCreateModal(false); setEditingCollection(null); setError(null); };
  const modalOpen = showCreateModal || !!editingCollection;
  const openCollection = collections.find(c => c.id === openId);

  const colorOptions = [
    'var(--ctp-mauve)', 'var(--ctp-blue)', 'var(--ctp-green)', 'var(--ctp-yellow)', 
    'var(--ctp-peach)', 'var(--ctp-red)', 'var(--ctp-teal)', 'var(--ctp-sapphire)'
  ];

  if (loading) {
    return (
      <div className="collections-page">
        <div className="loading">Loading collections...</div>
      </div>
    );
  }

  return (
    <div className="collections-page">
      <div className="collections-header">
        <div className="header-left">
          <h1>
            <FontAwesomeIcon icon={faFolder} />
            Collections
          </h1>
          <span className="collection-count">{collections.length} collections</span>
        </div>
        <button 
          className="btn-create"
          onClick={openCreateModal}
        >
          <FontAwesomeIcon icon={faPlus} />
          New Collection
        </button>
      </div>

      {error && !modalOpen && <div className="alert alert-error">{error}</div>}

      <div className="collections-grid">
        {collections.map(collection => (
          <div 
            key={collection.id} 
            className="collection-card"
            style={{ '--collection-color': collection.color } as React.CSSProperties}
            onClick={() => setOpenId(collection.id)}
          >
            <div className="collection-cover">
              {collection.coverUrl ? (
                <img src={collection.coverUrl} alt={collection.name} />
              ) : (
                <div className="collection-cover-placeholder">
                  <FontAwesomeIcon icon={faFolder} />
                </div>
              )}
              <div className="collection-overlay">
                <button 
                  className="btn-icon"
                  onClick={(e) => { e.stopPropagation(); openEditModal(collection); }}
                >
                  <FontAwesomeIcon icon={faEdit} />
                </button>
                <button 
                  className="btn-icon danger"
                  onClick={(e) => { e.stopPropagation(); handleDelete(collection.id); }}
                >
                  <FontAwesomeIcon icon={faTrash} />
                </button>
              </div>
            </div>
            <div className="collection-info">
              <h3>{collection.name}</h3>
              {collection.description && (
                <p className="collection-description">{collection.description}</p>
              )}
              <div className="collection-meta">
                <FontAwesomeIcon icon={faGamepad} />
                <span>{collection.gameCount} games</span>
                <button
                  className="btn-secondary btn-add-games"
                  onClick={(e) => { e.stopPropagation(); setOpenId(collection.id); }}
                >
                  <FontAwesomeIcon icon={faPlus} />
                  {t('addGames')}
                </button>
              </div>
            </div>
            {/* Preview of games */}
            {collection.games.length > 0 && (
              <div className="collection-preview">
                {collection.games.slice(0, 4).map((game, idx) => (
                  <div key={game.id} className="preview-game" style={{ zIndex: 4 - idx }}>
                    {game.coverUrl ? (
                      <img src={game.coverUrl} alt={game.title} />
                    ) : (
                      <div className="preview-placeholder">?</div>
                    )}
                  </div>
                ))}
              </div>
            )}
          </div>
        ))}

        {/* Empty state */}
        {collections.length === 0 && (
          <div className="empty-state">
            <FontAwesomeIcon icon={faFolder} />
            <h3>No collections yet</h3>
            <p>Create your first collection to organize your games</p>
            <button onClick={openCreateModal}>
              <FontAwesomeIcon icon={faPlus} />
              Create Collection
            </button>
          </div>
        )}
      </div>

      {openCollection && (
        <CollectionGames collection={openCollection} onChange={loadCollections} onClose={() => setOpenId(null)} />
      )}

      {/* Create/Edit Modal */}
      <Modal
        isOpen={modalOpen}
        onClose={closeModal}
        title={editingCollection ? 'Edit Collection' : 'New Collection'}
        footer={
          <>
            <button className="btn-secondary" onClick={closeModal}>
              Cancel
            </button>
            <button 
              className="btn-primary"
              onClick={editingCollection ? handleUpdate : handleCreate}
              disabled={!formData.name.trim()}
            >
              {editingCollection ? 'Save Changes' : 'Create'}
            </button>
          </>
        }
      >
        {error && <div className="alert alert-error">{error}</div>}
        <div className="form-group">
          <label>Name</label>
          <input
            type="text"
            value={formData.name}
            onChange={(e) => setFormData({ ...formData, name: e.target.value })}
            maxLength={100}
            placeholder="My Collection"
            autoFocus
          />
        </div>
        <div className="form-group">
          <label>Description (optional)</label>
          <textarea
            value={formData.description}
            onChange={(e) => setFormData({ ...formData, description: e.target.value })}
            maxLength={500}
            placeholder="A brief description..."
            rows={3}
          />
        </div>
        <div className="form-group">
          <label>Color</label>
          <div className="color-picker">
            {colorOptions.map(color => (
              <button
                key={color}
                className={`color-option ${formData.color === color ? 'selected' : ''}`}
                style={{ backgroundColor: color }}
                onClick={() => setFormData({ ...formData, color })}
              >
                {formData.color === color && <FontAwesomeIcon icon={faCheck} />}
              </button>
            ))}
          </div>
        </div>
      </Modal>
    </div>
  );
};

export default Collections;
