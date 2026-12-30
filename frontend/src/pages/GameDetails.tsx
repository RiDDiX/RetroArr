import React, { useEffect, useState } from 'react';
import { useParams, Link, useLocation, useNavigate } from 'react-router-dom';
import apiClient, { getErrorMessage, isTimeoutError, isAxiosError, monitorApi } from '../api/client';
import { t, getLanguage, useTranslation } from '../i18n/translations';
import GameCorrectionModal from '../components/GameCorrectionModal';
import UninstallModal, { type DeletePlan } from '../components/UninstallModal';
import SwitchInstallerModal from '../components/SwitchInstallerModal';
import { Modal } from '../components/ui';
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome';
import { faSearch, faPen, faDownload, faGamepad, faMagnet, faSpinner, faSort, faSortUp, faSortDown, faArrowUp, faArrowDown, faTrash, faMicrochip, faPlay, faStar, faHeart, faTag, faStickyNote, faTrophy, faPlus, faTimes, faFile, faFolder, faFolderOpen, faCloudDownloadAlt, faCheck, faBookmark } from '@fortawesome/free-solid-svg-icons';
import EmulatorPlayer from '../components/EmulatorPlayer';
import ScoreCircle from '../components/ScoreCircle';
import RegionFlag from '../components/RegionFlag';
import ProtonDbBadge from '../components/ProtonDbBadge';
import MonitorPanel from '../components/MonitorPanel';
import CollectionPicker from '../components/CollectionPicker';
import { gogDownloadRows, type GogDownload } from '../utils/gogDownloads';
import './GameDetails.css';

interface Game {
  id: number;
  title: string;
  year: number;
  overview?: string;
  storyline?: string;
  images: {
    coverUrl?: string;
    backgroundUrl?: string;
    screenshots?: string[];
  };
  rating?: number;
  genres: string[];
  platform?: {
    id?: number;
    name: string;
    slug?: string;
  };
  platformId?: number;
  status: string | number;
  isInstallable?: boolean;
  availablePlatforms?: string[];
  steamId?: number;
  gogId?: string;
  path?: string;
  uninstallerPath?: string;
  canPlay?: boolean;
  region?: string;
  languages?: string;
  revision?: string;
  protonDbTier?: string;
  monitored?: boolean;
  preferredReleaseGroup?: string | null;
}

interface TorrentResult {
  title: string;
  guid: string;
  downloadUrl: string;
  magnetUrl: string;
  infoUrl: string;
  indexerId: number;
  indexerName?: string;
  indexer?: string; // Matches backend JSON
  indexerFlags: string[];
  size: number;
  seeders?: number;
  leechers?: number;
  totalPeers?: number;
  publishDate: string;
  age?: number;
  ageHours?: number;
  ageMinutes?: number;
  category: string;
  categoryName?: string;
  grabs?: number;
  protocol: string;
  languages: string[];
  quality: string;
  releaseGroup: string;
  source: string;
  container: string;
  codec: string;
  resolution: string;
  formattedSize: string;
  formattedAge: string;
  publishedAt?: string;
  pubDate?: string;
  provider: string; // Added provider field
  // Platform detection fields
  detectedPlatform?: string;
  platformFolder?: string;
  gogDownload?: GogDownload;
}

interface Platform {
  id: number;
  name: string;
  folder: string;
  slug: string;
  category: string;
}

interface GameTag {
  id: number;
  name: string;
  color?: string;
}

interface GameReview {
  userRating?: number;
  completionStatus?: string | number;
  notes?: string;
  isFavorite?: boolean;
  metacriticScore?: number;
  metacriticUrl?: string;
  openCriticScore?: number;
  openCriticUrl?: string;
}

interface GogDownloadResult extends Partial<TorrentResult> {
  isOwned?: boolean;
}

function sanitizeHtml(html: string): string {
  const allowed = ['p', 'br', 'b', 'i', 'em', 'strong', 'ul', 'ol', 'li'];
  const dropped = ['script', 'style', 'iframe', 'object', 'embed'];
  const doc = new DOMParser().parseFromString(html, 'text/html');
  // Allowlist: simple formatting without attributes stays, other tags are unwrapped to their content
  doc.body.querySelectorAll('*').forEach(el => {
    const tag = el.tagName.toLowerCase();
    if (allowed.includes(tag)) {
      for (const attr of Array.from(el.attributes)) el.removeAttribute(attr.name);
    } else if (dropped.includes(tag)) {
      el.remove();
    } else {
      el.replaceWith(...Array.from(el.childNodes));
    }
  });
  return doc.body.innerHTML;
}

