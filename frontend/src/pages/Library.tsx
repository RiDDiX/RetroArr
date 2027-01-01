import React, { useState, useEffect, useMemo, useCallback, useRef } from 'react';
import { useNavigate, useSearchParams } from 'react-router-dom';
import apiClient, { gamesApi, reviewsApi, mediaApi, monitorApi, getErrorMessage, isAxiosError, isConflict, MetadataRescanStatus, GameListDto, GameStatus, BulkReviewData, ProtonDbRefreshStatus, PlatformMonitorCount } from '../api/client';
import GameCard from '../components/GameCard';
import ContextMenu from '../components/ContextMenu';
import CollectionPicker from '../components/CollectionPicker';
import { EmptyState } from '../components/retro';
import { useGridNavigation } from '../hooks/useGridNavigation';
import { Modal, ConfirmDialog } from '../components/ui';
import PlatformIcon from '../components/PlatformIcon';
import { t, getLanguage } from '../i18n/translations';
import './Library.css';
import { FontAwesomeIcon } from '@fortawesome/react-fontawesome';
import { faTrash, faThLarge, faBars, faGlobe, faGamepad, faSync, faSearch, faChevronDown, faChevronRight, faFolderOpen, faDatabase, faBookmark, faPlus } from '@fortawesome/free-solid-svg-icons';

interface Game {
  id: number;
  title: string;
  year: number;
  overview?: string;
  images: {
    coverUrl?: string;
  };
  rating?: number;
  genres: string[];
  platformId?: number;
  platform?: { id?: number; name: string };
  status: GameStatus;
  steamId?: number;
  igdbId?: number;
  path?: string;
  region?: string;
  languages?: string;
  revision?: string;
  protonDbTier?: string;
  missingSince?: string | null;
  monitored?: boolean;
}

interface SearchResult {
  id: number;
  title: string;
  overview?: string;
  images: {
    coverUrl?: string;
  };
  year?: number;
  igdbId?: number;
  availablePlatforms?: string[];
  availablePlatformIds?: number[];
}

interface Platform {
  id: number;
  name: string;
  slug: string;
  folderName?: string;
  category?: string;
  igdbPlatformId?: number;
  enabled?: boolean;
  preferredMetadataSource?: string;
}