const GameDetails: React.FC = () => {
  useTranslation(); // Subscribe to language changes
  const { id } = useParams<{ id: string }>();
  const location = useLocation();
  const navigate = useNavigate();
  const [game, setGame] = useState<Game | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [searching, setSearching] = useState(false);
  const [hasSearched, setHasSearched] = useState(false);
  const [monitorBusy, setMonitorBusy] = useState(false);
  const [results, setResults] = useState<TorrentResult[]>([]);
  const [searchDiagnostics, setSearchDiagnostics] = useState<{ providers: Array<{ name: string; status: string; count?: number; error?: string }>; diagnostics: { configured: boolean; message?: string }; queries?: string[]; categories?: number[] } | null>(null);
  const [customSearchQuery, setCustomSearchQuery] = useState<string>('');
  const [sortField, setSortField] = useState<keyof TorrentResult | null>('seeders');
  const [sortOrder, setSortOrder] = useState<'asc' | 'desc'>('desc');
  const [downloadingUrl, setDownloadingUrl] = useState<string | null>(null);
  const [notification, setNotification] = useState<{ message: string, type: 'success' | 'error' | 'info' } | null>(null);
  const [showCorrectionModal, setShowCorrectionModal] = useState(false);

  // Surfaces the backend 409 duplicate-title response with a choice of actions.
  const [conflict, setConflict] = useState<{
    message: string;
    otherGameId: number;
    otherGameTitle?: string;
    otherGamePath?: string;
    attemptedUpdates: Record<string, unknown>;
  } | null>(null);
  const [conflictBusy, setConflictBusy] = useState(false);
  const [showUninstallModal, setShowUninstallModal] = useState(false);
  const [showInstallWarning, setShowInstallWarning] = useState(false);
  const [showSwitchModal, setShowSwitchModal] = useState(false);
  const [activeTab, setActiveTab] = useState<'search' | 'files' | 'patches' | 'media' | 'none'>('search'); // 'search' by default to keep existing behavior? Or none? User said "Search Game" is one function. Let's make it toggleable.
  // Toggle search section visibility
  const [showEmulator, setShowEmulator] = useState(false);
  const [isWebPlayable, setIsWebPlayable] = useState(false);
  const [emulatorConfig, setEmulatorConfig] = useState<{
    romUrl: string;
    biosUrl?: string;
    core: string;
    // Set when the core cannot start the game without one of these files
    missingBios?: { files: string[]; directory: string } | null;
  } | null>(null);
  const [showCollections, setShowCollections] = useState(false);
  const [showMissingBios, setShowMissingBios] = useState(false);
  
  // Reviews, Notes, Tags state
  const [review, setReview] = useState<GameReview | null>(null);
  const [tags, setTags] = useState<GameTag[]>([]);
  const [allTags, setAllTags] = useState<GameTag[]>([]);
  const [showNotesEditor, setShowNotesEditor] = useState(false);
  const [editedNotes, setEditedNotes] = useState('');
  const [showTagPicker, setShowTagPicker] = useState(false);
  const [newTagName, setNewTagName] = useState('');
  
  // Game files state
  const [gameFiles, setGameFiles] = useState<Array<{ name: string; relativePath: string; fullPath: string; size: number; formattedSize: string; extension: string; lastModified: string; fileType?: string }>>([]);
  const [supplementaryFiles, setSupplementaryFiles] = useState<Array<{ name: string; relativePath: string; size: number; formattedSize: string; extension: string; fileType: string; version?: string; contentName?: string; titleId?: string; serial?: string }>>([]);
  const [fileCounts, setFileCounts] = useState<{ main: number; patches: number; dlc: number }>({ main: 0, patches: 0, dlc: 0 });
  const [resolvedPath, setResolvedPath] = useState<string | null>(null);
  const [folderExists, setFolderExists] = useState(false);
  const [creatingFolder, setCreatingFolder] = useState(false);
  const [gameFilesLoading, setGameFilesLoading] = useState(false);
  const [gameFilesTotalSize, setGameFilesTotalSize] = useState<string>('');
  const [gogGameDownloads, setGogGameDownloads] = useState<GogDownload[]>([]);
  const [gogDownloading, setGogDownloading] = useState<string | null>(null);

  // Rename state
  const [renamePreview, setRenamePreview] = useState<Array<{ id: string; type: string; sourcePath: string; targetPath: string; status: string; conflict: string | null }> | null>(null);
  const [renameLoading, setRenameLoading] = useState(false);
  const [renameApplying, setRenameApplying] = useState(false);
  const [renameResult, setRenameResult] = useState<{ applied: number; failed: number; skipped: number } | null>(null);

  // Supplementary rename state
  const [supRenamePreview, setSupRenamePreview] = useState<Array<{ gameFileId: number; fileType: string; version?: string; contentName?: string; currentFileName: string; newFileName: string; conflict: boolean; status: string }> | null>(null);
  const [supRenameLoading, setSupRenameLoading] = useState(false);
  const [supRenameApplying, setSupRenameApplying] = useState(false);
  const [supRenameResult, setSupRenameResult] = useState<{ applied: number; failed: number; skipped: number } | null>(null);

  // Local media state
  const [localImages, setLocalImages] = useState<Array<{ type: string; fileName: string; url: string }>>([]);
  const [localVideos, setLocalVideos] = useState<Array<{ type: string; fileName: string; url: string; size?: number }>>([]);
  const [localMediaLoading, setLocalMediaLoading] = useState(false);
  const [selectedLocalImage, setSelectedLocalImage] = useState<string | null>(null);

  // Patches state
  const [patchFiles, setPatchFiles] = useState<Array<{ name: string; relativePath: string; fullPath: string; size: number; formattedSize: string; extension: string; lastModified: string }>>([]);
  const [patchesFolder, setPatchesFolder] = useState<string | null>(null);
  const [patchesFolderExists, setPatchesFolderExists] = useState(false);
  const [patchesLoading, setPatchesLoading] = useState(false);
  const [patchesTotalSize, setPatchesTotalSize] = useState<string>('');
  const [creatingPatchesFolder, setCreatingPatchesFolder] = useState(false);

  // Platform selection for download
  const [showLinuxExport, setShowLinuxExport] = useState(false);
  const [selectedRunner, setSelectedRunner] = useState('auto');
  const [showPlatformModal, setShowPlatformModal] = useState(false);
  const [availablePlatforms, setAvailablePlatforms] = useState<Platform[]>([]);
  const [pendingDownload, setPendingDownload] = useState<{ url: string; protocol?: string; detectedPlatform?: string; platformFolder?: string; releaseTitle?: string } | null>(null);
  const [selectedPlatform, setSelectedPlatform] = useState<string>('');

  useEffect(() => {
    if (notification) {
      const timer = setTimeout(() => {
        setNotification(null);
      }, 3000);
      return () => clearTimeout(timer);
    }
  }, [notification]);

  const language = getLanguage();

  useEffect(() => {
    const loadGame = async () => {
      if (!id) return;
      try {
        const response = await apiClient.get(`/game/${id}`, { params: { lang: language } });
        setGame(response.data);
      } catch (err: unknown) {
        setError(getErrorMessage(err, t('error')));
      } finally {
        setLoading(false);
      }
    };

    loadGame();
  }, [id, language]);

  // Check if game is web-playable
  const checkWebPlayable = async () => {
    if (!id) return null;
    try {
      const response = await apiClient.get(`/emulator/${id}/playable`);
      setIsWebPlayable(response.data.playable);
      if (!response.data.playable) return null;
      // signed link: the emulator loads the ROM without the API key header
      const config = {
        romUrl: response.data.romUrl,
        biosUrl: response.data.biosUrl,
        core: response.data.core,
        missingBios: response.data.missingBios
      };
      setEmulatorConfig(config);
      return config;
    } catch {
      setIsWebPlayable(false);
      return null;
    }
  };

  useEffect(() => {
    checkWebPlayable();
  }, [id]);

  // Load available platforms for download selection
  useEffect(() => {
    const loadPlatforms = async () => {
      try {
        const response = await apiClient.get('/search/platforms');
        setAvailablePlatforms(response.data);
      } catch (err) {
        console.error('Failed to load platforms:', err);
      }
    };
    loadPlatforms();
  }, []);

  // Load review and tags
  useEffect(() => {
    const loadReviewAndTags = async () => {
      if (!id) return;
      try {
        const [reviewRes, tagsRes, allTagsRes] = await Promise.all([
          apiClient.get(`/review/game/${id}`),
          apiClient.get(`/tag/game/${id}`),
          apiClient.get('/tag')
        ]);
        setReview(reviewRes.data);
        setTags(tagsRes.data);
        setAllTags(allTagsRes.data);
      } catch (err) {
        console.error('Error loading review/tags:', err);
      }
    };
    loadReviewAndTags();
  }, [id]);

  // Load game files when files tab is activated
  useEffect(() => {
    const loadGameFiles = async () => {
      if (!id || activeTab !== 'files') return;
      setGameFilesLoading(true);
      try {
        const res = await apiClient.get(`/game/${id}/files`);
        setGameFiles(res.data.files || []);
        setSupplementaryFiles(res.data.supplementaryFiles || []);
        setFileCounts(res.data.counts || { main: 0, patches: 0, dlc: 0 });
        setResolvedPath(res.data.resolvedPath || null);
        setFolderExists(res.data.folderExists ?? false);
        setGameFilesTotalSize(res.data.totalSize || '');
      } catch (err) {
        console.error('Error loading game files:', err);
        setGameFiles([]);
        setSupplementaryFiles([]);
      } finally {
        setGameFilesLoading(false);
      }
    };
    loadGameFiles();
  }, [id, activeTab]);

  // Load GOG downloads when files tab is activated and game has gogId
  useEffect(() => {
    const loadGogDownloads = async () => {
      if (!id || !game?.gogId || activeTab !== 'files') return;
      try {
        const res = await apiClient.get(`/settings/gog/downloads/${game.gogId}`);
        if (res.data.success && res.data.downloads) {
          setGogGameDownloads(res.data.downloads);
        }
      } catch {
        setGogGameDownloads([]);
      }
    };
    loadGogDownloads();
  }, [id, game?.gogId, activeTab]);

  // Load patches when patches tab is activated
  useEffect(() => {
    const loadPatches = async () => {
      if (!id || activeTab !== 'patches') return;
      setPatchesLoading(true);
      try {
        const res = await apiClient.get(`/game/${id}/patches`);
        setPatchFiles(res.data.patches || []);
        setPatchesFolder(res.data.patchesFolder || null);
        setPatchesFolderExists(res.data.folderExists ?? false);
        setPatchesTotalSize(res.data.totalSize || '');
      } catch {
        setPatchFiles([]);
      } finally {
        setPatchesLoading(false);
      }
    };
    loadPatches();
  }, [id, activeTab]);

  // Load local media when media tab is activated
  useEffect(() => {
    const loadLocalMedia = async () => {
      if (!id || activeTab !== 'media') return;
      setLocalMediaLoading(true);
      try {
        // the item urls come back signed, <img>/<video> can't send the API key header
        const res = await apiClient.get(`/game/${id}/local-media`);
        setLocalImages(res.data.images || []);
        setLocalVideos(res.data.videos || []);
      } catch {
        setLocalImages([]);
        setLocalVideos([]);
      } finally {
        setLocalMediaLoading(false);
      }
    };
    loadLocalMedia();
  }, [id, activeTab]);

  const handleGogDownloadToFolder = async (manualUrl: string, fileName?: string, platform?: string) => {
    if (!id || gogDownloading) return;
    setGogDownloading(manualUrl);
    try {
      const res = await apiClient.post(`/game/${id}/gog-download`, { manualUrl, fileName, platform });
      if (res.data.success) {
        setNotification({ message: res.data.message || 'GOG download started', type: 'success' });
      } else {
        setNotification({ message: res.data.message || 'GOG download failed', type: 'error' });
      }
    } catch (err) {
      setNotification({ message: getErrorMessage(err, 'GOG download failed'), type: 'error' });
    } finally {
      setGogDownloading(null);
    }
  };

  const handleLinuxExport = async (kind: 'lutris' | 'steam-shortcut' | 'desktop-entry', extension: string) => {
    if (!game) return;
    setShowLinuxExport(false);
    try {
      // Fetched, not opened: a plain link can't send the API key header
      const res = await apiClient.get(`/linux/export/${kind}/${game.id}`, { responseType: 'blob' });
      const url = URL.createObjectURL(res.data as Blob);
      const a = document.createElement('a');
      a.href = url;
      a.download = `${game.title.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, '-').replace(/^-|-$/g, '') || 'game'}.${extension}`;
      a.click();
      URL.revokeObjectURL(url);
    } catch (err) {
      setNotification({ message: `${t('exportFailed')}: ${getErrorMessage(err)}`, type: 'error' });
    }
  };

  const handleDownloadFile = async (relativePath: string) => {
    // a plain link can't send the API key header, so ask for a signed one
    let url: string;
    try {
      const res = await apiClient.get<{ url: string }>(`/game/${id}/files/download-link`, { params: { path: relativePath } });
      url = res.data.url;
    } catch (err) {
      setNotification({ message: getErrorMessage(err, 'Download failed'), type: 'error' });
      return;
    }
    const a = document.createElement('a');
    a.href = url;
    a.download = relativePath.split('/').pop() || relativePath;
    document.body.appendChild(a);
    a.click();
    document.body.removeChild(a);
  };

  const handleCreateFolder = async () => {
    if (!id || creatingFolder) return;
    setCreatingFolder(true);
    try {
      const res = await apiClient.post(`/game/${id}/folder`);
      setNotification({ message: res.data.message || 'Folder created', type: 'success' });
      setResolvedPath(res.data.path || resolvedPath);
      setFolderExists(true);
      // Reload files
      const filesRes = await apiClient.get(`/game/${id}/files`);
      setGameFiles(filesRes.data.files || []);
      setResolvedPath(filesRes.data.resolvedPath || null);
      setFolderExists(filesRes.data.folderExists ?? false);
      setGameFilesTotalSize(filesRes.data.totalSize || '');
    } catch (err) {
      console.error('Error creating folder:', err);
      setNotification({ message: getErrorMessage(err, 'Failed to create game folder'), type: 'error' });
    } finally {
      setCreatingFolder(false);
    }
  };

  const handleCreatePatchesFolder = async () => {
    if (!id || creatingPatchesFolder) return;
    setCreatingPatchesFolder(true);
    try {
      const res = await apiClient.post(`/game/${id}/patches/folder`);
      setNotification({ message: res.data.message || 'Patches folder created', type: 'success' });
      setPatchesFolderExists(true);
      setPatchesFolder(res.data.path || patchesFolder);
    } catch (err) {
      console.error('Error creating patches folder:', err);
      setNotification({ message: getErrorMessage(err, 'Failed to create patches folder'), type: 'error' });
    } finally {
      setCreatingPatchesFolder(false);
    }
  };

  const getFileIcon = (ext: string) => {
    const archiveExts = ['.zip', '.rar', '.7z', '.tar', '.gz'];
    const folderLike = ['.iso', '.bin', '.img'];
    if (archiveExts.includes(ext.toLowerCase())) return faFolder;
    if (folderLike.includes(ext.toLowerCase())) return faFolderOpen;
    return faFile;
  };

  const handleSaveNotes = async () => {
    if (!id) return;
    try {
      await apiClient.post(`/review/game/${id}`, { notes: editedNotes });
      setReview({ ...review, notes: editedNotes });
      setShowNotesEditor(false);
      setNotification({ message: t('notesSaved') || 'Notes saved', type: 'success' });
    } catch {
      setNotification({ message: t('error'), type: 'error' });
    }
  };

  const handleToggleFavorite = async () => {
    if (!id) return;
    try {
      const res = await apiClient.post(`/review/game/${id}/favorite`);
      setReview({ ...review, isFavorite: res.data.isFavorite });
    } catch (err) {
      console.error('Error toggling favorite:', err);
    }
  };

  const handleSetRating = async (rating: number) => {
    if (!id) return;
    try {
      await apiClient.post(`/review/game/${id}`, { userRating: rating });
      setReview({ ...review, userRating: rating });
    } catch (err) {
      console.error('Error setting rating:', err);
    }
  };

  const handleSetCompletionStatus = async (status: number) => {
    if (!id) return;
    try {
      await apiClient.post(`/review/game/${id}`, { completionStatus: status });
      setReview({ ...review, completionStatus: status });
    } catch (err) {
      console.error('Error setting status:', err);
    }
  };

  const handleAddTag = async (tagId?: number, tagName?: string) => {
    if (!id) return;
    try {
      await apiClient.post(`/tag/game/${id}`, { tagId, tagName: tagName });
      const tagsRes = await apiClient.get(`/tag/game/${id}`);
      setTags(tagsRes.data);
      const allTagsRes = await apiClient.get('/tag');
      setAllTags(allTagsRes.data);
      setNewTagName('');
      setShowTagPicker(false);
    } catch (err: unknown) {
      setNotification({ message: getErrorMessage(err, 'Error adding tag'), type: 'error' });
    }
  };

  const handleRemoveTag = async (tagId: number) => {
    if (!id) return;
    try {
      await apiClient.delete(`/tag/game/${id}/${tagId}`);
      setTags(tags.filter(t => t.id !== tagId));
    } catch (err) {
      console.error('Error removing tag:', err);
    }
  };

  const handlePlayInBrowser = async () => {
    // The file may have been added since the page was opened
    const config = emulatorConfig?.missingBios ? await checkWebPlayable() : emulatorConfig;
    if (config?.missingBios) {
      setShowMissingBios(true);
    } else if (config) {
      setShowEmulator(true);
    }
  };

  const handleSort = (field: keyof TorrentResult) => {
    if (sortField === field) {
      setSortOrder(sortOrder === 'asc' ? 'desc' : 'asc');
    } else {
      setSortField(field);
      setSortOrder('desc');
    }
  };

  // Open platform selection modal before download
  const handleDownloadWithPlatform = (url: string, protocol?: string, detectedPlatform?: string, platformFolder?: string, releaseTitle?: string) => {
    setPendingDownload({ url, protocol, detectedPlatform, platformFolder, releaseTitle });
    // Only preselect a folder the select can show ('unknown', 'mobile' and disabled platforms are not options),
    // otherwise the select displays one platform while the download is filed under another
    const gameFolder = availablePlatforms.find(p => p.id === game?.platformId)?.folder;
    setSelectedPlatform(platformFolder && availablePlatforms.some(p => p.folder === platformFolder) ? platformFolder : gameFolder || '');
    setShowPlatformModal(true);
  };

  // Warns when the chosen folder is not the game's own platform (or that platform is not selectable):
  // the import then lands in a separate game entry
  const otherPlatformHint = (folder: string): string | null => {
    const gameFolder = availablePlatforms.find(p => p.id === game?.platformId)?.folder;
    if (!folder || folder === gameFolder) return null;
    const name = availablePlatforms.find(p => p.folder === folder)?.name || folder;
    return t('downloadOtherPlatformHint').replace('{platform}', name);
  };

  // Confirm download with selected platform
  const confirmDownload = async () => {
    if (!pendingDownload || !selectedPlatform || downloadingUrl) return;

    setShowPlatformModal(false);
    setDownloadingUrl(pendingDownload.url);
    
    try {
      const response = await apiClient.post('/downloadclient/add', {
        url: pendingDownload.url,
        protocol: pendingDownload.protocol,
        platformFolder: selectedPlatform,
        gameId: game?.id,
        releaseTitle: pendingDownload.releaseTitle
      });
      setNotification({ message: response.data.message || t('downloadStarted'), type: 'success' });
    } catch (error: unknown) {
      console.error('Download failed:', error);
      setNotification({ message: getErrorMessage(error, t('failedToDownload')), type: 'error' });
    } finally {
      setDownloadingUrl(null);
      setPendingDownload(null);
    }
  };

  const sortedResults = [...results].sort((a, b) => {
    if (!sortField) return 0;

    const aValue = a[sortField];
    const bValue = b[sortField];

    // Handle nulls
    if (aValue === undefined || aValue === null) return 1;
    if (bValue === undefined || bValue === null) return -1;

    if (typeof aValue === 'string' && typeof bValue === 'string') {
      return sortOrder === 'asc'
        ? aValue.localeCompare(bValue)
        : bValue.localeCompare(aValue);
    }

    if (typeof aValue === 'number' && typeof bValue === 'number') {
      return sortOrder === 'asc' ? aValue - bValue : bValue - aValue;
    }

    return 0;
  });

  const getSortIcon = (field: keyof TorrentResult) => {
    if (sortField !== field) return <FontAwesomeIcon icon={faSort} style={{ opacity: 0.3, marginLeft: '5px' }} />;
    return sortOrder === 'asc' ? <FontAwesomeIcon icon={faSortUp} style={{ marginLeft: '5px' }} /> : <FontAwesomeIcon icon={faSortDown} style={{ marginLeft: '5px' }} />;
  };

  const getSeedersClass = (seeders?: number) => {
    if (!seeders || seeders === 0) return 'danger';
    if (seeders > 50) return 'excellent';
    if (seeders > 10) return 'good';
    return 'warning';
  };

  // Platform column and row color follow the backend detector, checked against the game's own platform folder.
  // A folder the download dialog cannot offer stays neutral, the dialog then preselects the game's folder
  const getResultPlatform = (result: TorrentResult) => {
    const folder = result.platformFolder && result.platformFolder !== 'unknown' ? result.platformFolder : '';
    const gameFolder = availablePlatforms.find(p => p.id === game?.platformId)?.folder;
    let badge = 'platform-console';
    if (!folder) badge = 'platform-unknown';
    else if (folder === 'macintosh') badge = 'platform-mac';
    else if (['windows', 'steam', 'gog', 'linux', 'dos'].includes(folder)) badge = 'platform-pc';
    else if (/^(ps\d|psx|psp|vita)$/.test(folder)) badge = 'platform-playstation';
    else if (folder.startsWith('xbox')) badge = 'platform-xbox';
    else if (/^(switch2?|wiiu?|3ds|nds|gb[ac]?|n64|s?nes|gamecube)$/.test(folder)) badge = 'platform-nintendo';
    const offered = !!folder && availablePlatforms.some(p => p.folder === folder);
    const confidence = !offered || !gameFolder ? 'unknown' : folder === gameFolder ? 'match' : 'mismatch';
    return { name: folder ? result.detectedPlatform : t('unknown'), badge, confidence };
  };

  const SCENE_GROUPS = ['FLT', 'CODEX', 'RUNE', 'TENOKE', 'SKIDROW', 'RELOADED', 'PROPHET', 'CPY', 'EMPRESS', 'RAZOR1911', 'GOLDBERG'];
  const REPACK_GROUPS = ['FITGIRL', 'DODI', 'ELAMIGOS', 'KAOS', 'XATAB'];

  const analyzeTorrent = (title: string) => {
    const t = title.toUpperCase();
    const tags: string[] = [];

    // Extract Extra Tags
    if (SCENE_GROUPS.some(g => t.includes(g))) tags.push('Scene');
    if (REPACK_GROUPS.some(g => t.includes(g))) tags.push('Repack');
    if (t.includes('FIX')) tags.push('Fix');
    if (t.includes('UPDATE')) tags.push('Update');
    if (t.includes('GOG')) tags.push('GOG');
    if (t.includes('STEAM')) tags.push('Steam');

    return { tags };
  };

  const handleSearchTorrents = async (overrideQuery?: string) => {
    if (!game) return;
    setSearching(true);
    setHasSearched(true);
    setResults([]);
    setError(null);

    const searchQuery = overrideQuery || customSearchQuery || game.title;
    if (!customSearchQuery) setCustomSearchQuery(game.title);

    console.log('[Release Search] Platform:', game.platform?.name, 'Slug:', game.platform?.slug);
    console.log('[Release Search] Game IDs - Steam:', game.steamId || 'none', 'GOG:', game.gogId || 'none');

    // For GOG games with a GOG ID, fetch GOG downloads AND search for releases
    let gogDownloads: GogDownloadResult[] = [];
    if (game.gogId) {
      console.log('[Release Search] GOG ID found, fetching owned downloads for:', game.gogId);
      try {
        const response = await apiClient.get(`/settings/gog/downloads/${game.gogId}`);
        console.log('[Release Search] GOG API response:', response.data);
        if (response.data.success && response.data.downloads && response.data.downloads.length > 0) {
          const gamePlatform = availablePlatforms.find(p => p.id === game.platformId);
          gogDownloads = gogDownloadRows(response.data.downloads, {
            gogId: game.gogId,
            gameTitle: game.title,
            detectedPlatform: gamePlatform?.name,
            platformFolder: gamePlatform?.folder,
            unknownSize: t('unknown')
          });
          console.log('[Release Search] GOG downloads found:', gogDownloads.length);
        }
      } catch (err: unknown) {
        const errorMsg = getErrorMessage(err);
        console.log('[Release Search] GOG downloads error:', errorMsg);
        console.log('[Release Search] Hint: Re-authenticate GOG in Settings -> GOG if token expired');
      }
    }

    try {
      console.log('[Release Search] Making API request to /api/v3/search with query:', searchQuery, 'platformId:', game.platformId);
      const response = await apiClient.get('/search', {
        params: { query: searchQuery, platformId: game.platformId },
        timeout: 120000 // 120 second timeout to match backend
      });
      console.log('[Release Search] API response:', response.data);

      // Handle both old flat-array format and new structured format
      let indexerResults: TorrentResult[] = [];
      if (Array.isArray(response.data)) {
        // Legacy flat array response
        indexerResults = response.data;
        setSearchDiagnostics(null);
      } else if (response.data && typeof response.data === 'object') {
        // New structured response: { results, providers, diagnostics }
        indexerResults = response.data.results || [];
        setSearchDiagnostics({
          providers: response.data.providers || [],
          diagnostics: response.data.diagnostics || { configured: true },
          queries: response.data.queries || [],
          categories: response.data.categories || []
        });
        // Log provider diagnostics
        if (response.data.providers) {
          for (const p of response.data.providers) {
            console.log(`[Release Search] Provider ${p.name}: ${p.status}${p.error ? ' - ' + p.error : ''} (${p.count ?? 0} results)`);
          }
        }
        if (response.data.diagnostics?.message) {
          console.log('[Release Search] Diagnostics:', response.data.diagnostics.message);
        }
      }

      console.log('[Release Search] Results count:', indexerResults.length);
      
      // Combine GOG downloads (if any) with indexer results
      // GOG owned downloads appear first
      const combinedResults = [...gogDownloads, ...indexerResults] as TorrentResult[];
      console.log('[Release Search] Combined results:', combinedResults.length);
      setResults(combinedResults);
    } catch (err: unknown) {
      console.error('[Search] Error:', err);
      if (isTimeoutError(err)) {
        setError(t('searchTimeout') || 'Search timed out.');
      } else {
        setError(getErrorMessage(err, t('error')));
      }
    } finally {
      setSearching(false);
    }
  };

  const handleCorrectionSave = async (updates: Record<string, unknown>) => {
    if (!game) return;
    try {
      await apiClient.put(`/game/${game.id}`, updates);
      setNotification({ message: t('gameUpdated'), type: 'success' });
      setShowCorrectionModal(false);
      // Reload game to reflect changes
      const response = await apiClient.get(`/game/${game.id}`, { params: { lang: language } });
      setGame(response.data);
    } catch (err: unknown) {
      if (isAxiosError(err) && err.response?.status === 409
        && err.response?.data?.code === 'duplicate_title'
        && typeof err.response?.data?.otherGameId === 'number') {
        setConflict({
          message: err.response.data.message,
          otherGameId: err.response.data.otherGameId,
          otherGameTitle: err.response.data.otherGameTitle,
          otherGamePath: err.response.data.otherGamePath,
          attemptedUpdates: updates,
        });
        return;
      }
      console.error(err);
      setNotification({ message: getErrorMessage(err, t('errorUpdating')), type: 'error' });
    }
  };

  const handleFixPlatform = async () => {
    if (!game) return;
    if (!window.confirm(
      t('fixPlatformConfirm')
      || 'Re-derive the platform from the file path and update this entry?'
    )) return;
    try {
      const res = await apiClient.post(`/game/${game.id}/fix-platform-from-path`);
      if (res.data?.changed === false) {
        setNotification({ message: t('fixPlatformUnchanged') || 'Platform already matches the path.', type: 'success' });
        return;
      }
      setNotification({ message: t('fixPlatformDone') || 'Platform corrected.', type: 'success' });
      window.dispatchEvent(new Event('LIBRARY_UPDATED_EVENT'));
      const response = await apiClient.get(`/game/${game.id}`, { params: { lang: language } });
      setGame(response.data);
    } catch (err: unknown) {
      if (isAxiosError(err) && err.response?.status === 409
        && err.response?.data?.code === 'duplicate_title'
        && typeof err.response?.data?.otherGameId === 'number') {
        setConflict({
          message: err.response.data.message,
          otherGameId: err.response.data.otherGameId,
          otherGameTitle: err.response.data.otherGameTitle,
          otherGamePath: err.response.data.otherGamePath,
          attemptedUpdates: {},
        });
        return;
      }
      setNotification({ message: getErrorMessage(err, t('fixPlatformFailed') || 'Could not fix platform.'), type: 'error' });
    }
  };

  const resolveWithRename = async () => {
    if (!game || !conflict) return;
    const current = String(conflict.attemptedUpdates.Title ?? game.title ?? '');
    const suggestion = `${current} (${game.id})`.trim();
    const next = window.prompt(t('conflictRenamePrompt') || 'Enter a new title:', suggestion);
    if (!next || !next.trim()) return;
    const merged = { ...conflict.attemptedUpdates, Title: next.trim() };
    setConflict(null);
    await handleCorrectionSave(merged);
  };

  const resolveWithMerge = async () => {
    if (!game || !conflict) return;
    if (!window.confirm(
      t('conflictMergeConfirm')
      || `Merge this entry into #${conflict.otherGameId}? The current entry will be removed from the library (files stay on disk).`
    )) return;
    setConflictBusy(true);
    try {
      // The merge can re-check the whole library's content on disk first
      await apiClient.post(`/game/${game.id}/merge-into/${conflict.otherGameId}`, undefined, { timeout: 600000 });
      setNotification({ message: t('conflictMerged') || 'Merged.', type: 'success' });
      setConflict(null);
      navigate(`/game/${conflict.otherGameId}`);
    } catch (err) {
      setNotification({ message: getErrorMessage(err, 'Merge failed.'), type: 'error' });
    } finally {
      setConflictBusy(false);
    }
  };
  const toggleGameMonitored = async () => {
    if (!game || monitorBusy) return;
    const next = !game.monitored;
    setMonitorBusy(true);
    setGame(prev => prev ? { ...prev, monitored: next } : prev); // optimistic
    try {
      await monitorApi.setMonitored(game.id, next);
    } catch (err) {
      setGame(prev => prev ? { ...prev, monitored: !next } : prev); // revert
      setNotification({ message: getErrorMessage(err, t('monitorToggleFailed')), type: 'error' });
    } finally {
      setMonitorBusy(false);
    }
  };

  const handleInstallClick = () => {
    setShowInstallWarning(true);
  };

  const confirmInstall = async () => {
    setShowInstallWarning(false);
    try {
      setNotification({ message: t('searchingInstaller'), type: 'info' });
      const res = await apiClient.post(`/game/${id}/install`);
      setNotification({ message: `${t('installerLaunched')}: ${res.data.path}`, type: 'success' });
    } catch (err: unknown) {
      console.error(err);
      setNotification({ message: getErrorMessage(err, t('errorLaunchingInstaller')), type: 'error' });
    }
  };

  const handlePlay = async () => {
    console.log('[handlePlay] Clicked. Game:', game);
    console.log('[handlePlay] SteamId:', game?.steamId, 'GogId:', game?.gogId, 'Platform:', game?.platform?.slug);
    
    const platformSlug = game?.platform?.slug?.toLowerCase();
    
    // For Steam/SteamOS platforms with a Steam ID, use steam:// protocol
    if ((platformSlug === 'steam' || platformSlug === 'steamos') && game?.steamId) {
      const steamUrl = `steam://rungameid/${game.steamId}`;
      console.log('[handlePlay] Launching via Steam protocol:', steamUrl);
      setNotification({ message: t('launchingViaSteam') || 'Launching via Steam...', type: 'info' });
      window.open(steamUrl, '_self');
      setTimeout(() => setNotification({ message: t('gameLaunched'), type: 'success' }), 1000);
      return;
    }
    
    // For GOG Galaxy platform with a GOG ID, use goggalaxy:// protocol
    if (platformSlug === 'gog' && game?.gogId) {
      const gogUrl = `goggalaxy://openGameView/${game.gogId}`;
      console.log('[handlePlay] Launching via GOG Galaxy protocol:', gogUrl);
      setNotification({ message: t('launchingViaGog') || 'Launching via GOG Galaxy...', type: 'info' });
      window.open(gogUrl, '_self');
      setTimeout(() => setNotification({ message: t('gameLaunched'), type: 'success' }), 1000);
      return;
    }
    
    // Fallback to backend launch for other games
    try {
      setNotification({ message: t('launchingGame'), type: 'info' });
      await apiClient.post(`/game/${id}/play`);
      setNotification({ message: t('gameLaunched'), type: 'success' });
    } catch (err: unknown) {
      console.error(err);
      setNotification({ message: getErrorMessage(err, t('errorLaunchingGame')), type: 'error' });
    }
  };

  const handleRunUninstaller = async () => {
    try {
      setNotification({ message: t('launchingUninstaller') || 'Launching Uninstaller...', type: 'info' });
      await apiClient.post(`/game/${id}/uninstall`);
      setNotification({ message: t('uninstallerLaunched') || 'Uninstaller Launched', type: 'success' });
    } catch (err: unknown) {
      console.error(err);
      setNotification({ message: getErrorMessage(err, t('errorLaunchingUninstaller') || 'Error launching uninstaller'), type: 'error' });
    }
  };

  const handleDeleteGame = async (deleteLibraryFiles: boolean, deleteDownloadFiles: boolean, plan: DeletePlan) => {
    if (!id) return;
    try {
      setNotification({ message: t('deletingGame') || 'Deleting...', type: 'info' });
      // The server moves nothing when what would go differs from what the dialog showed. A trash on
      // another disk copies the whole game, so the request may take minutes
      await apiClient.delete(`/game/${id}?deleteFiles=${deleteLibraryFiles}&deleteDownloadFiles=${deleteDownloadFiles}`,
        { data: { paths: plan.paths ?? [], downloads: plan.downloads }, timeout: 600000 });
      setNotification({ message: t('gameDeleted') || 'Game Deleted', type: 'success' });
      // Redirect to library after short delay
      setTimeout(() => {
        navigate(backUrl);
      }, 1000);
    } catch (err: unknown) {
      console.error(err);
      setNotification({ message: getErrorMessage(err, t('errorDeletingGame') || 'Error deleting game'), type: 'error' });
    }
  };

  if (loading) {
    return <div className="game-details"><p>{t('loadingGame')}</p></div>;
  }

  // Smart back link: navigate to the platform-filtered library the user came from
  const locationState = location.state as { fromPlatformId?: string; fromPlatformName?: string } | null;
  const backPlatformId = locationState?.fromPlatformId || game?.platformId?.toString() || '';
  const backPlatformName = locationState?.fromPlatformName || game?.platform?.name || '';
  const backUrl = backPlatformId ? `/library?platform=${backPlatformId}` : '/library';
  const backLabel = backPlatformName 
    ? `${t('backToLibrary')} - ${backPlatformName}`
    : t('backToLibrary');

  if (error || !game) {
    return (
      <div className="game-details">
        <p>{error || t('gameNotFound')}</p>
        <Link to="/library">{t('backToLibrary')}</Link>
      </div>
    );
  }

  const isSwitchGame = (() => {
    if (!game) return false;
    const pathLower = game.path?.toLowerCase() || '';
    const isSwitchFile = pathLower.endsWith('.nsp') || pathLower.endsWith('.xci') || pathLower.endsWith('.nsz') || pathLower.endsWith('.xcz');
    const isSwitchPlatform = game.platform?.name?.toLowerCase().includes('switch') || false;
    return isSwitchFile || isSwitchPlatform;
  })();

  const platformClass = (() => {
    const raw = (game.platform?.slug || game.platform?.name || '').toLowerCase();
    return raw ? 'plat-' + raw.replace(/[^a-z0-9]+/g, '') : 'plat-default';
  })();

  return (
    <div className={`game-details ${platformClass}`}>
      {/* Hero Banner with Dynamic Background */}
      {(game.images.backgroundUrl || game.images.screenshots?.[0]) && (
        <div className="game-hero-banner">
          <div 
            className="game-hero-background"
            style={{ 
              backgroundImage: `url(${game.images.backgroundUrl || game.images.screenshots?.[0]})` 
            }}
          />
        </div>
      )}
      
      <div className="game-details-header">
        <div className="game-details-poster">
          {game.images.coverUrl ? (
            <img src={game.images.coverUrl} alt={game.title} />
          ) : (
            <div className="placeholder">?</div>
          )}
        </div>
        <div className="game-details-info">
          <div className="title-row" style={{ display: 'flex', alignItems: 'center', gap: '15px' }}>
            <h1>{game.title}</h1>
          </div>

          <div className="game-actions-menu">
            <button
              className={`action-btn ${activeTab === 'search' ? 'active' : ''}`}
              onClick={() => {
                setActiveTab('search');
                handleSearchTorrents();
              }}
              title={t('searchLinks')}
            >
              <FontAwesomeIcon icon={faSearch} />
              <span>{t('search')}</span>
            </button>
            <button
              className={`action-btn ${activeTab === 'files' ? 'active' : ''}`}
              onClick={() => setActiveTab(activeTab === 'files' ? 'none' : 'files')}
              title={t('gameFiles') || 'Game Files'}
            >
              <FontAwesomeIcon icon={faFile} />
              <span>{t('files') || 'Files'}</span>
            </button>
            {game && typeof game.platformId === 'number' && [1, 2, 46, 47].includes(game.platformId) && (
              <button
                className={`action-btn ${activeTab === 'patches' ? 'active' : ''}`}
                onClick={() => setActiveTab(activeTab === 'patches' ? 'none' : 'patches')}
                title={t('patches')}
              >
                <FontAwesomeIcon icon={faDownload} />
                <span>{t('patches')}</span>
              </button>
            )}
            <button
              className={`action-btn ${activeTab === 'media' ? 'active' : ''}`}
              onClick={() => setActiveTab(activeTab === 'media' ? 'none' : 'media')}
              title={t('localMedia') || 'Local Media'}
            >
              <FontAwesomeIcon icon={faFolder} />
              <span>{t('localMedia') || 'Media'}</span>
            </button>
            <button
              className="action-btn"
              onClick={() => setShowCorrectionModal(true)}
              title={t('correctMetadata')}
            >
              <FontAwesomeIcon icon={faPen} />
              <span>{t('correct')}</span>
            </button>

            <button
              className="action-btn"
              onClick={handleFixPlatform}
              title={t('fixPlatformTitle') || 'Fix platform from file path'}
            >
              <FontAwesomeIcon icon={faGamepad} />
              <span>{t('fixPlatform') || 'Fix Platform'}</span>
            </button>

            <button
              className="action-btn"
              onClick={() => setShowUninstallModal(true)}
              title={t('uninstallTitle')}
            >
              <FontAwesomeIcon icon={faTrash} />
              <span>{t('remove')}</span>
            </button>

            {(!isSwitchGame) && (
              <button
                className={`action-btn ${game.isInstallable && !game.canPlay ? 'install-ready' : ''}`}
                onClick={handleInstallClick}
                title={t('install')}
              >
                <FontAwesomeIcon icon={faDownload} />
                <span>{t('install')}</span>
              </button>
            )}

            {isSwitchGame && (
              <button
                className="action-btn switch-usb"
                onClick={() => setShowSwitchModal(true)}
                title="Install to Switch via USB"
                style={{ background: 'var(--ctp-red)', color: 'white' }}
              >
                <FontAwesomeIcon icon={faMicrochip} />
                <span>USB Install</span>
              </button>
            )}

            {(!isSwitchGame) && (
              <button
                className={`action-btn ${game.canPlay || isWebPlayable ? 'play-ready' : ''}`}
                onClick={isWebPlayable ? handlePlayInBrowser : handlePlay}
                title={isWebPlayable ? 'Play in Browser' : t('play')}
                style={isWebPlayable ? { background: 'linear-gradient(135deg, var(--ctp-green), var(--ctp-teal))', color: 'var(--ctp-base)' } : {}}
              >
                <FontAwesomeIcon icon={isWebPlayable ? faPlay : faGamepad} />
                <span>{isWebPlayable ? 'Play' : t('play')}</span>
              </button>
            )}

            <button
              className={`action-btn monitor-toggle-btn${game.monitored ? ' is-monitored' : ''}`}
              onClick={toggleGameMonitored}
              disabled={monitorBusy}
              aria-pressed={!!game.monitored}
              title={game.monitored
                ? (t('monitorMarkerOn') || 'Monitored — click to stop watching')
                : (t('monitorMarkerOff') || 'Not monitored — click to watch for releases')}
            >
              <FontAwesomeIcon icon={faBookmark} />
              <span>{game.monitored ? (t('platformMonitoredAll') || 'Monitored') : (t('monitorToggleLabel') || 'Monitor')}</span>
            </button>

            <button
              className="action-btn"
              onClick={() => setShowCollections(true)}
              title={t('addToCollection')}
            >
              <FontAwesomeIcon icon={faPlus} />
              <span>{t('addToCollection')}</span>
            </button>

            {/* Monitor / Auto-Search */}
            <MonitorPanel
              gameId={game.id}
              initialMonitored={!!game.monitored}
              initialPreferredGroup={game.preferredReleaseGroup ?? null}
              onMonitoredChange={(m) => setGame((prev) => prev ? { ...prev, monitored: m } : prev)}
            />

            {/* Linux Gaming Exports */}
            {game.canPlay && (
              <div style={{ position: 'relative', display: 'inline-block' }}>
                <button
                  className="action-btn"
                  onClick={() => setShowLinuxExport(!showLinuxExport)}
                  title="Linux Gaming Exports"
                  style={{ background: 'var(--ctp-surface1)', color: 'var(--ctp-text)' }}
                >
                  <FontAwesomeIcon icon={faDownload} />
                  <span>Export</span>
                </button>
                {showLinuxExport && (
                  <div style={{
                    position: 'absolute', top: '100%', left: 0, zIndex: 100,
                    background: 'var(--ctp-surface0)', border: '1px solid var(--ctp-surface2)',
                    borderRadius: '8px', padding: '6px 0', minWidth: '200px', marginTop: '4px',
                    boxShadow: '0 4px 12px rgba(0,0,0,0.3)'
                  }}>
                    <button
                      style={{ display: 'block', width: '100%', padding: '8px 16px', background: 'none', border: 'none', color: 'var(--ctp-text)', cursor: 'pointer', textAlign: 'left', fontSize: '13px' }}
                      onClick={() => handleLinuxExport('lutris', 'yaml')}
                    >
                      Lutris Installer YAML
                    </button>
                    <button
                      style={{ display: 'block', width: '100%', padding: '8px 16px', background: 'none', border: 'none', color: 'var(--ctp-text)', cursor: 'pointer', textAlign: 'left', fontSize: '13px' }}
                      onClick={() => handleLinuxExport('steam-shortcut', 'json')}
                    >
                      Steam Shortcut (Deck)
                    </button>
                    <button
                      style={{ display: 'block', width: '100%', padding: '8px 16px', background: 'none', border: 'none', color: 'var(--ctp-text)', cursor: 'pointer', textAlign: 'left', fontSize: '13px' }}
                      onClick={() => handleLinuxExport('desktop-entry', 'desktop')}
                    >
                      .desktop Launcher
                    </button>
                    <hr style={{ border: 'none', borderTop: '1px solid var(--ctp-surface2)', margin: '4px 0' }} />
                    <div style={{ padding: '8px 16px', fontSize: '12px', color: 'var(--ctp-subtext0)' }}>
                      Runner:
                      <select
                        value={selectedRunner}
                        onChange={async (e) => {
                          setSelectedRunner(e.target.value);
                          try {
                            await apiClient.put(`/game/${game.id}`, { preferredRunner: e.target.value });
                          } catch { /* best effort */ }
                        }}
                        style={{ marginLeft: '8px', background: 'var(--ctp-surface1)', color: 'var(--ctp-text)', border: '1px solid var(--ctp-surface2)', borderRadius: '4px', padding: '2px 6px', fontSize: '12px' }}
                      >
                        <option value="auto">Auto-detect</option>
                        <option value="proton">Proton</option>
                        <option value="wine">Wine</option>
                        <option value="native">Native</option>
                      </select>
                    </div>
                  </div>
                )}
              </div>
            )}
          </div>
          <div className="meta" style={{ display: 'flex', alignItems: 'center', gap: '12px', flexWrap: 'wrap' }}>
            <span>{game.year}</span>
            {game.platform && <span>{game.platform.name}</span>}
            
            {/* Score Badges - inline with meta */}
            {game.rating && (
              <ScoreCircle
                score={Math.round(game.rating)}
                size="small"
                label="IGDB"
              />
            )}
            {review?.metacriticScore && (
              <ScoreCircle
                score={review.metacriticScore}
                size="small"
                label="META"
                href={review.metacriticUrl || '#'}
              />
            )}
            {review?.openCriticScore && (
              <ScoreCircle
                score={review.openCriticScore}
                size="small"
                label="OC"
                href={review.openCriticUrl || '#'}
              />
            )}
            {review?.userRating && review.userRating > 0 && (
              <ScoreCircle
                score={review.userRating * 20}
                maxScore={100}
                size="small"
                label="YOU"
              />
            )}
            {(() => {
              const slug = (game.platform as { slug?: string } | undefined)?.slug?.toLowerCase() ?? '';
              const isPcOrSteam = slug === 'pc' || slug === 'steam' || slug === 'windows';
              if (!game.protonDbTier && !isPcOrSteam) return null;
              const href = game.steamId ? `https://www.protondb.com/app/${game.steamId}` : '#';
              return (
                <a
                  href={href}
                  target={game.steamId ? '_blank' : undefined}
                  rel="noopener noreferrer"
                  style={{ textDecoration: 'none' }}
                  title={game.protonDbTier ? 'View on ProtonDB' : 'ProtonDB rating not yet fetched'}
                >
                  <ProtonDbBadge tier={game.protonDbTier} size="large" showLabel showWhenMissing={isPcOrSteam} />
                </a>
              );
            })()}
          </div>

          {game.availablePlatforms && game.availablePlatforms.length > 0 && (
            <div className="platforms-list" style={{ display: 'flex', gap: '6px', flexWrap: 'wrap', marginTop: '8px', marginBottom: '8px' }}>
              {game.availablePlatforms.map(p => (
                <span key={p} style={{
                  backgroundColor: 'rgba(255, 255, 255, 0.1)',
                  padding: '2px 8px',
                  borderRadius: '4px',
                  fontSize: '0.8rem',
                  color: 'var(--ctp-text)',
                  border: '1px solid rgba(255, 255, 255, 0.05)'
                }}>
                  {p}
                </span>
              ))}
            </div>
          )}

          {/* External IDs */}
          {(game.steamId || game.gogId) && (
            <div style={{ display: 'flex', gap: '10px', flexWrap: 'wrap', marginTop: '8px', marginBottom: '8px' }}>
              {game.steamId && (
                <a 
                  href={`https://store.steampowered.com/app/${game.steamId}`}
                  target="_blank"
                  rel="noopener noreferrer"
                  style={{
                    display: 'inline-flex',
                    alignItems: 'center',
                    gap: '6px',
                    backgroundColor: 'var(--ctp-crust)',
                    padding: '4px 10px',
                    borderRadius: '4px',
                    fontSize: '0.75rem',
                    color: 'var(--ctp-blue)',
                    textDecoration: 'none',
                    border: '1px solid #66c0f4'
                  }}
                >
                  <span>🎮</span> Steam ID: {game.steamId}
                </a>
              )}
              {game.steamId && (
                <a
                  href={`https://www.protondb.com/app/${game.steamId}`}
                  target="_blank"
                  rel="noopener noreferrer"
                  style={{
                    display: 'inline-flex',
                    alignItems: 'center',
                    gap: '6px',
                    backgroundColor: 'var(--ctp-crust)',
                    padding: '4px 10px',
                    borderRadius: '4px',
                    fontSize: '0.75rem',
                    color: 'var(--ctp-subtext0)',
                    textDecoration: 'none',
                    border: '1px solid var(--ctp-surface2)'
                  }}
                  title={game.protonDbTier ? 'View on ProtonDB' : 'No ProtonDB rating yet'}
                >
                  <ProtonDbBadge tier={game.protonDbTier} size="medium" showLabel showWhenMissing />
                  <span style={{ color: 'var(--ctp-subtext1)', fontSize: '0.7rem' }}>ProtonDB</span>
                </a>
              )}
              {game.gogId && (
                <a 
                  href={`https://www.gog.com/game/${game.gogId}`}
                  target="_blank"
                  rel="noopener noreferrer"
                  style={{
                    display: 'inline-flex',
                    alignItems: 'center',
                    gap: '6px',
                    backgroundColor: 'var(--ctp-mantle)',
                    padding: '4px 10px',
                    borderRadius: '4px',
                    fontSize: '0.75rem',
                    color: 'var(--ctp-green)',
                    textDecoration: 'none',
                    border: '1px solid var(--ctp-green)'
                  }}
                >
                  <span>🟣</span> GOG ID: {game.gogId}
                </a>
              )}
            </div>
          )}

          {game.genres && game.genres.length > 0 && (
            <div className="genres">
              {game.genres.join(' / ')}
            </div>
          )}
          {(game.region || game.languages || game.revision) && (
            <div className="region" style={{ display: 'flex', alignItems: 'center', gap: '8px', marginTop: '6px', flexWrap: 'wrap' }}>
              {(game.region || game.languages) && (
                <RegionFlag region={game.region} languages={game.languages} size="medium" showLabel />
              )}
              {game.revision && (
                <span style={{
                  background: 'var(--ctp-surface1)',
                  color: '#fab387',
                  fontSize: '12px',
                  fontWeight: 600,
                  padding: '2px 8px',
                  borderRadius: '4px',
                  whiteSpace: 'nowrap'
                }}>{game.revision}</span>
              )}
            </div>
          )}
          {game.overview && (
            <div className="overview" dangerouslySetInnerHTML={{ __html: sanitizeHtml(game.overview) }} />
          )}

          {/* User Review Section */}
          <div className="user-review-section" style={{ marginTop: '20px', padding: '15px', backgroundColor: 'rgba(49, 50, 68, 0.5)', borderRadius: '8px' }}>
            <div style={{ display: 'flex', gap: '20px', flexWrap: 'wrap', alignItems: 'center' }}>
              {/* Favorite */}
              <button 
                onClick={handleToggleFavorite}
                style={{ background: 'none', border: 'none', cursor: 'pointer', fontSize: '24px', color: review?.isFavorite ? 'var(--ctp-red)' : 'var(--ctp-overlay0)' }}
                title={t('toggleFavorite') || 'Toggle Favorite'}
              >
                <FontAwesomeIcon icon={faHeart} />
              </button>

              {/* User Rating */}
              <div style={{ display: 'flex', alignItems: 'center', gap: '5px' }}>
                <span style={{ color: 'var(--ctp-subtext0)', marginRight: '5px' }}>{t('yourRating') || 'Your Rating'}:</span>
                {[1, 2, 3, 4, 5].map(star => (
                  <button
                    key={star}
                    onClick={() => handleSetRating(star * 20)}
                    style={{ background: 'none', border: 'none', cursor: 'pointer', fontSize: '18px', color: (review?.userRating || 0) >= star * 20 ? 'var(--ctp-yellow)' : 'var(--ctp-overlay0)' }}
                  >
                    <FontAwesomeIcon icon={faStar} />
                  </button>
                ))}
                {review?.userRating && <span style={{ marginLeft: '8px', color: 'var(--ctp-text)' }}>{review.userRating}%</span>}
              </div>

              {/* Completion Status */}
              <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                <FontAwesomeIcon icon={faTrophy} style={{ color: 'var(--ctp-subtext0)' }} />
                <select
                  value={review?.completionStatus || 0}
                  onChange={(e) => handleSetCompletionStatus(parseInt(e.target.value))}
                  style={{ backgroundColor: 'var(--ctp-surface0)', border: '1px solid var(--ctp-surface1)', borderRadius: '4px', padding: '4px 8px', color: 'var(--ctp-text)' }}
                >
                  <option value={0}>{t('notPlayed') || 'Not Played'}</option>
                  <option value={1}>{t('playing') || 'Playing'}</option>
                  <option value={2}>{t('onHold') || 'On Hold'}</option>
                  <option value={3}>{t('dropped') || 'Dropped'}</option>
                  <option value={4}>{t('completed') || 'Completed'}</option>
                  <option value={5}>{t('mastered') || 'Mastered'}</option>
                </select>
              </div>
            </div>

            {/* Notes */}
            <div style={{ marginTop: '15px' }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: '10px', marginBottom: '8px' }}>
                <FontAwesomeIcon icon={faStickyNote} style={{ color: 'var(--ctp-subtext0)' }} />
                <span style={{ color: 'var(--ctp-subtext0)' }}>{t('notes') || 'Notes'}</span>
                <button
                  onClick={() => { setEditedNotes(review?.notes || ''); setShowNotesEditor(true); }}
                  style={{ background: 'none', border: 'none', cursor: 'pointer', color: 'var(--ctp-blue)', fontSize: '12px' }}
                >
                  <FontAwesomeIcon icon={faPen} /> {t('edit') || 'Edit'}
                </button>
              </div>
              {review?.notes ? (
                <p style={{ color: 'var(--ctp-text)', fontSize: '14px', lineHeight: '1.5' }}>{review.notes}</p>
              ) : (
                <p style={{ color: 'var(--ctp-overlay0)', fontSize: '14px', fontStyle: 'italic' }}>{t('noNotes') || 'No notes yet. Click Edit to add.'}</p>
              )}
            </div>

            {/* Tags */}
            <div style={{ marginTop: '15px' }}>
              <div style={{ display: 'flex', alignItems: 'center', gap: '10px', marginBottom: '8px' }}>
                <FontAwesomeIcon icon={faTag} style={{ color: 'var(--ctp-subtext0)' }} />
                <span style={{ color: 'var(--ctp-subtext0)' }}>{t('tags') || 'Tags'}</span>
                <button
                  onClick={() => setShowTagPicker(true)}
                  style={{ background: 'none', border: 'none', cursor: 'pointer', color: 'var(--ctp-blue)', fontSize: '12px' }}
                >
                  <FontAwesomeIcon icon={faPlus} /> {t('add') || 'Add'}
                </button>
              </div>
              <div style={{ display: 'flex', gap: '8px', flexWrap: 'wrap' }}>
                {tags.length === 0 ? (
                  <span style={{ color: 'var(--ctp-overlay0)', fontSize: '14px', fontStyle: 'italic' }}>{t('noTags') || 'No tags'}</span>
                ) : (
                  tags.map((tag: GameTag) => (
                    <span 
                      key={tag.id} 
                      style={{ 
                        backgroundColor: tag.color || 'var(--ctp-surface1)', 
                        padding: '4px 10px', 
                        borderRadius: '12px', 
                        fontSize: '12px',
                        color: 'var(--ctp-base)',
                        display: 'flex',
                        alignItems: 'center',
                        gap: '6px'
                      }}
                    >
                      {tag.name}
                      <button 
                        onClick={() => handleRemoveTag(tag.id)}
                        style={{ background: 'none', border: 'none', cursor: 'pointer', color: 'var(--ctp-base)', padding: 0 }}
                      >
                        <FontAwesomeIcon icon={faTimes} style={{ fontSize: '10px' }} />
                      </button>
                    </span>
                  ))
                )}
              </div>
            </div>
          </div>
        </div>
      </div>

      {
        game && (
          <UninstallModal
            isOpen={showUninstallModal}
            onClose={() => setShowUninstallModal(false)}
            onRunUninstaller={handleRunUninstaller}
            onDelete={handleDeleteGame}
            gameId={game.id}
            gameTitle={game.title}
            uninstallerPath={game.uninstallerPath}
          />
        )
      }

      {
        game && game.path && (
          <SwitchInstallerModal
            isOpen={showSwitchModal}
            onClose={() => setShowSwitchModal(false)}
            filePath={game.path}
            fileName={game.title} // Or get filename from path
          />
        )
      }

      {
        activeTab === 'search' && (
          <div className="torrent-search">

            {/* Editable search query field - shown after first search or always if hasSearched */}
            {hasSearched && !searching && (
              <div className="search-query-bar" style={{
                display: 'flex',
                gap: '8px',
                alignItems: 'center',
                marginBottom: '12px',
                padding: '8px 12px',
                background: 'var(--ctp-surface0)',
                borderRadius: '8px',
                border: '1px solid var(--ctp-surface1)'
              }}>
                <FontAwesomeIcon icon={faSearch} style={{ color: 'var(--ctp-overlay0)', flexShrink: 0 }} />
                <input
                  type="text"
                  value={customSearchQuery}
                  onChange={(e) => setCustomSearchQuery(e.target.value)}
                  onKeyDown={(e) => { if (e.key === 'Enter') handleSearchTorrents(customSearchQuery); }}
                  placeholder={t('searchQuery') || 'Search query...'}
                  style={{
                    flex: 1,
                    background: 'var(--ctp-base)',
                    border: '1px solid var(--ctp-surface2)',
                    borderRadius: '6px',
                    padding: '8px 12px',
                    color: 'var(--ctp-text)',
                    fontSize: '14px',
                    outline: 'none'
                  }}
                />
                <button
                  onClick={() => handleSearchTorrents(customSearchQuery)}
                  disabled={!customSearchQuery.trim()}
                  style={{
                    padding: '8px 16px',
                    background: 'var(--ctp-blue)',
                    color: 'var(--ctp-base)',
                    border: 'none',
                    borderRadius: '6px',
                    cursor: 'pointer',
                    fontWeight: 600,
                    fontSize: '13px',
                    opacity: !customSearchQuery.trim() ? 0.5 : 1
                  }}
                >
                  {t('search') || 'Search'}
                </button>
              </div>
            )}

            {searching && (
              <div className="search-loading">
                <FontAwesomeIcon icon={faSearch} spin />
                <p>{t('searching')}</p>
              </div>
            )}

            {error && <p className="error">{error}</p>}

            {!searching && !error && searchDiagnostics?.queries && searchDiagnostics.queries.length > 0 && (
              <div style={{ display: 'flex', flexWrap: 'wrap', gap: '12px', margin: '6px 0', fontSize: '12px', color: 'var(--ctp-overlay1)' }}>
                <span>{t('searchQueriesSent').replace('{queries}', searchDiagnostics.queries.map(q => `"${q}"`).join(', '))}</span>
                {searchDiagnostics.categories && searchDiagnostics.categories.length > 0 && (
                  <span>{t('searchCategoriesSent').replace('{categories}', searchDiagnostics.categories.join(','))}</span>
                )}
                {results.length > 0 && searchDiagnostics.providers.filter(p => p.status === 'error' || p.status === 'timeout').map((p, idx) => (
                  <span key={idx} style={{ color: 'var(--ctp-red)' }}>{p.name}: {p.error}</span>
                ))}
              </div>
            )}

            {/* Show "no results" message with diagnostics when search completed but found nothing */}
            {!searching && !error && results.length === 0 && hasSearched && (
              <div className="no-results-message" style={{
                padding: '20px',
                textAlign: 'center',
                color: 'var(--ctp-overlay0)',
                background: 'rgba(0,0,0,0.2)',
                borderRadius: '8px',
                marginTop: '10px'
              }}>
                <FontAwesomeIcon icon={faSearch} style={{ fontSize: '24px', marginBottom: '10px', opacity: 0.5 }} />
                <p style={{ margin: 0 }}>{t('noDownloadsFound') || 'No downloads found for this game.'}</p>

                {/* Show diagnostics if available */}
                {searchDiagnostics && !searchDiagnostics.diagnostics.configured && (
                  <p style={{ margin: '8px 0 0 0', fontSize: '13px', color: 'var(--ctp-peach)' }}>
                    {searchDiagnostics.diagnostics.message || t('noIndexersConfigured') || 'No indexers configured. Add Prowlarr, Jackett, or a Hydra source in Settings.'}
                  </p>
                )}

                {searchDiagnostics && searchDiagnostics.diagnostics.configured && searchDiagnostics.providers.length > 0 && (
                  <div style={{ margin: '10px auto 0', maxWidth: '400px', textAlign: 'left', fontSize: '12px' }}>
                    {searchDiagnostics.providers.map((p, idx) => (
                      <div key={idx} style={{ display: 'flex', alignItems: 'center', gap: '6px', padding: '3px 0' }}>
                        <span style={{
                          width: '8px', height: '8px', borderRadius: '50%', flexShrink: 0,
                          background: p.status === 'ok' ? 'var(--ctp-green)' : p.status === 'timeout' ? 'var(--ctp-yellow)' : p.status === 'error' ? 'var(--ctp-red)' : 'var(--ctp-overlay0)'
                        }} />
                        <span style={{ fontWeight: 600 }}>{p.name}</span>
                        <span style={{ opacity: 0.7 }}>
                          {p.status === 'ok' && `${p.count ?? 0} results`}
                          {p.status === 'error' && (p.error || 'Connection failed')}
                          {p.status === 'timeout' && (p.error || 'Timed out')}
                          {p.status === 'not_configured' && (t('notConfigured') || 'Not configured')}
                          {p.status === 'disabled' && (t('disabled') || 'Disabled')}
                        </span>
                      </div>
                    ))}
                  </div>
                )}

                {(!searchDiagnostics || (searchDiagnostics.diagnostics.configured && searchDiagnostics.providers.every(p => p.status === 'ok'))) && (
                  <p style={{ margin: '5px 0 0 0', fontSize: '12px', opacity: 0.7 }}>
                    {t('tryDifferentQuery') || 'Try searching with a different query or check your indexer configuration.'}
                  </p>
                )}
              </div>
            )}

            {results.length > 0 && (
              <div className="results-container">
                {notification && (
                  <div className={`download-notification ${notification.type}`}>
                    {notification.message}
                  </div>
                )}
                <div className="results-header">
                  <h4>{t('searchResults')} ({results.length} {t('resultsFound')})</h4>
                </div>

                <div className="results-table">
                  <div className="results-header-row">
                    <div className="col-protocol sortable" onClick={() => handleSort('protocol')}>{t('protocol')} {getSortIcon('protocol')}</div>
                    <div className="col-title sortable" onClick={() => handleSort('title')}>{t('title')} {getSortIcon('title')}</div>
                    <div className="col-indexer sortable" onClick={() => handleSort('indexer')}>{t('indexer')} {getSortIcon('indexer')}</div>
                    <div className="col-platform">{t('platform')}</div>
                    <div className="col-size sortable" onClick={() => handleSort('size')}>{t('size')} {getSortIcon('size')}</div>
                    <div className="col-peers sortable" onClick={() => handleSort('seeders')}>{t('peers')} {getSortIcon('seeders')}</div>
                    <div className="col-age sortable" onClick={() => handleSort('publishDate')}>{t('age')} {getSortIcon('publishDate')}</div>
                    <div className="col-actions">{t('download')}</div>
                  </div>

                  {sortedResults.map((result, index) => {
                    const analysis = analyzeTorrent(result.title);
                    const platform = getResultPlatform(result);
                    // Owned GOG files go to the game's GOG download, never to a download client
                    const isGog = result.protocol === 'gog';
                    const gogUrl = result.gogDownload?.manualUrl;

                    return (
                      <div key={index} className={`results-row ${platform.confidence}`}>
                        <div className="col-protocol" data-label={t('protocol')}>
                          <span className={`protocol-badge ${(result.protocol || 'torrent').toLowerCase()}`}>
                            {(result.protocol || 'TORRENT').toUpperCase()}
                          </span>
                        </div>



                        <div className="col-title" data-label={t('title')}>
                          <div className="title-content">
                            {result.infoUrl ? (
                              <a href={result.infoUrl} target="_blank" rel="noopener noreferrer" className="title-link">
                                {result.title}
                              </a>
                            ) : (
                              <span className="title-text">{result.title}</span>
                            )}
                            <div className="title-meta">
                              {result.releaseGroup && (
                                <span className="release-group">{result.releaseGroup}</span>
                              )}
                              {analysis.tags.map((tag, i) => (
                                <span key={i} className={`title-tag ${tag.toLowerCase()}`}>[{tag}]</span>
                              ))}
                            </div>
                          </div>
                        </div>

                        <div className="col-indexer" data-label={t('indexer')}>
                          <span className="indexer-name">{result.indexer || result.indexerName}</span>
                        </div>

                        <div className="col-platform" data-label={t('platform')}>
                          <span className={`platform-tag ${platform.badge}`} title={`Category IDs: ${result.category || 'None'}`}>
                            {platform.name}
                          </span>
                        </div>

                        <div className="col-size" data-label={t('size')}>
                          <span className="size">{result.formattedSize || (Number.isFinite(result.size) ? `${(result.size / (1024 * 1024 * 1024)).toFixed(2)} GB` : t('unknown'))}</span>
                        </div>

                        <div className="col-peers" data-label={t('peers')}>
                          {isGog ? (
                            <span className="peers-info">-</span>
                          ) : result.protocol?.toLowerCase() === 'usenet' || result.protocol?.toLowerCase() === 'nzb' ? (
                            <span className="peers-info" title="Grabs (downloads)">
                              {result.grabs != null ? <><FontAwesomeIcon icon={faDownload} /> {result.grabs}</> : '-'}
                            </span>
                          ) : (
                            <div className="peers-info">
                              <span className={`seeders ${getSeedersClass(result.seeders)}`}>
                                <FontAwesomeIcon icon={faArrowUp} /> {result.seeders ?? 0}
                              </span>
                              <span className="separator">/</span>
                              <span className="leechers">
                                <FontAwesomeIcon icon={faArrowDown} /> {result.leechers ?? 0}
                              </span>
                            </div>
                          )}
                        </div>

                        <div className="col-age" data-label={t('age')}>
                          <span className="age" title={result.publishDate ? new Date(result.publishDate).toLocaleString() : ''}>
                            {result.formattedAge || '-'}
                          </span>
                        </div>



                        <div className="col-actions" data-label={t('download')}>
                          <div className="download-buttons">
                            {isGog && gogUrl && (
                              <button
                                className={`download-btn queue ${gogDownloading === gogUrl ? 'loading' : ''}`}
                                title={t('download')}
                                onClick={() => handleGogDownloadToFolder(gogUrl, result.gogDownload?.name, result.gogDownload?.platform)}
                                disabled={!!gogDownloading}
                              >
                                {gogDownloading === gogUrl ? <FontAwesomeIcon icon={faSpinner} spin /> : t('download')}
                              </button>
                            )}
                            {!isGog && (result.magnetUrl || result.downloadUrl) && (
                              <button
                                className={`download-btn queue ${(downloadingUrl === (result.magnetUrl || result.downloadUrl)) ? 'loading' : ''}`}
                                title={`${t('downloadsQueue')} ${result.detectedPlatform || 'PC'}`}
                                onClick={() => handleDownloadWithPlatform(result.magnetUrl || result.downloadUrl, result.protocol, result.detectedPlatform, result.platformFolder, result.title)}
                                disabled={!!downloadingUrl}
                              >
                                {downloadingUrl === (result.magnetUrl || result.downloadUrl) ? <FontAwesomeIcon icon={faSpinner} spin /> : t('downloadsQueue')}
                              </button>
                            )}
                            {!isGog && result.magnetUrl && (
                              <button
                                className={`download-btn magnet ${downloadingUrl === result.magnetUrl ? 'loading' : ''}`}
                                title={`Download to ${result.detectedPlatform || 'PC'}`}
                                onClick={() => handleDownloadWithPlatform(result.magnetUrl, result.protocol, result.detectedPlatform, result.platformFolder, result.title)}
                                disabled={!!downloadingUrl}
                              >
                                {downloadingUrl === result.magnetUrl ? <FontAwesomeIcon icon={faSpinner} spin /> : <FontAwesomeIcon icon={faMagnet} />}
                              </button>
                            )}
                            {!isGog && result.downloadUrl && (
                              <button
                                className={`download-btn direct ${downloadingUrl === result.downloadUrl ? 'loading' : ''}`}
                                title={`Download to ${result.detectedPlatform || 'PC'}`}
                                onClick={() => handleDownloadWithPlatform(result.downloadUrl, result.protocol, result.detectedPlatform, result.platformFolder, result.title)}
                                disabled={!!downloadingUrl}
                              >
                                {downloadingUrl === result.downloadUrl ? <FontAwesomeIcon icon={faSpinner} spin /> : <FontAwesomeIcon icon={faDownload} />}
                              </button>
                            )}
                          </div>
                        </div>
                      </div>
                    );
                  })}
                </div>
              </div>
            )}
          </div>
        )
      }

      {
        activeTab === 'files' && game && (
          <div className="game-files-section" style={{ marginTop: '20px' }}>
            {/* Game Folder Path */}
            <div style={{
              background: 'var(--ctp-surface0)',
              borderRadius: '10px',
              padding: '16px 20px',
              marginBottom: '16px',
              border: '1px solid var(--ctp-surface1)'
            }}>
              <h4 style={{ margin: '0 0 10px 0', color: 'var(--ctp-text)', display: 'flex', alignItems: 'center', gap: '8px' }}>
                <FontAwesomeIcon icon={faFolderOpen} style={{ color: 'var(--ctp-peach)' }} />
                {t('gameFiles')}
              </h4>
              {resolvedPath ? (
                <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
                  <code style={{ background: 'var(--ctp-surface1)', padding: '4px 10px', borderRadius: '6px', fontSize: '12px', color: 'var(--ctp-text)', flex: 1, minWidth: 0, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                    {resolvedPath}
                  </code>
                  {folderExists ? (
                    <span style={{ fontSize: '11px', color: 'var(--ctp-green)', display: 'flex', alignItems: 'center', gap: '4px', flexShrink: 0 }}>
                      <FontAwesomeIcon icon={faCheck} /> Folder exists
                    </span>
                  ) : (
                    <button
                      onClick={handleCreateFolder}
                      disabled={creatingFolder}
                      style={{
                        padding: '5px 14px',
                        background: 'var(--ctp-blue)',
                        color: 'var(--ctp-base)',
                        border: 'none',
                        borderRadius: '6px',
                        cursor: creatingFolder ? 'not-allowed' : 'pointer',
                        fontSize: '12px',
                        fontWeight: 600,
                        display: 'flex',
                        alignItems: 'center',
                        gap: '6px',
                        flexShrink: 0
                      }}
                    >
                      {creatingFolder ? (
                        <><FontAwesomeIcon icon={faSpinner} spin /> Creating...</>
                      ) : (
                        <><FontAwesomeIcon icon={faFolder} /> Create Folder</>
                      )}
                    </button>
                  )}
                </div>
              ) : (
                <p style={{ margin: 0, fontSize: '12px', color: 'var(--ctp-overlay0)' }}>
                  Configure Library Folder in Media Management settings to resolve game paths.
                </p>
              )}
            </div>

            {/* GOG Downloads Section */}
            {game.gogId && gogGameDownloads.length > 0 && (
              <div style={{
                background: 'var(--ctp-surface0)',
                borderRadius: '10px',
                padding: '16px 20px',
                marginBottom: '16px',
                border: '1px solid var(--ctp-surface1)'
              }}>
                <h4 style={{ margin: '0 0 12px 0', color: 'var(--ctp-text)', display: 'flex', alignItems: 'center', gap: '8px' }}>
                  <FontAwesomeIcon icon={faCloudDownloadAlt} style={{ color: 'var(--ctp-green)' }} />
                  GOG Downloads
                  <span style={{ fontSize: '12px', color: 'var(--ctp-subtext0)', fontWeight: 400 }}>({gogGameDownloads.length} files)</span>
                </h4>
                <div style={{ display: 'flex', flexDirection: 'column', gap: '8px' }}>
                  {gogGameDownloads.map((dl, idx) => (
                    <div key={idx} style={{
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'space-between',
                      padding: '10px 14px',
                      background: 'var(--ctp-base)',
                      borderRadius: '8px',
                      border: '1px solid var(--ctp-surface1)'
                    }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flex: 1, minWidth: 0 }}>
                        <FontAwesomeIcon icon={faCloudDownloadAlt} style={{ color: 'var(--ctp-green)', flexShrink: 0 }} />
                        <div style={{ minWidth: 0 }}>
                          <div style={{ color: 'var(--ctp-text)', fontSize: '13px', fontWeight: 500, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                            {dl.name}
                          </div>
                          <div style={{ color: 'var(--ctp-subtext0)', fontSize: '11px', display: 'flex', gap: '8px' }}>
                            <span style={{ textTransform: 'capitalize' }}>{dl.platform}</span>
                            {dl.language && <span>{dl.language}</span>}
                            {dl.size && <span>{dl.size}</span>}
                          </div>
                        </div>
                      </div>
                      {dl.manualUrl && (
                        <button
                          onClick={() => handleGogDownloadToFolder(dl.manualUrl!, dl.name, dl.platform)}
                          disabled={!!gogDownloading}
                          style={{
                            padding: '6px 14px',
                            background: gogDownloading === dl.manualUrl ? 'var(--ctp-surface1)' : 'var(--ctp-green)',
                            color: 'var(--ctp-base)',
                            border: 'none',
                            borderRadius: '6px',
                            cursor: gogDownloading ? 'not-allowed' : 'pointer',
                            fontSize: '12px',
                            fontWeight: 600,
                            display: 'flex',
                            alignItems: 'center',
                            gap: '6px',
                            flexShrink: 0,
                            opacity: gogDownloading && gogDownloading !== dl.manualUrl ? 0.5 : 1
                          }}
                        >
                          {gogDownloading === dl.manualUrl ? (
                            <><FontAwesomeIcon icon={faSpinner} spin /> Downloading...</>
                          ) : (
                            <><FontAwesomeIcon icon={faDownload} /> Download</>
                          )}
                        </button>
                      )}
                    </div>
                  ))}
                </div>
                <p style={{ margin: '10px 0 0 0', fontSize: '11px', color: 'var(--ctp-subtext0)' }}>
                  Downloads will be saved to: <code style={{ background: 'var(--ctp-surface1)', padding: '2px 6px', borderRadius: '4px' }}>{resolvedPath || game.path || 'N/A'}</code>
                </p>
              </div>
            )}

            {/* Local Files Section */}
            <div style={{
              background: 'var(--ctp-surface0)',
              borderRadius: '10px',
              padding: '16px 20px',
              border: '1px solid var(--ctp-surface1)'
            }}>
              <h4 style={{ margin: '0 0 12px 0', color: 'var(--ctp-text)', display: 'flex', alignItems: 'center', gap: '8px', flexWrap: 'wrap' }}>
                <FontAwesomeIcon icon={faFolder} style={{ color: 'var(--ctp-yellow)' }} />
                {t('localFiles')}
                {gameFilesTotalSize && <span style={{ fontSize: '12px', color: 'var(--ctp-subtext0)', fontWeight: 400 }}>({gameFiles.length} files, {gameFilesTotalSize})</span>}
                {(fileCounts.patches > 0 || fileCounts.dlc > 0) && (
                  <span style={{ display: 'flex', gap: '6px', marginLeft: '4px' }}>
                    {fileCounts.patches > 0 && (
                      <span style={{ fontSize: '10px', padding: '2px 8px', borderRadius: '10px', background: 'var(--ctp-blue)', color: 'var(--ctp-base)', fontWeight: 700 }}>
                        {fileCounts.patches} Update{fileCounts.patches !== 1 ? 's' : ''}
                      </span>
                    )}
                    {fileCounts.dlc > 0 && (
                      <span style={{ fontSize: '10px', padding: '2px 8px', borderRadius: '10px', background: 'var(--ctp-mauve)', color: 'var(--ctp-base)', fontWeight: 700 }}>
                        {fileCounts.dlc} DLC{fileCounts.dlc !== 1 ? 's' : ''}
                      </span>
                    )}
                  </span>
                )}
              </h4>

              {gameFilesLoading && (
                <div style={{ textAlign: 'center', padding: '30px 0', color: 'var(--ctp-overlay0)' }}>
                  <FontAwesomeIcon icon={faSpinner} spin style={{ fontSize: '24px', marginBottom: '10px' }} />
                  <p style={{ margin: 0 }}>Loading files...</p>
                </div>
              )}

              {!gameFilesLoading && gameFiles.length === 0 && supplementaryFiles.length === 0 && (
                <div style={{ textAlign: 'center', padding: '30px 0', color: 'var(--ctp-overlay0)' }}>
                  <FontAwesomeIcon icon={faFolder} style={{ fontSize: '24px', marginBottom: '10px', opacity: 0.5 }} />
                  <p style={{ margin: 0 }}>{t('noFilesFound')}</p>
                  {!folderExists && resolvedPath && (
                    <p style={{ margin: '8px 0 0 0', fontSize: '12px' }}>
                      Create the game folder first, then download or import files.
                    </p>
                  )}
                </div>
              )}

              {!gameFilesLoading && gameFiles.length > 0 && (
                <div style={{ display: 'flex', flexDirection: 'column', gap: '4px' }}>
                  {gameFiles.map((file, idx) => {
                    const ft = file.fileType || 'Main';
                    const badgeColor = ft === 'Patch' ? 'var(--ctp-blue)' : ft === 'DLC' ? 'var(--ctp-mauve)' : 'var(--ctp-green)';
                    return (
                    <div key={idx} style={{
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'space-between',
                      padding: '8px 12px',
                      background: idx % 2 === 0 ? 'var(--ctp-base)' : 'transparent',
                      borderRadius: '6px'
                    }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flex: 1, minWidth: 0 }}>
                        <FontAwesomeIcon icon={getFileIcon(file.extension)} style={{ color: 'var(--ctp-blue)', flexShrink: 0, width: '14px' }} />
                        <div style={{ minWidth: 0, flex: 1 }}>
                          <div style={{ color: 'var(--ctp-text)', fontSize: '13px', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap', display: 'flex', alignItems: 'center', gap: '6px' }} title={file.relativePath}>
                            {file.relativePath}
                            {ft !== 'Main' && (
                              <span style={{ fontSize: '9px', padding: '1px 6px', borderRadius: '8px', background: badgeColor, color: 'var(--ctp-base)', fontWeight: 700, flexShrink: 0 }}>
                                {ft === 'Patch' ? 'UPDATE' : 'DLC'}
                              </span>
                            )}
                          </div>
                        </div>
                      </div>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '12px', flexShrink: 0 }}>
                        <span style={{ color: 'var(--ctp-subtext0)', fontSize: '12px', minWidth: '70px', textAlign: 'right' }}>{file.formattedSize}</span>
                        <button
                          onClick={() => handleDownloadFile(file.relativePath)}
                          title={`Download ${file.name}`}
                          style={{
                            padding: '4px 10px',
                            background: 'var(--ctp-blue)',
                            color: 'var(--ctp-base)',
                            border: 'none',
                            borderRadius: '5px',
                            cursor: 'pointer',
                            fontSize: '11px',
                            fontWeight: 600,
                            display: 'flex',
                            alignItems: 'center',
                            gap: '4px'
                          }}
                        >
                          <FontAwesomeIcon icon={faDownload} />
                        </button>
                      </div>
                    </div>
                    );
                  })}
                </div>
              )}

              {/* Supplementary files from shared folders (Updates+DLCs, Patches+DLCs) */}
              {!gameFilesLoading && supplementaryFiles.length > 0 && (
                <div style={{ marginTop: '16px' }}>
                  <h5 style={{ margin: '0 0 8px 0', color: 'var(--ctp-subtext0)', fontSize: '12px', fontWeight: 600, textTransform: 'uppercase', letterSpacing: '0.5px' }}>
                    Linked Updates & DLCs ({supplementaryFiles.length})
                  </h5>
                  <div style={{ display: 'flex', flexDirection: 'column', gap: '4px' }}>
                    {supplementaryFiles.map((file, idx) => {
                      const badgeColor = file.fileType === 'Patch' ? 'var(--ctp-blue)' : 'var(--ctp-mauve)';
                      return (
                        <div key={`supp-${idx}`} style={{
                          display: 'flex',
                          alignItems: 'center',
                          justifyContent: 'space-between',
                          padding: '8px 12px',
                          background: idx % 2 === 0 ? 'var(--ctp-base)' : 'transparent',
                          borderRadius: '6px',
                          borderLeft: `3px solid ${badgeColor}`
                        }}>
                          <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flex: 1, minWidth: 0 }}>
                            <FontAwesomeIcon icon={getFileIcon(file.extension)} style={{ color: badgeColor, flexShrink: 0, width: '14px' }} />
                            <div style={{ minWidth: 0, flex: 1 }}>
                              <div style={{ color: 'var(--ctp-text)', fontSize: '13px', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap', display: 'flex', alignItems: 'center', gap: '6px' }} title={file.relativePath}>
                                {file.name}
                                <span style={{ fontSize: '9px', padding: '1px 6px', borderRadius: '8px', background: badgeColor, color: 'var(--ctp-base)', fontWeight: 700, flexShrink: 0 }}>
                                  {file.fileType === 'Patch' ? 'UPDATE' : 'DLC'}
                                </span>
                                {file.version && (
                                  <span style={{ fontSize: '10px', color: 'var(--ctp-subtext0)', fontWeight: 500 }}>{file.version}</span>
                                )}
                              </div>
                              {file.contentName && file.contentName !== file.name && (
                                <div style={{ color: 'var(--ctp-subtext0)', fontSize: '11px', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                                  {file.contentName}
                                </div>
                              )}
                            </div>
                          </div>
                          <div style={{ display: 'flex', alignItems: 'center', gap: '8px', flexShrink: 0 }}>
                            {file.serial && <span style={{ fontSize: '10px', color: 'var(--ctp-overlay0)', fontFamily: 'monospace' }}>{file.serial}</span>}
                            <span style={{ color: 'var(--ctp-subtext0)', fontSize: '12px', minWidth: '70px', textAlign: 'right' }}>{file.formattedSize}</span>
                          </div>
                        </div>
                      );
                    })}
                  </div>
                </div>
              )}
            </div>

            {/* Rename Updates & DLCs Section */}
            {supplementaryFiles.length > 0 && (
              <div style={{
                background: 'var(--ctp-surface0)',
                borderRadius: '10px',
                padding: '16px 20px',
                marginTop: '16px',
                border: '1px solid var(--ctp-surface1)'
              }}>
                <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: '12px' }}>
                  <h4 style={{ margin: 0, color: 'var(--ctp-text)', display: 'flex', alignItems: 'center', gap: '8px' }}>
                    <FontAwesomeIcon icon={faPen} style={{ color: 'var(--ctp-blue)' }} />
                    Rename Updates & DLCs
                  </h4>
                  <button
                    onClick={async () => {
                      if (!id) return;
                      setSupRenameLoading(true);
                      setSupRenamePreview(null);
                      setSupRenameResult(null);
                      try {
                        const res = await apiClient.get(`/resort/game/${id}/supplementary/rename/preview`);
                        if (res.data.operations && res.data.count > 0) {
                          setSupRenamePreview(res.data.operations);
                        } else {
                          setSupRenamePreview([]);
                        }
                      } catch (err) {
                        console.error('Supplementary rename preview error:', err);
                        setNotification({ message: 'Failed to load rename preview', type: 'error' });
                      } finally {
                        setSupRenameLoading(false);
                      }
                    }}
                    disabled={supRenameLoading || supRenameApplying}
                    style={{
                      padding: '6px 14px',
                      background: 'var(--ctp-surface2)',
                      color: 'var(--ctp-text)',
                      border: '1px solid var(--ctp-overlay0)',
                      borderRadius: '6px',
                      cursor: 'pointer',
                      fontSize: '12px',
                      display: 'flex',
                      alignItems: 'center',
                      gap: '6px'
                    }}
                  >
                    {supRenameLoading ? <FontAwesomeIcon icon={faSpinner} spin /> : <FontAwesomeIcon icon={faSearch} />}
                    Preview
                  </button>
                </div>

                {supRenamePreview !== null && supRenamePreview.length === 0 && !supRenameResult && (
                  <p style={{ color: 'var(--ctp-green)', fontSize: '13px', margin: 0 }}>
                    <FontAwesomeIcon icon={faCheck} style={{ marginRight: '6px' }} />
                    All update & DLC files are already correctly named.
                  </p>
                )}

                {supRenamePreview !== null && supRenamePreview.length > 0 && (
                  <div>
                    <div style={{ display: 'flex', flexDirection: 'column', gap: '4px', marginBottom: '12px', maxHeight: '200px', overflowY: 'auto' }}>
                      {supRenamePreview.map((op, idx) => {
                        const badgeColor = op.fileType === 'Patch' ? 'var(--ctp-blue)' : 'var(--ctp-mauve)';
                        return (
                          <div key={op.gameFileId || idx} style={{
                            padding: '6px 10px',
                            background: idx % 2 === 0 ? 'var(--ctp-base)' : 'transparent',
                            borderRadius: '4px',
                            fontSize: '12px',
                            borderLeft: `3px solid ${badgeColor}`
                          }}>
                            <div style={{ display: 'flex', alignItems: 'center', gap: '6px', marginBottom: '2px' }}>
                              <span style={{ fontSize: '9px', padding: '1px 5px', borderRadius: '6px', background: badgeColor, color: 'var(--ctp-base)', fontWeight: 700 }}>
                                {op.fileType === 'Patch' ? 'UPDATE' : 'DLC'}
                              </span>
                              {op.version && <span style={{ color: 'var(--ctp-subtext0)', fontSize: '10px' }}>{op.version}</span>}
                              {op.conflict && <span style={{ color: 'var(--ctp-red)', fontSize: '10px', fontWeight: 600 }}>CONFLICT</span>}
                              {op.status !== 'Pending' && (
                                <span style={{ color: op.status === 'Applied' ? 'var(--ctp-green)' : op.status === 'Failed' ? 'var(--ctp-red)' : 'var(--ctp-yellow)', fontSize: '10px', fontWeight: 600 }}>
                                  {op.status.toUpperCase()}
                                </span>
                              )}
                            </div>
                            <div style={{ color: 'var(--ctp-overlay0)', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }} title={op.currentFileName}>
                              {op.currentFileName}
                            </div>
                            <div style={{ color: 'var(--ctp-green)', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }} title={op.newFileName}>
                              → {op.newFileName}
                            </div>
                          </div>
                        );
                      })}
                    </div>
                    {!supRenameResult && (
                      <button
                        onClick={async () => {
                          if (!id) return;
                          setSupRenameApplying(true);
                          try {
                            const res = await apiClient.post(`/resort/game/${id}/supplementary/rename/apply`);
                            const data = res.data;
                            setSupRenameResult({
                              applied: data.applied || 0,
                              failed: data.failed || 0,
                              skipped: data.skipped || 0
                            });
                            if (data.operations) setSupRenamePreview(data.operations);
                            const filesRes = await apiClient.get(`/game/${id}/files`);
                            setGameFiles(filesRes.data.files || []);
                            setSupplementaryFiles(filesRes.data.supplementaryFiles || []);
                            setFileCounts(filesRes.data.counts || { main: 0, patches: 0, dlc: 0 });
                          } catch (err) {
                            console.error('Supplementary rename apply error:', err);
                            setNotification({ message: getErrorMessage(err, 'Failed to apply rename'), type: 'error' });
                          } finally {
                            setSupRenameApplying(false);
                          }
                        }}
                        disabled={supRenameApplying}
                        style={{
                          padding: '8px 18px',
                          background: 'var(--ctp-green)',
                          color: 'var(--ctp-base)',
                          border: 'none',
                          borderRadius: '6px',
                          cursor: 'pointer',
                          fontWeight: 600,
                          fontSize: '13px',
                          display: 'flex',
                          alignItems: 'center',
                          gap: '6px'
                        }}
                      >
                        {supRenameApplying ? <FontAwesomeIcon icon={faSpinner} spin /> : <FontAwesomeIcon icon={faCheck} />}
                        Apply Rename ({supRenamePreview.length} file{supRenamePreview.length !== 1 ? 's' : ''})
                      </button>
                    )}

                    {supRenameResult && (
                      <div style={{ display: 'flex', gap: '12px', fontSize: '12px', marginTop: '8px' }}>
                        {supRenameResult.applied > 0 && <span style={{ color: 'var(--ctp-green)' }}>✓ {supRenameResult.applied} renamed</span>}
                        {supRenameResult.skipped > 0 && <span style={{ color: 'var(--ctp-yellow)' }}>⊘ {supRenameResult.skipped} skipped</span>}
                        {supRenameResult.failed > 0 && <span style={{ color: 'var(--ctp-red)' }}>✗ {supRenameResult.failed} failed</span>}
                      </div>
                    )}
                  </div>
                )}
              </div>
            )}

            {/* Rename Files Section */}
            <div style={{
              background: 'var(--ctp-surface0)',
              borderRadius: '10px',
              padding: '16px 20px',
              marginTop: '16px',
              border: '1px solid var(--ctp-surface1)'
            }}>
              <div style={{ display: 'flex', alignItems: 'center', justifyContent: 'space-between', marginBottom: '12px' }}>
                <h4 style={{ margin: 0, color: 'var(--ctp-text)', display: 'flex', alignItems: 'center', gap: '8px' }}>
                  <FontAwesomeIcon icon={faPen} style={{ color: 'var(--ctp-mauve)' }} />
                  Rename Files
                </h4>
                <button
                  onClick={async () => {
                    if (!id) return;
                    setRenameLoading(true);
                    setRenamePreview(null);
                    setRenameResult(null);
                    try {
                      const res = await apiClient.get(`/resort/game/${id}/rename/preview`);
                      if (res.data.operations) {
                        setRenamePreview(res.data.operations);
                      } else {
                        setRenamePreview([]);
                        setRenameResult({ applied: 0, failed: 0, skipped: 0 });
                      }
                    } catch (err) {
                      console.error('Rename preview error:', err);
                      setNotification({ message: 'Failed to load rename preview', type: 'error' });
                    } finally {
                      setRenameLoading(false);
                    }
                  }}
                  disabled={renameLoading || renameApplying}
                  style={{
                    padding: '6px 14px',
                    background: 'var(--ctp-surface2)',
                    color: 'var(--ctp-text)',
                    border: '1px solid var(--ctp-overlay0)',
                    borderRadius: '6px',
                    cursor: 'pointer',
                    fontSize: '12px',
                    fontWeight: 600,
                    display: 'flex',
                    alignItems: 'center',
                    gap: '6px'
                  }}
                >
                  {renameLoading ? <FontAwesomeIcon icon={faSpinner} spin /> : <FontAwesomeIcon icon={faSearch} />}
                  Preview
                </button>
              </div>

              {renamePreview !== null && renamePreview.length === 0 && !renameResult && (
                <p style={{ color: 'var(--ctp-green)', fontSize: '13px', margin: 0 }}>
                  <FontAwesomeIcon icon={faCheck} style={{ marginRight: '6px' }} />
                  All files are already correctly named.
                </p>
              )}

              {renamePreview !== null && renamePreview.length > 0 && (
                <div>
                  <div style={{ display: 'flex', flexDirection: 'column', gap: '4px', marginBottom: '12px', maxHeight: '200px', overflowY: 'auto' }}>
                    {renamePreview.map((op, idx) => (
                      <div key={op.id || idx} style={{
                        padding: '6px 10px',
                        background: idx % 2 === 0 ? 'var(--ctp-base)' : 'transparent',
                        borderRadius: '4px',
                        fontSize: '12px'
                      }}>
                        <div style={{ display: 'flex', alignItems: 'center', gap: '6px' }}>
                          <span style={{ color: 'var(--ctp-subtext0)', fontWeight: 600, minWidth: '80px' }}>{op.type}</span>
                          {op.status === 'Applied' ? (
                            <FontAwesomeIcon icon={faCheck} style={{ color: 'var(--ctp-green)', fontSize: '10px' }} />
                          ) : op.conflict ? (
                            <span style={{ color: 'var(--ctp-yellow)', fontSize: '10px' }}>⚠ {op.conflict}</span>
                          ) : null}
                        </div>
                        <div style={{ color: 'var(--ctp-red)', marginTop: '2px', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }} title={op.sourcePath}>
                          {op.sourcePath.split('/').pop() || op.sourcePath}
                        </div>
                        <div style={{ color: 'var(--ctp-green)', marginTop: '1px', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }} title={op.targetPath}>
                          → {op.targetPath.split('/').pop() || op.targetPath}
                        </div>
                      </div>
                    ))}
                  </div>

                  {!renameResult && (
                    <button
                      onClick={async () => {
                        if (!id) return;
                        setRenameApplying(true);
                        try {
                          const res = await apiClient.post(`/resort/game/${id}/rename/apply`);
                          const plan = res.data;
                          setRenameResult({
                            applied: plan.appliedCount || 0,
                            failed: plan.failedCount || 0,
                            skipped: plan.skippedCount || 0
                          });
                          if (plan.operations) setRenamePreview(plan.operations);
                          // Reload game files after rename
                          const filesRes = await apiClient.get(`/game/${id}/files`);
                          setGameFiles(filesRes.data.files || []);
                          setResolvedPath(filesRes.data.resolvedPath || null);
                          setFolderExists(filesRes.data.folderExists ?? false);
                          setGameFilesTotalSize(filesRes.data.totalSize || '');
                        } catch (err) {
                          console.error('Rename apply error:', err);
                          setNotification({ message: getErrorMessage(err, 'Failed to apply rename'), type: 'error' });
                        } finally {
                          setRenameApplying(false);
                        }
                      }}
                      disabled={renameApplying}
                      style={{
                        padding: '8px 18px',
                        background: 'var(--ctp-green)',
                        color: 'var(--ctp-base)',
                        border: 'none',
                        borderRadius: '6px',
                        cursor: 'pointer',
                        fontSize: '13px',
                        fontWeight: 600,
                        display: 'flex',
                        alignItems: 'center',
                        gap: '6px'
                      }}
                    >
                      {renameApplying ? <FontAwesomeIcon icon={faSpinner} spin /> : <FontAwesomeIcon icon={faCheck} />}
                      Apply Rename ({renamePreview.length} operation{renamePreview.length !== 1 ? 's' : ''})
                    </button>
                  )}

                  {renameResult && (
                    <div style={{ fontSize: '13px', display: 'flex', gap: '16px', marginTop: '8px' }}>
                      <span style={{ color: 'var(--ctp-green)' }}>Applied: {renameResult.applied}</span>
                      {renameResult.failed > 0 && <span style={{ color: 'var(--ctp-red)' }}>Failed: {renameResult.failed}</span>}
                      {renameResult.skipped > 0 && <span style={{ color: 'var(--ctp-yellow)' }}>Skipped: {renameResult.skipped}</span>}
                    </div>
                  )}
                </div>
              )}
            </div>
          </div>
        )
      }

      {
        activeTab === 'patches' && game && (
          <div className="game-files-section" style={{ marginTop: '20px' }}>
            {/* Patches Folder Path */}
            <div style={{
              background: 'var(--ctp-surface0)',
              borderRadius: '10px',
              padding: '16px 20px',
              marginBottom: '16px',
              border: '1px solid var(--ctp-surface1)'
            }}>
              <h4 style={{ margin: '0 0 10px 0', color: 'var(--ctp-text)', display: 'flex', alignItems: 'center', gap: '8px' }}>
                <FontAwesomeIcon icon={faFolderOpen} style={{ color: 'var(--ctp-peach)' }} />
                {t('patchesFolder')}
              </h4>
              {patchesFolder ? (
                <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flexWrap: 'wrap' }}>
                  <code style={{ background: 'var(--ctp-surface1)', padding: '4px 10px', borderRadius: '6px', fontSize: '12px', color: 'var(--ctp-text)', flex: 1, minWidth: 0, overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }}>
                    {patchesFolder}
                  </code>
                  {patchesFolderExists ? (
                    <span style={{ fontSize: '11px', color: 'var(--ctp-green)', display: 'flex', alignItems: 'center', gap: '4px', flexShrink: 0 }}>
                      <FontAwesomeIcon icon={faCheck} /> Folder exists
                    </span>
                  ) : (
                    <button
                      onClick={handleCreatePatchesFolder}
                      disabled={creatingPatchesFolder}
                      style={{
                        padding: '5px 14px',
                        background: 'var(--ctp-blue)',
                        color: 'var(--ctp-base)',
                        border: 'none',
                        borderRadius: '6px',
                        cursor: creatingPatchesFolder ? 'not-allowed' : 'pointer',
                        fontSize: '12px',
                        fontWeight: 600,
                        display: 'flex',
                        alignItems: 'center',
                        gap: '6px',
                        flexShrink: 0
                      }}
                    >
                      {creatingPatchesFolder ? (
                        <><FontAwesomeIcon icon={faSpinner} spin /> Creating...</>
                      ) : (
                        <><FontAwesomeIcon icon={faFolder} /> {t('createPatchesFolder')}</>
                      )}
                    </button>
                  )}
                </div>
              ) : (
                <p style={{ margin: 0, fontSize: '12px', color: 'var(--ctp-overlay0)' }}>
                  Configure Library Folder in Media Management settings to resolve game paths.
                </p>
              )}
            </div>

            {/* Main Game Info */}
            {resolvedPath && (
              <div style={{
                background: 'var(--ctp-surface0)',
                borderRadius: '10px',
                padding: '12px 20px',
                marginBottom: '16px',
                border: '1px solid var(--ctp-surface1)',
                display: 'flex',
                alignItems: 'center',
                gap: '10px'
              }}>
                <FontAwesomeIcon icon={faGamepad} style={{ color: 'var(--ctp-green)', flexShrink: 0 }} />
                <div>
                  <div style={{ fontSize: '12px', color: 'var(--ctp-subtext0)', fontWeight: 600, textTransform: 'uppercase', letterSpacing: '0.05em' }}>{t('mainGame')}</div>
                  <code style={{ fontSize: '12px', color: 'var(--ctp-text)' }}>{resolvedPath}</code>
                </div>
              </div>
            )}

            {/* Patch Files List */}
            <div style={{
              background: 'var(--ctp-surface0)',
              borderRadius: '10px',
              padding: '16px 20px',
              border: '1px solid var(--ctp-surface1)'
            }}>
              <h4 style={{ margin: '0 0 12px 0', color: 'var(--ctp-text)', display: 'flex', alignItems: 'center', gap: '8px' }}>
                <FontAwesomeIcon icon={faDownload} style={{ color: 'var(--ctp-blue)' }} />
                {t('patchFiles')}
                {patchesTotalSize && <span style={{ fontSize: '12px', color: 'var(--ctp-subtext0)', fontWeight: 400 }}>({patchFiles.length} files, {patchesTotalSize})</span>}
              </h4>

              {patchesLoading && (
                <div style={{ textAlign: 'center', padding: '30px 0', color: 'var(--ctp-overlay0)' }}>
                  <FontAwesomeIcon icon={faSpinner} spin style={{ fontSize: '24px', marginBottom: '10px' }} />
                  <p style={{ margin: 0 }}>Loading patches...</p>
                </div>
              )}

              {!patchesLoading && patchFiles.length === 0 && (
                <div style={{ textAlign: 'center', padding: '30px 0', color: 'var(--ctp-overlay0)' }}>
                  <FontAwesomeIcon icon={faFolder} style={{ fontSize: '24px', marginBottom: '10px', opacity: 0.5 }} />
                  <p style={{ margin: 0 }}>{t('noPatchesFound')}</p>
                  {!patchesFolderExists && patchesFolder && (
                    <p style={{ margin: '8px 0 0 0', fontSize: '12px' }}>
                      Create the Patches folder first, then add patch files.
                    </p>
                  )}
                </div>
              )}

              {!patchesLoading && patchFiles.length > 0 && (
                <div style={{ display: 'flex', flexDirection: 'column', gap: '4px' }}>
                  {patchFiles.map((file, idx) => (
                    <div key={idx} style={{
                      display: 'flex',
                      alignItems: 'center',
                      justifyContent: 'space-between',
                      padding: '8px 12px',
                      background: idx % 2 === 0 ? 'var(--ctp-base)' : 'transparent',
                      borderRadius: '6px'
                    }}>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '10px', flex: 1, minWidth: 0 }}>
                        <FontAwesomeIcon icon={getFileIcon(file.extension)} style={{ color: 'var(--ctp-blue)', flexShrink: 0, width: '14px' }} />
                        <div style={{ minWidth: 0, flex: 1 }}>
                          <div style={{ color: 'var(--ctp-text)', fontSize: '13px', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap' }} title={file.relativePath}>
                            {file.relativePath}
                          </div>
                        </div>
                      </div>
                      <div style={{ display: 'flex', alignItems: 'center', gap: '12px', flexShrink: 0 }}>
                        <span style={{ color: 'var(--ctp-subtext0)', fontSize: '12px', minWidth: '70px', textAlign: 'right' }}>{file.formattedSize}</span>
                      </div>
                    </div>
                  ))}
                </div>
              )}
            </div>
          </div>
        )
      }

      {
        activeTab === 'media' && game && (
          <div className="game-files-section" style={{ marginTop: '20px' }}>
            {localMediaLoading ? (
              <div style={{ textAlign: 'center', padding: '40px', color: 'var(--ctp-subtext0)' }}>
                <FontAwesomeIcon icon={faSpinner} spin size="2x" />
                <div style={{ marginTop: '12px' }}>{t('loading')}</div>
              </div>
            ) : localImages.length === 0 && localVideos.length === 0 ? (
              <div style={{
                textAlign: 'center', padding: '40px', color: 'var(--ctp-subtext0)',
                background: 'var(--ctp-surface0)', borderRadius: '10px', border: '1px solid var(--ctp-surface1)'
              }}>
                <FontAwesomeIcon icon={faFolder} size="2x" style={{ marginBottom: '12px', opacity: 0.5 }} />
                <div>{t('noLocalMedia') || 'No local images or videos found.'}</div>
                <div style={{ fontSize: '12px', marginTop: '8px', opacity: 0.7 }}>
                  {t('localMediaHint') || 'Place files in images/ and videos/ folders next to your ROM files (RetroBat/Batocera convention).'}
                </div>
              </div>
            ) : (
              <>
                {/* Videos */}
                {localVideos.length > 0 && (
                  <div style={{ marginBottom: '20px' }}>
                    <h4 style={{ margin: '0 0 12px 0', color: 'var(--ctp-text)', display: 'flex', alignItems: 'center', gap: '8px' }}>
                      <FontAwesomeIcon icon={faGamepad} style={{ color: 'var(--ctp-mauve)' }} />
                      {t('videos') || 'Videos'} ({localVideos.length})
                    </h4>
                    <div style={{ display: 'flex', flexDirection: 'column', gap: '12px' }}>
                      {localVideos.map((video, idx) => (
                        <div key={idx} style={{
                          background: 'var(--ctp-surface0)', borderRadius: '10px', overflow: 'hidden',
                          border: '1px solid var(--ctp-surface1)'
                        }}>
                          <div style={{ padding: '8px 12px', fontSize: '12px', color: 'var(--ctp-subtext0)', display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                            <span>{video.fileName}</span>
                            <span style={{
                              background: 'var(--ctp-mauve)', color: 'var(--ctp-base)',
                              padding: '2px 8px', borderRadius: '4px', fontSize: '11px', fontWeight: 600
                            }}>{video.type}</span>
                          </div>
                          <video
                            controls
                            preload="metadata"
                            style={{ width: '100%', maxHeight: '400px', background: '#000' }}
                          >
                            <source src={video.url} type="video/mp4" />
                          </video>
                        </div>
                      ))}
                    </div>
                  </div>
                )}

                {/* Images */}
                {localImages.length > 0 && (
                  <div>
                    <h4 style={{ margin: '0 0 12px 0', color: 'var(--ctp-text)', display: 'flex', alignItems: 'center', gap: '8px' }}>
                      <FontAwesomeIcon icon={faFile} style={{ color: 'var(--ctp-blue)' }} />
                      {t('images') || 'Images'} ({localImages.length})
                    </h4>
                    <div style={{
                      display: 'grid',
                      gridTemplateColumns: 'repeat(auto-fill, minmax(180px, 1fr))',
                      gap: '12px'
                    }}>
                      {localImages.map((img, idx) => (
                        <div key={idx} style={{
                          background: 'var(--ctp-surface0)', borderRadius: '10px', overflow: 'hidden',
                          border: '1px solid var(--ctp-surface1)', cursor: 'pointer',
                          transition: 'transform 0.15s ease, box-shadow 0.15s ease'
                        }}
                          onClick={() => setSelectedLocalImage(img.url)}
                          onMouseEnter={e => { e.currentTarget.style.transform = 'scale(1.02)'; e.currentTarget.style.boxShadow = '0 4px 16px rgba(0,0,0,0.3)'; }}
                          onMouseLeave={e => { e.currentTarget.style.transform = 'scale(1)'; e.currentTarget.style.boxShadow = 'none'; }}
                        >
                          <img
                            src={img.url}
                            alt={img.fileName}
                            style={{ width: '100%', height: '180px', objectFit: 'cover', display: 'block' }}
                            loading="lazy"
                          />
                          <div style={{ padding: '8px 10px', display: 'flex', justifyContent: 'space-between', alignItems: 'center' }}>
                            <span style={{ fontSize: '11px', color: 'var(--ctp-subtext0)', overflow: 'hidden', textOverflow: 'ellipsis', whiteSpace: 'nowrap', flex: 1 }}>
                              {img.fileName}
                            </span>
                            <span style={{
                              background: 'var(--ctp-blue)', color: 'var(--ctp-base)',
                              padding: '2px 6px', borderRadius: '4px', fontSize: '10px', fontWeight: 600, flexShrink: 0, marginLeft: '6px'
                            }}>{img.type}</span>
                          </div>
                        </div>
                      ))}
                    </div>
                  </div>
                )}
              </>
            )}

            {/* Lightbox */}
            {selectedLocalImage && (
              <div
                style={{
                  position: 'fixed', top: 0, left: 0, right: 0, bottom: 0, zIndex: 9999,
                  background: 'rgba(0,0,0,0.85)', display: 'flex', alignItems: 'center', justifyContent: 'center',
                  cursor: 'pointer'
                }}
                onClick={() => setSelectedLocalImage(null)}
              >
                <img
                  src={selectedLocalImage}
                  alt=""
                  style={{ maxWidth: '90vw', maxHeight: '90vh', objectFit: 'contain', borderRadius: '8px' }}
                  onClick={e => e.stopPropagation()}
                />
                <button
                  onClick={() => setSelectedLocalImage(null)}
                  style={{
                    position: 'absolute', top: '20px', right: '20px',
                    background: 'rgba(0,0,0,0.5)', color: '#fff', border: 'none',
                    borderRadius: '50%', width: '40px', height: '40px', fontSize: '20px',
                    cursor: 'pointer', display: 'flex', alignItems: 'center', justifyContent: 'center'
                  }}
                >&times;</button>
              </div>
            )}
          </div>
        )
      }

      <div className="back-link">
        <Link to={backUrl}>{backLabel}</Link>
      </div>

      {
        showCorrectionModal && game && (
          <GameCorrectionModal
            game={game}
            language={language}
            onClose={() => setShowCorrectionModal(false)}
            onSave={handleCorrectionSave}
          />
        )
      }

      <Modal
        isOpen={!!conflict}
        onClose={() => setConflict(null)}
        title={t('conflictTitle') || 'Duplicate title'}
        footer={
          <>
            <button className="btn-secondary" onClick={() => setConflict(null)} disabled={conflictBusy}>
              {t('cancel') || 'Cancel'}
            </button>
            <button className="btn-secondary" onClick={resolveWithRename} disabled={conflictBusy}>
              {t('conflictRename') || 'Rename this one'}
            </button>
            <button className="btn-primary" onClick={resolveWithMerge} disabled={conflictBusy}>
              {t('conflictMerge') || `Merge into #${conflict?.otherGameId ?? '?'}`}
            </button>
          </>
        }
      >
        <p style={{ marginBottom: '0.75rem' }}>{conflict?.message}</p>
        {conflict?.otherGameTitle && (
          <p style={{ color: 'var(--text-secondary)', fontSize: '0.9rem' }}>
            <strong>#{conflict.otherGameId}</strong> - {conflict.otherGameTitle}
          </p>
        )}
        {conflict?.otherGamePath && (
          <p style={{ color: 'var(--text-muted)', fontSize: '0.8rem' }}>
            <code>{conflict.otherGamePath}</code>
          </p>
        )}
      </Modal>

      <Modal
        isOpen={showInstallWarning}
        onClose={() => setShowInstallWarning(false)}
        title={t('installWarningTitle')}
        footer={
          <>
            <button className="btn-secondary" onClick={() => setShowInstallWarning(false)}>{t('cancel')}</button>
            <button className="btn-danger" onClick={confirmInstall}>{t('confirmInstall')}</button>
          </>
        }
      >
        <p style={{ color: 'var(--ctp-text)', lineHeight: '1.6', margin: 0 }}>{t('installWarningBody')}</p>
      </Modal>

      {showCollections && (
        <CollectionPicker gameId={game.id} gameTitle={game.title} onClose={() => setShowCollections(false)} />
      )}

      <Modal
        isOpen={showMissingBios}
        onClose={() => setShowMissingBios(false)}
        title={t('missingBiosTitle')}
      >
        <p>{(emulatorConfig?.missingBios?.files.length ?? 0) > 1 ? t('missingBiosRegion') : t('missingBiosBody')}</p>
        <ul style={{ margin: '0.75rem 0', paddingLeft: '1.25rem' }}>
          {emulatorConfig?.missingBios?.files.map(file => <li key={file}><code>{file}</code></li>)}
        </ul>
        <p>{t('biosPath')}: <code>{emulatorConfig?.missingBios?.directory}</code></p>
      </Modal>

      {showEmulator && game && emulatorConfig && (
        <EmulatorPlayer
          romUrl={emulatorConfig.romUrl}
          biosUrl={emulatorConfig.biosUrl}
          gameTitle={game.title}
          platform={game.platform?.slug || ''}
          platformName={game.platform?.name || 'Unknown'}
          gameId={game.id}
          onClose={() => setShowEmulator(false)}
        />
      )}

      {/* Notes Editor Modal */}
      <Modal
        isOpen={showNotesEditor}
        onClose={() => setShowNotesEditor(false)}
        title={t('editNotes') || 'Edit Notes'}
        maxWidth="600px"
        footer={
          <>
            <button className="btn-secondary" onClick={() => setShowNotesEditor(false)}>{t('cancel')}</button>
            <button className="btn-primary" onClick={handleSaveNotes} style={{ backgroundColor: 'var(--ctp-blue)', color: 'var(--ctp-base)' }}>{t('save')}</button>
          </>
        }
      >
        <textarea
          value={editedNotes}
          onChange={(e) => setEditedNotes(e.target.value)}
          placeholder={t('notesPlaceholder') || 'Add your personal notes about this game...'}
          style={{ 
            width: '100%', 
            minHeight: '200px', 
            backgroundColor: 'var(--ctp-surface0)', 
            border: '1px solid var(--ctp-surface1)', 
            borderRadius: '8px', 
            padding: '12px',
            color: 'var(--ctp-text)',
            fontSize: '14px',
            resize: 'vertical'
          }}
        />
      </Modal>

      {/* Tag Picker Modal */}
      <Modal
        isOpen={showTagPicker}
        onClose={() => setShowTagPicker(false)}
        title={t('addTag') || 'Add Tag'}
        maxWidth="400px"
      >
        {/* Existing Tags */}
        {allTags.length > 0 && (
          <div style={{ marginBottom: '15px' }}>
            <p style={{ color: 'var(--ctp-subtext0)', marginBottom: '8px', fontSize: '14px' }}>{t('existingTags') || 'Existing Tags'}:</p>
            <div style={{ display: 'flex', gap: '8px', flexWrap: 'wrap' }}>
              {allTags.filter((at: GameTag) => !tags.some((tg: GameTag) => tg.id === at.id)).map((tag: GameTag) => (
                <button
                  key={tag.id}
                  onClick={() => handleAddTag(tag.id)}
                  style={{
                    backgroundColor: tag.color || 'var(--ctp-surface1)',
                    padding: '6px 12px',
                    borderRadius: '12px',
                    border: 'none',
                    cursor: 'pointer',
                    fontSize: '12px',
                    color: 'var(--ctp-base)'
                  }}
                >
                  {tag.name}
                </button>
              ))}
            </div>
          </div>
        )}

        {/* Create New Tag */}
        <div>
          <p style={{ color: 'var(--ctp-subtext0)', marginBottom: '8px', fontSize: '14px' }}>{t('createNewTag') || 'Create New Tag'}:</p>
          <div style={{ display: 'flex', gap: '8px' }}>
            <input
              type="text"
              value={newTagName}
              onChange={(e) => setNewTagName(e.target.value)}
              maxLength={50}
              placeholder={t('tagName') || 'Tag name...'}
              style={{
                flex: 1,
                backgroundColor: 'var(--ctp-surface0)',
                border: '1px solid var(--ctp-surface1)',
                borderRadius: '4px',
                padding: '8px 12px',
                color: 'var(--ctp-text)'
              }}
              onKeyPress={(e) => e.key === 'Enter' && newTagName.trim() && handleAddTag(undefined, newTagName.trim())}
            />
            <button
              onClick={() => newTagName.trim() && handleAddTag(undefined, newTagName.trim())}
              disabled={!newTagName.trim()}
              style={{
                backgroundColor: newTagName.trim() ? 'var(--ctp-green)' : 'var(--ctp-surface1)',
                color: 'var(--ctp-base)',
                border: 'none',
                borderRadius: '4px',
                padding: '8px 16px',
                cursor: newTagName.trim() ? 'pointer' : 'not-allowed'
              }}
            >
              <FontAwesomeIcon icon={faPlus} />
            </button>
          </div>
        </div>
      </Modal>

      {/* Platform Selection Modal */}
      <Modal
        isOpen={showPlatformModal && !!pendingDownload}
        onClose={() => { setShowPlatformModal(false); setPendingDownload(null); }}
        title={t('selectPlatform') || 'Select Platform'}
        maxWidth="500px"
        footer={
          <>
            <button className="btn-secondary" onClick={() => { setShowPlatformModal(false); setPendingDownload(null); }}>
              {t('cancel')}
            </button>
            <button className="btn-primary" onClick={confirmDownload} disabled={!selectedPlatform} style={{ backgroundColor: selectedPlatform ? 'var(--ctp-green)' : 'var(--ctp-surface1)', color: selectedPlatform ? 'var(--ctp-base)' : 'var(--ctp-overlay0)' }}>
              <FontAwesomeIcon icon={faDownload} style={{ marginRight: '8px' }} />
              {t('startDownload') || 'Start Download'}
            </button>
          </>
        }
      >
        <p style={{ color: 'var(--ctp-subtext0)', marginBottom: '15px', fontSize: '0.9em' }}>
          {t('platformSelectionDesc') || 'Choose the target platform folder for this download. The file will be organized accordingly.'}
        </p>
        
        {pendingDownload?.detectedPlatform && (
          <div style={{ 
            backgroundColor: 'var(--ctp-surface0)', 
            padding: '10px 15px', 
            borderRadius: '8px', 
            marginBottom: '15px',
            display: 'flex',
            alignItems: 'center',
            gap: '10px'
          }}>
            <span style={{ color: 'var(--ctp-subtext0)' }}>{t('detectedPlatform') || 'Detected'}:</span>
            <span style={{ 
              backgroundColor: 'var(--ctp-blue)', 
              color: 'var(--ctp-base)', 
              padding: '4px 12px', 
              borderRadius: '4px',
              fontWeight: 600
            }}>
              {pendingDownload.detectedPlatform}
            </span>
          </div>
        )}

        <label style={{ display: 'block', marginBottom: '8px', color: 'var(--ctp-text)' }}>
          {t('targetPlatform') || 'Target Platform'}
        </label>
        <select
          value={selectedPlatform}
          onChange={(e) => setSelectedPlatform(e.target.value)}
          style={{
            width: '100%',
            padding: '10px 12px',
            backgroundColor: 'var(--ctp-surface0)',
            border: '1px solid var(--ctp-surface1)',
            borderRadius: '8px',
            color: 'var(--ctp-text)',
            fontSize: '14px',
            marginBottom: '20px'
          }}
        >
          <option value="" disabled>{t('selectPlatform') || 'Select Platform...'}</option>
          {availablePlatforms.map(platform => (
            <option key={platform.id} value={platform.folder}>
              {platform.name} ({platform.folder})
            </option>
          ))}
        </select>
        {otherPlatformHint(selectedPlatform) && (
          <p style={{ color: 'var(--ctp-peach)', margin: '-10px 0 0 0', fontSize: '0.9em' }}>
            {otherPlatformHint(selectedPlatform)}
          </p>
        )}
      </Modal>
    </div >
  );
};

export default GameDetails;