const Library: React.FC = () => {
  const navigate = useNavigate();
  const gridRef = useRef<HTMLDivElement>(null);
  useGridNavigation(gridRef);
  const [searchParams, setSearchParams] = useSearchParams();
  const [platforms, setPlatforms] = useState<Platform[]>([]);
  const [selectedPlatform, setSelectedPlatform] = useState(searchParams.get('platform') || '');

  const handlePlatformChange = (platformId: string) => {
    setSelectedPlatform(platformId);
    setCurrentPage(1);
    if (platformId) {
      setSearchParams({ platform: platformId }, { replace: true });
    } else {
      setSearchParams({}, { replace: true });
    }
  };

  const [sortOrder, setSortOrder] = useState<'asc' | 'desc' | 'release-desc' | 'release-asc' | 'added-desc' | 'added-asc' | 'protondb' | 'protondb-desc'>('asc');
  const [missingOnly, setMissingOnly] = useState<boolean>(false);
  const [protonFilter, setProtonFilter] = useState<string>('');
  const [searchQuery, setSearchQuery] = useState('');
  const [searchResults, setSearchResults] = useState<SearchResult[]>([]);
  const [isSearching, setIsSearching] = useState(false);
  const [showSearchResults, setShowSearchResults] = useState(false);
  const [pagedGames, setPagedGames] = useState<GameListDto[]>([]);
  const [totalItems, setTotalItems] = useState(0);
  const [totalPages, setTotalPages] = useState(0);
  const [bulkReviews, setBulkReviews] = useState<Record<number, BulkReviewData>>({});
  const [viewMode, setViewMode] = useState<'grid' | 'list'>('grid');
  const [, setForceUpdateCounter] = useState(0); // Force re-render trigger
  const [isIgdbConfigured, setIsIgdbConfigured] = useState(true); // Assume true until check
  const [showClearConfirm, setShowClearConfirm] = useState(false);
  const [showPlatformPicker, setShowPlatformPicker] = useState(false);
  const [pendingGameToAdd, setPendingGameToAdd] = useState<SearchResult | null>(null);
  const [selectedAddPlatform, setSelectedAddPlatform] = useState<number | null>(null);
  const [allPlatforms, setAllPlatforms] = useState<Platform[]>([]);
  const [sidebarCollapsed, setSidebarCollapsed] = useState(false);
  const [collapsedCategories, setCollapsedCategories] = useState<Set<string>>(new Set());
  const [platformScanning, setPlatformScanning] = useState(false);
  const [metadataRescanning, setMetadataRescanning] = useState(false);
  const [rescanStatus, setRescanStatus] = useState<MetadataRescanStatus | null>(null);
  const [showScraperChoice, setShowScraperChoice] = useState<{ platformId: number; missingOnly: boolean } | null>(null);
  const [selectedScraper, setSelectedScraper] = useState<'igdb' | 'screenscraper'>('igdb');

  // ProtonDB refresh state
  const [protonRefreshing, setProtonRefreshing] = useState(false);
  const [protonRefreshStatus, setProtonRefreshStatus] = useState<ProtonDbRefreshStatus | null>(null);
  const protonPollRef = useRef<ReturnType<typeof setInterval> | null>(null);
  
  // Pagination state
  const [currentPage, setCurrentPage] = useState(1);
  const [itemsPerPage, setItemsPerPage] = useState(() => {
    const saved = localStorage.getItem('libraryItemsPerPage');
    return saved ? Math.min(parseInt(saved, 10) || 50, 250) : 50;
  });
  const itemsPerPageOptions = [10, 25, 50, 100, 250];
  const rescanPollRef = useRef<ReturnType<typeof setInterval> | null>(null);
  const scanPollRef = useRef<ReturnType<typeof setInterval> | null>(null);

  // Refs to the latest loaders so the LIBRARY_UPDATED_EVENT handler (which
  // captures once at mount) always calls the current-filters version.
  const loadPagedGamesRef = useRef<() => void>(() => {});
  const loadPlatformCountsRef = useRef<() => void>(() => {});

  // Platform game counts from a lightweight total query
  const [platformGameCounts, setPlatformGameCounts] = useState<Record<string, number>>({});
  const [platformMonitorCounts, setPlatformMonitorCounts] = useState<Record<string, PlatformMonitorCount>>({});
  const [platformMonitorBusy, setPlatformMonitorBusy] = useState(false);

  // Adapter: convert GameListDto to the Game shape expected by GameCard
  const dtoToCardGame = useCallback((dto: GameListDto): Game => ({
    id: dto.id,
    title: dto.title,
    year: dto.year,
    images: { coverUrl: dto.coverUrl },
    rating: dto.rating,
    genres: dto.genres,
    platformId: dto.platformId,
    platform: dto.platformName ? { id: dto.platformId, name: dto.platformName } : undefined,
    status: dto.status,
    steamId: dto.steamId,
    path: dto.path,
    region: dto.region,
    languages: dto.languages,
    revision: dto.revision,
    igdbId: dto.igdbId,
    protonDbTier: dto.protonDbTier,
    missingSince: dto.missingSince,
    monitored: dto.monitored,
  }), []);

  const [contextMenu, setContextMenu] = useState<{ x: number, y: number, visible: boolean, game: Game | null }>({
    x: 0,
    y: 0,
    visible: false,
    game: null
  });

  const [collectionGame, setCollectionGame] = useState<Game | null>(null);

  const language = getLanguage();

  const handleContextMenu = (e: React.MouseEvent, game: Game) => {
    e.preventDefault();
    e.stopPropagation();
    console.log('Right click detected for game:', game.title);
    setContextMenu({
      x: e.clientX,
      y: e.clientY,
      visible: true,
      game
    });
  };

  const handleDeleteGame = async (game: Game | GameListDto) => {
    try {
      await apiClient.delete(`/game/${game.id}`);
      await loadPagedGames();
      await loadPlatformCounts();
      window.dispatchEvent(new Event('LIBRARY_UPDATED_EVENT'));
    } catch (error: unknown) {
      console.error('Error deleting game:', error);
    }
  };

  // Server-side paginated game loader
  const loadSeq = useRef(0);
  const loadPagedGames = useCallback(async (page?: number, size?: number, platform?: string, sort?: string) => {
    const seq = ++loadSeq.current;
    try {
      const p = page ?? currentPage;
      const s = size ?? itemsPerPage;
      const pid = platform ?? selectedPlatform;
      const so = sort ?? sortOrder;
      const response = await gamesApi.getPaged({
        page: p,
        pageSize: s,
        platformId: pid ? parseInt(pid, 10) : undefined,
        sortOrder: so,
        missingOnly: missingOnly || undefined,
        protonDbTier: protonFilter || undefined,
      });
      if (seq !== loadSeq.current) return;
      const data = response.data;
      setPagedGames(data.items);
      setTotalItems(data.totalItems);
      setTotalPages(data.totalPages);
      if (data.totalPages > 0 && p > data.totalPages) setCurrentPage(data.totalPages);

      // Bulk-load reviews for visible games
      if (data.items.length > 0) {
        const ids = data.items.map((g: GameListDto) => g.id);
        // Merged: a slower reply for an earlier page must not drop this page's reviews
        reviewsApi.getBulk(ids).then(res => setBulkReviews(prev => ({ ...prev, ...res.data }))).catch(() => {});
      } else {
        setBulkReviews({});
      }
    } catch (error) {
      console.error('Error loading paged games:', error);
    }
  }, [currentPage, itemsPerPage, selectedPlatform, sortOrder, missingOnly, protonFilter]);

  // Load platform game counts via lightweight server-side endpoint
  const loadPlatformCounts = useCallback(async () => {
    try {
      const response = await gamesApi.getCounts();
      setPlatformGameCounts(response.data);
    } catch {
      // Sidebar counts are non-critical
    }
  }, []);

  // Per-platform monitored/total counts for the platform monitor toggle (tri-state).
  const loadPlatformMonitorCounts = useCallback(async () => {
    try {
      const response = await monitorApi.getPlatformMonitoredCounts();
      setPlatformMonitorCounts(response.data);
    } catch {
      // Non-critical: the toggle just falls back to "not all monitored".
    }
  }, []);

  // Reflect a single-game marker change in the paged list and refresh platform counts.
  const handleCardMonitoredChange = useCallback((gameId: number, monitored: boolean) => {
    setPagedGames(prev => prev.map(g => g.id === gameId ? { ...g, monitored } : g));
    loadPlatformMonitorCounts();
  }, [loadPlatformMonitorCounts]);

  // Toggle monitoring for the whole selected platform: if every game is already
  // monitored, turn all off; otherwise turn all on. Also sets the per-platform
  // default for newly added games (server side).
  const handlePlatformMonitorToggle = useCallback(async (platformId: number) => {
    if (platformMonitorBusy) return;
    const key = String(platformId);
    const counts = platformMonitorCounts[key];
    const allMonitored = !!counts && counts.total > 0 && counts.monitored >= counts.total;
    const next = !allMonitored;
    setPlatformMonitorBusy(true);
    try {
      await monitorApi.setPlatformMonitored(platformId, next, true);
      await Promise.all([loadPagedGames(), loadPlatformMonitorCounts()]);
    } catch (e) {
      console.error('Platform monitor toggle failed:', e);
    } finally {
      setPlatformMonitorBusy(false);
    }
  }, [platformMonitorBusy, platformMonitorCounts, loadPagedGames, loadPlatformMonitorCounts]);

  // Keep loader refs current for the event handler
  useEffect(() => { loadPagedGamesRef.current = loadPagedGames; }, [loadPagedGames]);
  useEffect(() => { loadPlatformCountsRef.current = loadPlatformCounts; }, [loadPlatformCounts]);

  // Initial load + event listeners; the games come from the pagination effect below
  useEffect(() => {
    loadPlatformCounts();
    loadPlatformMonitorCounts();
    loadPlatforms();
    checkIgdbConfig();

    // Check if a rescan is already running (display-only, does NOT block buttons)
    mediaApi.getMetadataRescanStatus().then(res => {
      if (res.data.isRescanning) {
        setRescanStatus(res.data);
        setMetadataRescanning(true);
        startRescanPolling();
      }
    }).catch(() => {});

    // Listen for global library updates (e.g. from Auto-Scan in Settings).
    // Debounce to avoid hammering the API during bulk scans - the scanner
    // fires this event per game added, which can be hundreds per second.
    // The handler reads current loader refs so filter changes after mount
    // don't reload the wrong slice.
    let debounceTimer: ReturnType<typeof setTimeout> | null = null;
    const handleLibraryUpdate = () => {
      if (debounceTimer) clearTimeout(debounceTimer);
      debounceTimer = setTimeout(() => {
        setForceUpdateCounter(prev => prev + 1);
        loadPagedGamesRef.current();
        loadPlatformCountsRef.current();
      }, 2000);
    };

    window.addEventListener('LIBRARY_UPDATED_EVENT', handleLibraryUpdate);
    // Resume ProtonDB polling if refresh is running
    apiClient.get<ProtonDbRefreshStatus>('/protondb/refresh/status').then(res => {
      if (res.data.isRefreshing) {
        setProtonRefreshing(true);
        setProtonRefreshStatus(res.data);
      }
    }).catch(() => { /* ignore */ });

    return () => {
      window.removeEventListener('LIBRARY_UPDATED_EVENT', handleLibraryUpdate);
      if (debounceTimer) clearTimeout(debounceTimer);
      if (rescanPollRef.current) clearInterval(rescanPollRef.current);
      if (protonPollRef.current) clearInterval(protonPollRef.current);
      if (scanPollRef.current) clearInterval(scanPollRef.current);
      scanPollRef.current = null;
    };
  }, []);

  // Reload when pagination/filter/sort changes
  useEffect(() => {
    loadPagedGames();
  }, [currentPage, itemsPerPage, selectedPlatform, sortOrder, missingOnly, protonFilter]);

  const checkIgdbConfig = async () => {
    try {
      const response = await apiClient.get('/settings/igdb');
      if (!response.data.clientId || !response.data.clientSecret) {
        setIsIgdbConfigured(false);
      } else {
        setIsIgdbConfigured(true);
      }
    } catch (error) {
      console.error('Error checking IGDB config:', error);
    }
  };

  const loadPlatforms = async () => {
    try {
      const response = await apiClient.get('/platform', { params: { enabledOnly: true } });
      const sorted = [...response.data].sort((a: Platform, b: Platform) => a.name.localeCompare(b.name));
      setAllPlatforms(sorted);
      setPlatforms(sorted);
    } catch (error) {
      console.error('Error loading platforms:', error);
    }
  };

  const [localResults, setLocalResults] = useState<Game[]>([]);

  const handleSearch = async () => {
    if (!searchQuery.trim()) return;

    setIsSearching(true);
    setShowSearchResults(true);

    // Server-side search across the full Games table. The old in-memory
    // filter only saw the current page.
    try {
      const localResp = await apiClient.get('/game/paged', {
        params: { page: 1, pageSize: 200, search: searchQuery, sortOrder: 'asc' }
      });
      const items: GameListDto[] = localResp.data?.items ?? [];
      setLocalResults(items.map(dtoToCardGame));
    } catch (error) {
      console.error('Error searching local library:', error);
      setLocalResults([]);
    }

    // Provider matches stay separately for "add new" / indexer search.
    try {
      const response = await apiClient.get('/game/lookup', { params: { term: searchQuery, lang: language } });
      // backend wraps in { games, source, status, message } since the screenscraper status fix
      const payload = response.data;
      const list = Array.isArray(payload) ? payload : (payload?.games ?? []);
      setSearchResults(list);
    } catch (error) {
      console.error('Error searching metadata providers:', error);
      setSearchResults([]);
    } finally {
      setIsSearching(false);
    }
  };

  const handleClearLibrary = () => {
    setShowClearConfirm(true);
  };

  const confirmClearLibrary = async () => {
    try {
      await apiClient.delete('/game/all');
      await loadPagedGames();
      await loadPlatformCounts();
      window.dispatchEvent(new Event('LIBRARY_UPDATED_EVENT'));
    } catch (error) {
      console.error('Error clearing library:', error);
    } finally {
      setShowClearConfirm(false);
    }
  };

  const getStatusColor = (status: GameStatus) => {
    switch (status) {
      case 'Downloaded':
      case 'InstallerDetected':
        return 'var(--ctp-green)';
      case 'Downloading':
        return 'var(--ctp-blue)';
      case 'Missing':
        return 'var(--ctp-red)';
      default:
        return 'var(--ctp-surface0)';
    }
  };

  const translateStatus = (status: GameStatus) => {
    switch (status) {
      case 'Downloaded':
      case 'InstallerDetected': return t('statusDownloaded');
      case 'Downloading': return t('statusDownloading');
      case 'Missing': return t('statusMissing');
      default: return t('statusUnknown');
    }
  };

  const handleAddGame = (result: SearchResult) => {
    setPendingGameToAdd(result);
    setSelectedAddPlatform(null);
    setShowPlatformPicker(true);
  };

  const addGameWithPlatform = async (result: SearchResult, platformId: number) => {
    try {
      const newGame: Record<string, unknown> = {
        title: result.title,
        year: result.year ?? 0,
        overview: result.overview ?? '',
        // lookup results carry id 0, and ScreenScraper/TheGamesDB/Epic results have no igdbId at all
        igdbId: result.igdbId || undefined,
        images: result.images,
        platformId,
        status: 5,
        monitored: true
      };

      await apiClient.post('/game', newGame);
      await loadPagedGames();
      await loadPlatformCounts();
      window.dispatchEvent(new Event('LIBRARY_UPDATED_EVENT'));

      setShowSearchResults(false);
      setSearchQuery('');
      setSearchResults([]);
      setShowPlatformPicker(false);
      setPendingGameToAdd(null);
    } catch (error) {
      console.error('Error adding game:', error);
      alert(t('error'));
    }
  };

  const handleConfirmAddWithPlatform = async () => {
    if (!pendingGameToAdd || !selectedAddPlatform) return;
    await addGameWithPlatform(pendingGameToAdd, selectedAddPlatform);
  };

  // ids are resolved by the backend from the metadata result's platforms
  const getMatchingPlatforms = (availablePlatformIds: number[] = []): Platform[] => {
    return allPlatforms.filter(p => availablePlatformIds.includes(p.id));
  };

  // platformGameCounts is now loaded from loadPlatformCounts() into state

  // Group platforms by category for sidebar
  const platformsByCategory = useMemo(() => {
    const groups: Record<string, Platform[]> = {};
    for (const p of platforms) {
      const cat = p.category || 'Other';
      if (!groups[cat]) groups[cat] = [];
      groups[cat].push(p);
    }
    return groups;
  }, [platforms]);

  const categoryOrder = ['Computer', 'Sony', 'Microsoft', 'Nintendo', 'Sega', 'Atari', 'NEC', 'Arcade', 'Handhelds', 'Special'];
  const sortedCategories = useMemo(() => {
    const cats = Object.keys(platformsByCategory);
    return cats.sort((a, b) => {
      const ia = categoryOrder.indexOf(a);
      const ib = categoryOrder.indexOf(b);
      return (ia === -1 ? 999 : ia) - (ib === -1 ? 999 : ib);
    });
  }, [platformsByCategory]);

  const toggleCategory = useCallback((cat: string) => {
    setCollapsedCategories(prev => {
      const next = new Set(prev);
      if (next.has(cat)) next.delete(cat); else next.add(cat);
      return next;
    });
  }, []);

  // Per-platform scan handler
  const handlePlatformScan = useCallback(async (platformSlug: string) => {
    if (platformScanning) return;
    setPlatformScanning(true);
    // Poll scan status until finished, then reload games
    const waitForScan = () => {
      if (scanPollRef.current) clearInterval(scanPollRef.current);
      const stop = () => {
        clearInterval(poll);
        scanPollRef.current = null;
        setPlatformScanning(false);
      };
      // A tick still waiting when the page unmounts or a newer scan replaces this poll does nothing
      const current = () => scanPollRef.current === poll;
      const poll = setInterval(async () => {
        try {
          const res = await mediaApi.getScanStatus();
          if (current() && !res.data.isScanning) {
            stop();
            // The filters may have changed during the scan
            loadPagedGamesRef.current();
            loadPlatformCountsRef.current();
            loadPlatforms();
          }
        } catch {
          if (current()) stop();
        }
      }, 2000);
      scanPollRef.current = poll;
    };
    try {
      await mediaApi.startScan({ platform: platformSlug });
      waitForScan();
    } catch (err) {
      console.error('Platform scan failed:', err);
      if (isConflict(err)) {
        // Another scan is running: the spinner follows it and the library reloads when it is done
        alert(t('scanAlreadyRunning'));
        waitForScan();
      } else {
        alert(isAxiosError(err) && err.response?.data?.errorCode === 'IGDB_NOT_CONFIGURED' ? t('igdbRequired') : getErrorMessage(err));
        setPlatformScanning(false);
      }
    }
  }, [platformScanning]);

  const startRescanPolling = useCallback(() => {
    if (rescanPollRef.current) clearInterval(rescanPollRef.current);
    let failCount = 0;
    rescanPollRef.current = setInterval(async () => {
      try {
        const res = await mediaApi.getMetadataRescanStatus();
        failCount = 0;
        setRescanStatus(res.data);
        if (!res.data.isRescanning) {
          if (rescanPollRef.current) clearInterval(rescanPollRef.current);
          rescanPollRef.current = null;
          setMetadataRescanning(false);
          loadPagedGamesRef.current();
          loadPlatformCounts();
        }
      } catch {
        failCount++;
        if (failCount >= 5) {
          if (rescanPollRef.current) clearInterval(rescanPollRef.current);
          rescanPollRef.current = null;
          setMetadataRescanning(false);
        }
      }
    }, 2000);
  }, []);

  // Per-platform metadata rescan handler
  const handleMetadataRescan = useCallback(async (platformId: number, missingOnly: boolean, preferredSource: string = 'igdb') => {
    setMetadataRescanning(true);
    setRescanStatus(null);
    try {
      await mediaApi.startMetadataRescan({ platformId, missingOnly, preferredSource });
      startRescanPolling();
    } catch (err: unknown) {
      console.error('Metadata rescan failed:', err);
      const axErr = err as { response?: { data?: { message?: string } }; message?: string };
      const msg = axErr?.response?.data?.message || axErr?.message || 'Unknown error';
      alert(`Metadata rescan failed: ${msg}`);
      setMetadataRescanning(false);
    }
  }, [startRescanPolling]);

  const handleCancelRescan = useCallback(async () => {
    try {
      await mediaApi.cancelMetadataRescan();
      if (rescanPollRef.current) clearInterval(rescanPollRef.current);
      rescanPollRef.current = null;
      setMetadataRescanning(false);
      setRescanStatus(null);
    } catch {
      // Force-reset frontend state even if cancel endpoint fails
      if (rescanPollRef.current) clearInterval(rescanPollRef.current);
      rescanPollRef.current = null;
      setMetadataRescanning(false);
      setRescanStatus(null);
    }
  }, []);

  // ProtonDB refresh handlers
  const stopProtonPolling = useCallback(() => {
    if (protonPollRef.current) { clearInterval(protonPollRef.current); protonPollRef.current = null; }
  }, []);

  const startProtonPolling = useCallback(() => {
    stopProtonPolling();
    protonPollRef.current = setInterval(async () => {
      try {
        const res = await apiClient.get<ProtonDbRefreshStatus>('/protondb/refresh/status');
        setProtonRefreshStatus(res.data);
        if (!res.data.isRefreshing) {
          stopProtonPolling();
          setProtonRefreshing(false);
          loadPagedGamesRef.current();
        }
      } catch {
        stopProtonPolling();
        setProtonRefreshing(false);
      }
    }, 1500);
  }, [stopProtonPolling]);

  const handleRefreshProtonDb = useCallback(async () => {
    setProtonRefreshing(true);
    setProtonRefreshStatus(null);
    try {
      await apiClient.post('/protondb/refresh');
      startProtonPolling();
    } catch {
      setProtonRefreshing(false);
    }
  }, [startProtonPolling]);

  const handleCancelProtonRefresh = useCallback(async () => {
    try { await apiClient.post('/protondb/refresh/cancel'); } catch { /* ignore */ }
    stopProtonPolling();
    setProtonRefreshing(false);
    setProtonRefreshStatus(null);
  }, [stopProtonPolling]);

  // Start ProtonDB polling when protonRefreshing becomes true (e.g. resumed on mount)
  useEffect(() => {
    if (protonRefreshing && !protonPollRef.current) {
      startProtonPolling();
    }
  }, [protonRefreshing, startProtonPolling]);

  const openScraperChoice = (platformId: number, missingOnly: boolean) => {
    const plat = allPlatforms.find(p => p.id === platformId);
    const defaultSource = (plat?.preferredMetadataSource || 'igdb') as 'igdb' | 'screenscraper';
    setSelectedScraper(defaultSource);
    setShowScraperChoice({ platformId, missingOnly });
  };

  const startRescanWithChoice = () => {
    if (!showScraperChoice) return;
    handleMetadataRescan(showScraperChoice.platformId, showScraperChoice.missingOnly, selectedScraper);
    setShowScraperChoice(null);
  };

  const selectedPlatformData = useMemo(() => {
    if (!selectedPlatform) return null;
    return platforms.find(p => p.id.toString() === selectedPlatform) || null;
  }, [selectedPlatform, platforms]);

  // Server provides pre-filtered, pre-sorted, pre-paginated data
  const startIndex = (currentPage - 1) * itemsPerPage;
  const endIndex = Math.min(startIndex + itemsPerPage, totalItems);

  // ProtonDB filter only makes sense on PC/Steam platforms. We don't hide it
  // everywhere, but we use the PC category to decide whether to surface it.
  const showProtonFilter = useMemo(() => {
    if (!selectedPlatformData) return true; // "All platforms" - keep it visible
    const cat = (selectedPlatformData as { category?: string }).category?.toLowerCase();
    return !cat || cat === 'pc' || cat === 'computer';
  }, [selectedPlatformData]);

  // Save items per page preference
  const handleItemsPerPageChange = (value: number) => {
    setItemsPerPage(value);
    setCurrentPage(1);
    localStorage.setItem('libraryItemsPerPage', value.toString());
  };

  return (
    <div className={`library library-with-sidebar ${sidebarCollapsed ? 'sidebar-collapsed' : ''}`}>
      {/* ===== Platform Sidebar ===== */}
      <aside className="library-sidebar">
        <div className="sidebar-header">
          {!sidebarCollapsed && <h3>{t('platforms') || 'Platforms'}</h3>}
          <button className="sidebar-toggle-btn" onClick={() => setSidebarCollapsed(p => !p)} title={sidebarCollapsed ? 'Expand' : 'Collapse'}>
            <FontAwesomeIcon icon={sidebarCollapsed ? faChevronRight : faChevronDown} />
          </button>
        </div>
        {!sidebarCollapsed && (
          <div className="sidebar-platforms">
            <button
              className={`sidebar-platform-item ${selectedPlatform === '' ? 'active' : ''}`}
              onClick={() => handlePlatformChange('')}
            >
              <span className="sidebar-platform-name">{t('allPlatforms') || 'All Platforms'}</span>
              <span className="sidebar-platform-count">{platformGameCounts['__total'] || 0}</span>
            </button>

            {sortedCategories.map(cat => (
              <div key={cat} className="sidebar-category">
                <button className="sidebar-category-header" onClick={() => toggleCategory(cat)}>
                  <FontAwesomeIcon icon={collapsedCategories.has(cat) ? faChevronRight : faChevronDown} className="cat-chevron" />
                  <span>{cat}</span>
                </button>
                {!collapsedCategories.has(cat) && platformsByCategory[cat]?.map(p => {
                  const count = platformGameCounts[p.id.toString()] || 0;
                  return (
                    <button
                      key={p.id}
                      className={`sidebar-platform-item ${selectedPlatform === p.id.toString() ? 'active' : ''}`}
                      onClick={() => handlePlatformChange(p.id.toString())}
                      title={`${p.name} - /${p.folderName}/`}
                    >
                      <PlatformIcon platformSlug={p.slug} platformName={p.name} platformId={p.id} size={16} className="sidebar-platform-icon" />
                      <span className="sidebar-platform-name">{p.name}</span>
                      <span className="sidebar-platform-count">{count}</span>
                    </button>
                  );
                })}
              </div>
            ))}
          </div>
        )}
      </aside>

      {/* ===== Main Content ===== */}
      <div className="library-main">
        <div className="library-header">
          <div className="header-left">
            <div className="library-stats">
              <span style={{ textTransform: 'uppercase', fontWeight: 'bold' }}>
                {selectedPlatformData ? selectedPlatformData.name : t('allPlatforms') || 'All Platforms'}
                {' '}&mdash;{' '}{totalItems} {t('gamesCount')}
              </span>
            </div>
          </div>
          <div className="header-right">
            <div className="search-bar-mini">
              <input
                type="text"
                placeholder={t('searchPlaceholder')}
                value={searchQuery}
                onChange={(e) => setSearchQuery(e.target.value)}
                onKeyPress={(e) => e.key === 'Enter' && handleSearch()}
                size={Math.max((t('searchPlaceholder') || '').length, searchQuery.length) + 2}
              />
              <button onClick={handleSearch} disabled={isSearching || !searchQuery.trim()} className="search-btn-mini">
                <FontAwesomeIcon icon={faSearch} /> {t('search')}
              </button>
            </div>
          </div>
        </div>

        {/* Per-Platform Action Bar */}
        {selectedPlatformData && (
          <div className="platform-action-bar">
            <div className="platform-action-info">
              <PlatformIcon platformSlug={selectedPlatformData.slug} platformName={selectedPlatformData.name} platformId={selectedPlatformData.id} size={20} />
              <span className="platform-action-folder">/{selectedPlatformData.folderName}/</span>
            </div>
            <div className="platform-action-buttons">
              <button
                className="platform-action-btn scan-btn"
                onClick={() => handlePlatformScan(selectedPlatformData.slug)}
                disabled={platformScanning}
                title={t('scanPlatform') || 'Scan this platform for new games'}
              >
                <FontAwesomeIcon icon={faFolderOpen} spin={platformScanning} />
                {platformScanning ? (t('scanning') || 'Scanning...') : (t('scanPlatform') || 'Scan Platform')}
              </button>
              {(() => {
                const c = platformMonitorCounts[String(selectedPlatformData.id)];
                const total = c?.total ?? 0;
                const mon = c?.monitored ?? 0;
                const state = total > 0 && mon >= total ? 'all' : mon > 0 ? 'partial' : 'none';
                const label = state === 'all'
                  ? (t('platformMonitoredAll') || 'Monitored')
                  : state === 'partial'
                    ? `${mon}/${total}`
                    : (t('platformMonitorEnable') || 'Monitor All');
                return (
                  <button
                    className={`platform-action-btn monitor-btn is-${state}`}
                    onClick={() => handlePlatformMonitorToggle(selectedPlatformData.id)}
                    disabled={platformMonitorBusy}
                    title={t('platformMonitorToggleHint') || 'Toggle monitoring for every game on this platform (and the default for new games)'}
                  >
                    <FontAwesomeIcon icon={faBookmark} spin={platformMonitorBusy} />
                    {label}
                  </button>
                );
              })()}
              <button
                className="platform-action-btn rescan-btn"
                onClick={() => openScraperChoice(selectedPlatformData.id, true)}
                title={t('rescanMetadataMissing') || 'Re-fetch metadata for games missing info'}
              >
                <FontAwesomeIcon icon={faDatabase} spin={metadataRescanning} />
                {metadataRescanning ? `${rescanStatus?.progress || 0}/${rescanStatus?.total || '?'}` : (t('rescanMetadata') || 'Rescan Metadata')}
              </button>
              <button
                className="platform-action-btn rescan-btn force"
                onClick={() => openScraperChoice(selectedPlatformData.id, false)}
                title={t('rescanMetadataForce') || 'Force re-fetch all metadata for this platform'}
              >
                <FontAwesomeIcon icon={faSync} spin={metadataRescanning} />
                {t('forceRefresh') || 'Force Refresh'}
              </button>
              <button
                className="platform-action-btn rescan-btn"
                onClick={handleRefreshProtonDb}
                disabled={protonRefreshing}
                title="Refresh ProtonDB compatibility ratings for all Steam games"
                style={{ background: protonRefreshing ? undefined : 'var(--ctp-surface1)' }}
              >
                <FontAwesomeIcon icon={faGamepad} spin={protonRefreshing} />
                {protonRefreshing
                  ? `ProtonDB ${protonRefreshStatus?.progress || 0}/${protonRefreshStatus?.total || '?'}`
                  : 'ProtonDB'}
              </button>
              {protonRefreshing && (
                <button className="platform-action-btn" onClick={handleCancelProtonRefresh} style={{ padding: '2px 8px', fontSize: '0.8em' }} title="Cancel ProtonDB refresh">✕</button>
              )}
            </div>
            {protonRefreshing && protonRefreshStatus && protonRefreshStatus.total > 0 && (
              <div className="rescan-progress">
                <div className="rescan-progress-bar" style={{ width: `${(protonRefreshStatus.progress / protonRefreshStatus.total) * 100}%`, backgroundColor: 'var(--ctp-green)' }} />
                <span className="rescan-progress-text">
                  {protonRefreshStatus.currentGame && <>{protonRefreshStatus.currentGame} &mdash; </>}
                  {protonRefreshStatus.progress}/{protonRefreshStatus.total} ({protonRefreshStatus.updated} updated)
                </span>
                <button className="platform-action-btn" onClick={handleCancelProtonRefresh} style={{ marginLeft: 8, padding: '2px 8px', fontSize: '0.8em' }} title="Cancel">✕</button>
              </div>
            )}
            {metadataRescanning && rescanStatus && (
              <div className="rescan-progress">
                <div className="rescan-progress-bar" style={{ width: `${rescanStatus.total > 0 ? (rescanStatus.progress / rescanStatus.total) * 100 : 0}%` }} />
                <span className="rescan-progress-text">
                  {rescanStatus.currentGame && <>{rescanStatus.currentGame} &mdash; </>}
                  {rescanStatus.progress}/{rescanStatus.total} ({rescanStatus.updated} {t('updated') || 'updated'})
                </span>
                <button className="platform-action-btn" onClick={handleCancelRescan} style={{ marginLeft: 8, padding: '2px 8px', fontSize: '0.8em' }} title="Cancel rescan">✕</button>
              </div>
            )}
          </div>
        )}

        <div className="library-controls-bar">
          <div className="control-group right" style={{ marginLeft: 'auto' }}>
            <button
              className={`control-btn${missingOnly ? ' active' : ''}`}
              onClick={() => { setMissingOnly(v => !v); setCurrentPage(1); }}
              title={t('missingFilter') || 'Only missing'}
              style={missingOnly ? { background: 'rgba(190,20,20,0.85)', color: '#fff' } : undefined}
            >
              {t('missingBadge') || 'Missing'}
            </button>
            {showProtonFilter && (
              <select
                className="control-btn"
                value={protonFilter}
                onChange={(e) => { setProtonFilter(e.target.value); setCurrentPage(1); }}
                title="ProtonDB tier"
                style={{ minWidth: 110 }}
              >
                <option value="">ProtonDB: all</option>
                <option value="platinum">Platinum</option>
                <option value="gold">Gold</option>
                <option value="silver">Silver</option>
                <option value="bronze">Bronze</option>
                <option value="borked">Borked</option>
                <option value="native">Native</option>
                <option value="pending">Pending</option>
              </select>
            )}
            <select
              className="control-btn"
              value={sortOrder}
              onChange={(e) => { setSortOrder(e.target.value as typeof sortOrder); setCurrentPage(1); }}
              title="Sort"
              style={{ minWidth: 110 }}
            >
              <option value="asc">A-Z</option>
              <option value="desc">Z-A</option>
              <option value="release-desc">{t('sortReleaseNewest')}</option>
              <option value="release-asc">{t('sortReleaseOldest')}</option>
              <option value="added-desc">{t('sortAddedNewest')}</option>
              <option value="added-asc">{t('sortAddedOldest')}</option>
              <option value="protondb">ProtonDB: best</option>
              <option value="protondb-desc">ProtonDB: worst</option>
            </select>
            <button className="control-btn clear-btn" onClick={handleClearLibrary} title={t('clearLibrary')}>
              <FontAwesomeIcon icon={faTrash} />
            </button>
            <div className="view-toggle">
              <button className={`view-btn ${viewMode === 'grid' ? 'active' : ''}`} onClick={() => setViewMode('grid')} title={t('grid')}>
                <FontAwesomeIcon icon={faThLarge} />
              </button>
              <button className={`view-btn ${viewMode === 'list' ? 'active' : ''}`} onClick={() => setViewMode('list')} title={t('list')}>
                <FontAwesomeIcon icon={faBars} />
              </button>
            </div>
          </div>
        </div>

      {showSearchResults && (
        <div className="search-results-overlay">
          <div className="search-results-modal">
            <div className="search-results-header">
              <h3>{t('searchResults')}</h3>
              <button className="close-btn" onClick={() => setShowSearchResults(false)}>×</button>
            </div>
            <div className="search-results-list">
              {/* Local Library Results */}
              {localResults.length > 0 && (
                <div className="local-results-section">
                  <h4 style={{ display: 'flex', alignItems: 'center', gap: '8px', marginBottom: '12px', color: 'var(--ctp-green)' }}>
                    <FontAwesomeIcon icon={faGamepad} />
                    {t('inYourLibrary') || 'In Your Library'} ({localResults.length})
                  </h4>
                  {localResults.slice(0, 5).map(game => (
                    <div key={game.id} className="search-result-item local-result" 
                      onClick={() => { navigate(`/game/${game.id}`); setShowSearchResults(false); }}
                      style={{ cursor: 'pointer', borderLeft: '3px solid var(--ctp-green)' }}>
                      {game.images?.coverUrl && (
                        <img src={game.images.coverUrl} alt={game.title} className="result-cover" />
                      )}
                      <div className="result-info">
                        <h4>{game.title}</h4>
                        <div className="result-meta-row" style={{ display: 'flex', gap: '0.5rem', alignItems: 'center' }}>
                          <span className="result-year">{game.year}</span>
                          {game.platform?.name && <span className="platform-badge" style={{ fontSize: '0.7rem', padding: '2px 6px', borderRadius: '4px', backgroundColor: 'var(--ctp-surface1)', color: 'var(--ctp-text)' }}>{game.platform.name}</span>}
                        </div>
                      </div>
                      <span style={{ color: 'var(--ctp-green)', fontSize: '0.8rem' }}>{t('viewDetails') || 'View'}</span>
                    </div>
                  ))}
                  {localResults.length > 5 && (
                    <p style={{ color: 'var(--ctp-overlay0)', fontSize: '0.8rem', marginTop: '8px' }}>+{localResults.length - 5} {t('moreResults') || 'more'}</p>
                  )}
                </div>
              )}

              {/* Provider results: useful for "add new" or indexer search. */}
              {searchResults.length > 0 && (
                <h4 style={{ display: 'flex', alignItems: 'center', gap: '8px', marginTop: '16px', marginBottom: '12px', color: 'var(--ctp-blue)' }}>
                  <FontAwesomeIcon icon={faGlobe} />
                  {t('addFromOnline') || 'From IGDB / ScreenScraper'} ({searchResults.length})
                </h4>
              )}

              {isSearching ? (
                <div className="search-loading">
                  <p>{t('searching')}</p>
                </div>
              ) : searchResults.length === 0 && localResults.length === 0 ? (
                <div className="no-results">
                  <p>{t('noGamesFound')} &quot;{searchQuery}&quot;</p>
                </div>
              ) : (
                searchResults.map((result, index) => {
                  // Check against the full library, not just the current page.
                  const titleLower = result.title?.toLowerCase();
                  const existingGame = localResults.find(g =>
                    g.title?.toLowerCase() === titleLower ||
                    (g.igdbId && result.igdbId && g.igdbId === result.igdbId)
                  ) ?? null;
                  const isExisting = !!existingGame;

                  return (
                    <div key={`search-${result.id}-${index}`} className={`search-result-item ${isExisting ? 'existing-match' : ''}`}
                      style={isExisting ? { borderLeft: '3px solid var(--ctp-yellow)', backgroundColor: 'rgba(249, 226, 175, 0.05)' } : {}}>
                      {result.images?.coverUrl && (
                        <img src={result.images.coverUrl} alt={result.title} className="result-cover" />
                      )}
                      <div className="result-info">
                        <div style={{ display: 'flex', alignItems: 'center', gap: '8px' }}>
                          <h4>{result.title}</h4>
                          {isExisting && (
                            <span style={{
                              fontSize: '0.7rem',
                              padding: '2px 8px',
                              borderRadius: '4px',
                              backgroundColor: 'var(--ctp-green)',
                              color: 'var(--ctp-base)',
                              fontWeight: 600
                            }}>
                              {t('inLibrary') || 'In Library'}
                            </span>
                          )}
                        </div>
                        <div className="result-meta-row" style={{ display: 'flex', gap: '0.5rem', alignItems: 'center', marginBottom: '0.5rem' }}>
                          {typeof result.year === 'number' && result.year > 0 && (
                            <span className="result-year">
                              {result.year}
                            </span>
                          )}
                          {result.availablePlatforms && result.availablePlatforms.map(p => (
                            <span key={p} className="platform-badge" style={{
                              fontSize: '0.7rem',
                              padding: '2px 6px',
                              borderRadius: '4px',
                              backgroundColor: 'var(--ctp-surface1)',
                              color: 'var(--ctp-text)'
                            }}>
                              {p}
                            </span>
                          ))}
                        </div>
                        {result.overview && (
                          <p className="result-summary">{result.overview.substring(0, 150)}...</p>
                        )}
                      </div>
                      <div style={{ display: 'flex', flexDirection: 'column', gap: '6px' }}>
                        {isExisting ? (
                          <>
                            <button
                              className="add-game-btn"
                              onClick={() => { navigate(`/game/${existingGame!.id}`); setShowSearchResults(false); }}
                              style={{ backgroundColor: 'var(--ctp-green)', color: 'var(--ctp-base)' }}
                            >
                              {t('viewGame') || 'View'}
                            </button>
                            <button
                              className="add-game-btn"
                              onClick={() => handleAddGame(result)}
                              style={{ backgroundColor: 'var(--ctp-yellow)', color: 'var(--ctp-base)', fontSize: '0.75rem' }}
                              title={t('reAddOnlineHint') || 'Add this as a new entry with fresh metadata from online'}
                            >
                              {t('reAddOnline') || 'Re-add Online'}
                            </button>
                          </>
                        ) : (
                          <button
                            className="add-game-btn"
                            onClick={() => handleAddGame(result)}
                          >
                            {t('addToLibrary')}
                          </button>
                        )}
                      </div>
                    </div>
                  );
                })
              )}
            </div>
          </div>
        </div>
      )
      }


      {
        pagedGames.length === 0 ? (
          missingOnly ? (
            <EmptyState title={t('noMissingGames') || 'No missing games'} />
          ) : selectedPlatformData ? (
            <EmptyState
              sprite="unplugged"
              title={t('noGamesForPlatform') || 'No games found for this platform'}
              body={t('scanPlatformHint') || 'Run a platform scan to pick up ROMs from that folder.'}
              primary={{
                label: platformScanning
                  ? (t('scanning') || 'Scanning…')
                  : (t('scanPlatform') || 'Scan Platform'),
                onClick: () => handlePlatformScan(selectedPlatformData.slug),
              }}
            />
          ) : searchQuery ? (
            <EmptyState
              sprite="gameover"
              title={t('noGamesFound') || 'Game Over - no matches'}
              body={t('tryDifferentSearch') || 'Try a different search term.'}
            />
          ) : !isIgdbConfigured ? (
            <EmptyState
              sprite="disc"
              title={t('configureIgdbToStart') || 'Configure IGDB to start'}
              body={t('igdbSetupHint') || 'Add your IGDB client ID and secret in Settings, Metadata Providers.'}
              primary={{ label: t('openSettings') || 'Open Settings', href: '/settings#metadata' }}
            />
          ) : (
            <EmptyState
              sprite="cartridge"
              title={t('noGamesInLibrary') || 'No cartridges yet'}
              body={t('useSearchBar') || 'Add a library folder in Settings and run a scan to populate the shelf.'}
              primary={{ label: t('openSettings') || 'Open Settings', href: '/settings#media' }}
            />
          )
        ) : viewMode === 'grid' ? (
          <div className="game-grid" ref={gridRef} role="grid" aria-label={t('library') || 'Library'}>
            {pagedGames.map((dto: GameListDto) => {
              const game = dtoToCardGame(dto);
              return (
                <GameCard
                  key={dto.id}
                  game={game}
                  // The bulk reply has only games with a review row: null keeps the other cards from each fetching their own
                  reviewData={bulkReviews[dto.id] ?? null}
                  onClick={() => {
                    console.log('Navigating to game details', dto.id);
                    const fromPlatform = selectedPlatform ? platforms.find(p => p.id.toString() === selectedPlatform) : null;
                    navigate(`/game/${dto.id}`, { state: { fromPlatformId: selectedPlatform, fromPlatformName: fromPlatform?.name } });
                  }}
                  onContextMenu={(e) => handleContextMenu(e, game)}
                  onDelete={() => handleDeleteGame(dto)}
                  onMonitoredChange={handleCardMonitoredChange}
                />
              );
            })}
          </div>
        ) : (
          <div className="game-list">
            {pagedGames.map((dto: GameListDto) => {
              const game = dtoToCardGame(dto);
              return (
                <div
                  key={dto.id}
                  className="game-list-item"
                  onClick={() => {
                    const fromPlatform = selectedPlatform ? platforms.find(p => p.id.toString() === selectedPlatform) : null;
                    navigate(`/game/${dto.id}`, { state: { fromPlatformId: selectedPlatform, fromPlatformName: fromPlatform?.name } });
                  }}
                  onContextMenu={(e) => handleContextMenu(e, game)}
                >
                  {dto.coverUrl ? (
                    <img src={dto.coverUrl} alt={dto.title} className="list-cover" />
                  ) : (
                    <div className="list-cover-placeholder">?</div>
                  )}
                  <div className="list-info">
                    <h3>{dto.title || 'Untitled'}</h3>
                    <div className="list-meta">
                      <span>{dto.year || 'N/A'}</span>
                      {dto.platformName && <span>{dto.platformName}</span>}
                      <span
                        className="list-status-badge"
                        style={{
                          backgroundColor: getStatusColor(dto.status),
                          color: ['Missing', 'Downloading', 'Downloaded', 'InstallerDetected'].includes(dto.status) ? 'var(--ctp-crust)' : 'var(--ctp-text)'
                        }}
                      >
                        {translateStatus(dto.status)}
                      </span>
                    </div>
                  </div>
                  <div className="list-rating">
                    {typeof dto.rating === 'number' && dto.rating > 0 ? (
                      <span>{Math.round(dto.rating)}%</span>
                    ) : (
                      <span className="no-rating">N/A</span>
                    )}
                    <button
                      className="list-delete-btn"
                      title={t('deleteFromLibrary')}
                      onClick={(e) => {
                        e.stopPropagation();
                        handleDeleteGame(dto);
                      }}
                    >
                      ×
                    </button>
                  </div>
                </div>
              );
            })}
          </div>
        )
      }

      {/* Pagination Controls */}
      {totalItems > 0 && totalPages > 0 && (
        <div className="pagination-controls">
          <div className="pagination-info">
            {t('showing') || 'Showing'} {startIndex + 1}-{Math.min(endIndex, totalItems)} {t('of') || 'of'} {totalItems}
          </div>
          
          <div className="pagination-buttons">
            <button 
              className="pagination-btn"
              onClick={() => setCurrentPage(1)}
              disabled={currentPage === 1}
              title={t('firstPage') || 'First'}
            >
              ««
            </button>
            <button 
              className="pagination-btn"
              onClick={() => setCurrentPage(p => Math.max(1, p - 1))}
              disabled={currentPage === 1}
              title={t('previousPage') || 'Previous'}
            >
              «
            </button>
            
            <span className="pagination-current">
              {t('page') || 'Page'} {currentPage} / {totalPages}
            </span>
            
            <button 
              className="pagination-btn"
              onClick={() => setCurrentPage(p => Math.min(totalPages, p + 1))}
              disabled={currentPage === totalPages}
              title={t('nextPage') || 'Next'}
            >
              »
            </button>
            <button 
              className="pagination-btn"
              onClick={() => setCurrentPage(totalPages)}
              disabled={currentPage === totalPages}
              title={t('lastPage') || 'Last'}
            >
              »»
            </button>
          </div>

          <div className="pagination-per-page">
            <label>{t('perPage') || 'Per page'}:</label>
            <select 
              value={itemsPerPage} 
              onChange={(e) => handleItemsPerPageChange(parseInt(e.target.value, 10))}
              className="items-per-page-select"
            >
              {itemsPerPageOptions.map(opt => (
                <option key={opt} value={opt}>{opt}</option>
              ))}
            </select>
          </div>
        </div>
      )}

      <ContextMenu
        x={contextMenu.x}
        y={contextMenu.y}
        visible={contextMenu.visible}
        options={[
          {
            label: t('addToCollection'),
            icon: <FontAwesomeIcon icon={faPlus} />,
            onClick: () => setCollectionGame(contextMenu.game)
          },
          {
            label: t('deleteFromLibrary'),
            icon: <FontAwesomeIcon icon={faTrash} />,
            danger: true,
            onClick: () => contextMenu.game && handleDeleteGame(contextMenu.game)
          }
        ]}
        onClose={() => setContextMenu({ ...contextMenu, visible: false })}
      />

      {collectionGame && (
        <CollectionPicker gameId={collectionGame.id} gameTitle={collectionGame.title} onClose={() => setCollectionGame(null)} />
      )}

      <ConfirmDialog
        isOpen={showClearConfirm}
        onConfirm={confirmClearLibrary}
        onCancel={() => setShowClearConfirm(false)}
        title={t('clearLibrary')}
        message={t('clearLibraryConfirm')}
        confirmLabel={t('delete')}
        cancelLabel={t('cancel')}
        variant="danger"
      />

      <Modal
        isOpen={showPlatformPicker && !!pendingGameToAdd}
        onClose={() => { setShowPlatformPicker(false); setPendingGameToAdd(null); }}
        title={t('selectPlatform') || 'Select Platform'}
        className="platform-picker-modal"
        footer={
          <>
            <button className="btn-secondary" onClick={() => { setShowPlatformPicker(false); setPendingGameToAdd(null); }}>
              {t('cancel')}
            </button>
            <button
              className="btn-primary"
              disabled={!selectedAddPlatform}
              onClick={handleConfirmAddWithPlatform}
              style={{
                backgroundColor: selectedAddPlatform ? 'var(--ctp-blue)' : 'var(--ctp-surface1)',
                color: selectedAddPlatform ? 'var(--ctp-base)' : 'var(--ctp-overlay0)',
                cursor: selectedAddPlatform ? 'pointer' : 'not-allowed'
              }}
            >
              {t('addToLibrary')}
            </button>
          </>
        }
      >
        {pendingGameToAdd && (
          <>
            <div className="pending-game-info" style={{ display: 'flex', gap: '1rem', marginBottom: '1rem', alignItems: 'center' }}>
              {pendingGameToAdd.images?.coverUrl && (
                <img 
                  src={pendingGameToAdd.images.coverUrl} 
                  alt={pendingGameToAdd.title} 
                  style={{ width: '60px', height: '80px', objectFit: 'cover', borderRadius: '4px' }}
                />
              )}
              <div>
                <h4 style={{ margin: 0 }}>{pendingGameToAdd.title}</h4>
                {pendingGameToAdd.year && <span style={{ color: 'var(--ctp-overlay0)' }}>{pendingGameToAdd.year}</span>}
              </div>
            </div>
            
            <p style={{ marginBottom: '0.5rem', color: 'var(--ctp-subtext0)' }}>
              {t('choosePlatformForGame') || 'Choose which platform to add this game for:'}
            </p>
            
            <div className="platform-picker-grid" style={{ 
              display: 'grid', 
              gridTemplateColumns: 'repeat(auto-fill, minmax(140px, 1fr))', 
              gap: '0.5rem',
              maxHeight: '300px',
              overflowY: 'auto',
              padding: '0.5rem'
            }}>
              {getMatchingPlatforms(pendingGameToAdd.availablePlatformIds).map(platform => (
                <button
                  key={platform.id}
                  className={`platform-picker-btn ${selectedAddPlatform === platform.id ? 'selected' : ''}`}
                  onClick={() => setSelectedAddPlatform(platform.id)}
                  style={{
                    padding: '0.75rem',
                    border: selectedAddPlatform === platform.id ? '2px solid var(--ctp-blue)' : '1px solid var(--ctp-surface1)',
                    borderRadius: '8px',
                    backgroundColor: selectedAddPlatform === platform.id ? 'var(--ctp-surface0)' : 'var(--ctp-base)',
                    color: 'var(--ctp-text)',
                    cursor: 'pointer',
                    textAlign: 'left',
                    transition: 'all 0.2s'
                  }}
                >
                  <div style={{ fontWeight: 'bold', fontSize: '0.9rem' }}>{platform.name}</div>
                  {platform.folderName && (
                    <div style={{ fontSize: '0.7rem', color: 'var(--ctp-overlay0)', marginTop: '2px' }}>
                      /{platform.folderName}/
                    </div>
                  )}
                </button>
              ))}
              
              {getMatchingPlatforms(pendingGameToAdd.availablePlatformIds).length === 0 && (
                <div style={{ gridColumn: '1 / -1', padding: '1rem', textAlign: 'center', color: 'var(--ctp-overlay0)' }}>
                  <p>{t('noPlatformsAvailable') || 'No matching platforms found. Enable more platforms in Settings.'}</p>
                </div>
              )}
            </div>

            <div style={{ marginTop: '1rem' }}>
              <label style={{ display: 'block', marginBottom: '0.5rem' }}>{t('selectManually') || 'Select manually:'}</label>
              <select
                value={selectedAddPlatform || ''}
                onChange={(e) => setSelectedAddPlatform(parseInt(e.target.value))}
                style={{
                  width: '100%',
                  padding: '0.5rem',
                  backgroundColor: 'var(--ctp-surface0)',
                  border: '1px solid var(--ctp-surface1)',
                  borderRadius: '4px',
                  color: 'var(--ctp-text)'
                }}
              >
                <option value="">{t('selectPlatform') || 'Select Platform...'}</option>
                {allPlatforms.map(p => (
                  <option key={p.id} value={p.id}>{p.name}</option>
                ))}
              </select>
            </div>
          </>
        )}
      </Modal>

      {/* Scraper Choice Dialog */}
      <Modal
        isOpen={!!showScraperChoice}
        onClose={() => setShowScraperChoice(null)}
        title={t('selectScraper') || 'Select Metadata Source'}
        maxWidth="420px"
        footer={
          <>
            <button className="btn-secondary" onClick={() => setShowScraperChoice(null)}>{t('cancel') || 'Cancel'}</button>
            <button className="btn-primary" onClick={startRescanWithChoice}>
              <FontAwesomeIcon icon={faDatabase} /> {t('startRescan') || 'Start Rescan'}
            </button>
          </>
        }
      >
        <p style={{ color: 'var(--ctp-subtext0)', marginBottom: 16, fontSize: '0.9em' }}>
          {showScraperChoice?.missingOnly
            ? (t('rescanMissingHint') || 'Re-fetch metadata for games missing info.')
            : (t('rescanForceHint') || 'Force re-fetch all metadata for this platform.')}
        </p>
        <div style={{ display: 'flex', flexDirection: 'column', gap: 10 }}>
          <label style={{ display: 'flex', alignItems: 'center', gap: 10, padding: '12px 14px', borderRadius: 8, background: selectedScraper === 'igdb' ? 'var(--ctp-surface1)' : 'var(--ctp-surface0)', border: selectedScraper === 'igdb' ? '2px solid var(--accent)' : '2px solid transparent', cursor: 'pointer' }}>
            <input type="radio" name="scraper" checked={selectedScraper === 'igdb'} onChange={() => setSelectedScraper('igdb')} />
            <div>
              <strong style={{ color: 'var(--ctp-text)' }}>IGDB</strong>
              <div style={{ fontSize: '0.85em', color: 'var(--ctp-subtext0)' }}>
                {t('igdbPrimaryHint') || 'Best for PC, modern consoles. ScreenScraper as fallback.'}
              </div>
            </div>
          </label>
          <label style={{ display: 'flex', alignItems: 'center', gap: 10, padding: '12px 14px', borderRadius: 8, background: selectedScraper === 'screenscraper' ? 'var(--ctp-surface1)' : 'var(--ctp-surface0)', border: selectedScraper === 'screenscraper' ? '2px solid var(--accent)' : '2px solid transparent', cursor: 'pointer' }}>
            <input type="radio" name="scraper" checked={selectedScraper === 'screenscraper'} onChange={() => setSelectedScraper('screenscraper')} />
            <div>
              <strong style={{ color: 'var(--ctp-text)' }}>ScreenScraper</strong>
              <div style={{ fontSize: '0.85em', color: 'var(--ctp-subtext0)' }}>
                {t('screenScraperPrimaryHint') || 'Best for retro consoles, ROMs. IGDB as fallback.'}
              </div>
            </div>
          </label>
        </div>
      </Modal>
      </div>{/* end .library-main */}
    </div>
  );
};

export default Library;
