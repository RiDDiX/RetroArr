using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Diagnostics.CodeAnalysis;

namespace RetroArr.Core.Download
{
    [SuppressMessage("Microsoft.Design", "CA1001:TypesThatOwnDisposableFieldsShouldBeDisposable")]
    [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes")]
    [SuppressMessage("Microsoft.Reliability", "CA2007:DoNotDirectlyAwaitATask")]
    [SuppressMessage("Microsoft.Usage", "CA2234:PassSystemUriObjectsInsteadOfStrings")]
    [SuppressMessage("Microsoft.Design", "CA1054:UriParametersShouldNotBeStrings")]
    [SuppressMessage("Microsoft.Performance", "CA1867:UseCharOverload")]
    [SuppressMessage("Microsoft.Design", "CA1062:ValidateArgumentsOfPublicMethods")]
    public class SabnzbdClient : IDownloadClient
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetLogger(Logging.AppLoggerService.DownloadClient);
        private readonly HttpClient _httpClient;
        private readonly string _baseUrl;
        private readonly string _apiKey;
        private readonly string? _category;

        public SabnzbdClient(string host, int port, string apiKey, string? urlBase = null, string? category = null)
        {
            _httpClient = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All });
            
            // Handle host formatting
            string cleanHost = host.Trim();
            if (!cleanHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && 
                !cleanHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                cleanHost = $"http://{cleanHost}";
            }
            cleanHost = cleanHost.TrimEnd('/');
            
            // Process UrlBase
            string finalUrlBase = "";
            if (!string.IsNullOrWhiteSpace(urlBase))
            {
                finalUrlBase = urlBase.Trim();
                if (!finalUrlBase.StartsWith("/", StringComparison.OrdinalIgnoreCase)) finalUrlBase = "/" + finalUrlBase;
                finalUrlBase = finalUrlBase.TrimEnd('/');
            }
            
            // SABnzbd API endpoint
            _baseUrl = $"{cleanHost}:{port}{finalUrlBase}/api";
            _apiKey = apiKey;
            _category = category;
        }

        public async Task<bool> TestConnectionAsync()
        {
            try
            {
                // Simple version check to test connection
                var version = await GetVersionAsync();
                return !string.IsNullOrEmpty(version);
            }
            catch
            {
                return false;
            }
        }

        public async Task<string> GetVersionAsync()
        {
            try 
            {
                var url = $"{_baseUrl}?mode=version&apikey={_apiKey}&output=json";
                var response = await _httpClient.GetAsync(url);
                response.EnsureSuccessStatusCode();
                
                var content = await response.Content.ReadAsStringAsync();
                var result = JsonSerializer.Deserialize<SabnzbdVersionResponse>(content);
                return result?.Version ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        public Task<bool> AddTorrentAsync(string url, string? category = null)
        {
            throw new NotSupportedException("SABnzbd does not handle torrent downloads. Configure qBittorrent, Transmission or Deluge as a torrent client.");
        }

        public async Task<bool> AddNzbAsync(string nzbUrl, string? category = null)
        {
            try
            {
                // Upload the file: given the URL, SAB answers status true even for an error page and names
                // the failed job after the URL, indexer apikey included
                var nzb = await NzbFile.FetchAsync(nzbUrl);

                var wanted = HistoryCategoryFilter(category);
                if (wanted != null)
                {
                    await EnsureCategoryAsync(wanted);
                }

                using var form = new MultipartFormDataContent();
                var file = new ByteArrayContent(nzb.Content);
                file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/x-nzb");
                form.Add(file, "name", nzb.Filename);
                var url = $"{_baseUrl}?mode=addfile&cat={Uri.EscapeDataString(category ?? "default")}&apikey={_apiKey}&output=json";
                var response = await _httpClient.PostAsync(url, form);
                response.EnsureSuccessStatusCode();
                
                var content = await response.Content.ReadAsStringAsync();
                var result = JsonSerializer.Deserialize<SabnzbdAddResponse>(content);
                
                return result?.Status == true;
            }
            catch (Exception ex)
            {
                _logger.Error($"[Sabnzbd] Error adding NZB: {ex.Message}");
                return false;
            }
        }

        // SAB files a job with an unknown category under Default ('*'), where the category filter
        // never finds it again, so create the category first. SAB only files jobs under lowercase
        // names; a mixed-case one (possible via the API before 3.2) doesn't count.
        private async Task EnsureCategoryAsync(string category)
        {
            try
            {
                var catsJson = await _httpClient.GetStringAsync($"{_baseUrl}?mode=get_cats&apikey={_apiKey}&output=json");
                using (var cats = JsonDocument.Parse(catsJson))
                {
                    if (!cats.RootElement.TryGetProperty("categories", out var names))
                    {
                        throw new InvalidOperationException(SabError(cats.RootElement, catsJson));
                    }

                    if (names.EnumerateArray().Any(c => c.GetString() == category))
                    {
                        return;
                    }
                }

                var resultJson = await _httpClient.GetStringAsync($"{_baseUrl}?mode=set_config&section=categories&name={Uri.EscapeDataString(category)}&apikey={_apiKey}&output=json");
                using var result = JsonDocument.Parse(resultJson);
                if (!result.RootElement.TryGetProperty("config", out _))
                {
                    throw new InvalidOperationException(SabError(result.RootElement, resultJson));
                }

                _logger.Info($"[Sabnzbd] Created missing category '{category}'");
            }
            catch (Exception ex)
            {
                _logger.Warn($"[Sabnzbd] Category '{category}' does not exist and could not be created ({ex.Message}). SABnzbd will put the download in its Default category, where RetroArr won't pick it up. Add the category in SABnzbd.");
            }
        }

        // Older SABnzbd answers a refused call with HTTP 200 and {"status": false, "error": "..."}
        private static string SabError(JsonElement root, string raw) =>
            root.TryGetProperty("error", out var error) ? error.GetString() ?? raw : raw;

        public async Task<bool> RemoveDownloadAsync(string id, bool deleteFiles)
        {
            try
            {
                // Try deleting from Queue (Active)
                var delFiles = deleteFiles ? 1 : 0;
                var queueUrl = $"{_baseUrl}?mode=queue&name=delete&value={Uri.EscapeDataString(id)}&del_files={delFiles}&apikey={_apiKey}&output=json";
                await _httpClient.GetAsync(queueUrl);

                // Try deleting from History (Completed/Failed)
                var historyUrl = $"{_baseUrl}?mode=history&name=delete&value={Uri.EscapeDataString(id)}&del_files={delFiles}&apikey={_apiKey}&output=json";
                await _httpClient.GetAsync(historyUrl);

                return true;
            }
            catch
            {
                return false;
            }
        }

        public async Task<bool> PauseDownloadAsync(string id)
        {
            try {
                var url = $"{_baseUrl}?mode=queue&name=pause&value={Uri.EscapeDataString(id)}&apikey={_apiKey}&output=json";
                await _httpClient.GetAsync(url);
                return true;
            } catch { return false; }
        }

        public async Task<bool> ResumeDownloadAsync(string id)
        {
            try {
                var url = $"{_baseUrl}?mode=queue&name=resume&value={Uri.EscapeDataString(id)}&apikey={_apiKey}&output=json";
                await _httpClient.GetAsync(url);
                return true;
            } catch { return false; }
        }

        // Only pull our own category from the queue, a shared SABnzbd can hold hundreds of other jobs.
        // SAB matches it case-sensitively and stores it lowercased, while URL grabs keep the name as sent
        // until the NZB is fetched, so ask for both. Names that don't survive that are fetched unfiltered.
        internal static string? QueueCategoryFilter(string? category)
        {
            if (string.IsNullOrEmpty(category) || category != category.Trim() || category.Contains(',') || category.Any(c => c > 127))
            {
                return null;
            }

            var lower = category.ToLowerInvariant();
            if (lower is "*" or "default" or "none")
            {
                return null;
            }

            return lower == category ? category : $"{category},{lower}";
        }

        // History jobs always carry the stored, lowercased name, and SAB before 3.3 takes a single value here.
        // Filtering matters: history_limit (10 by default) counts every category of a shared SAB.
        internal static string? HistoryCategoryFilter(string? category) =>
            QueueCategoryFilter(category) == null ? null : category!.ToLowerInvariant();

        public async Task<List<DownloadStatus>> GetDownloadsAsync()
        {
            var statusList = new List<DownloadStatus>();
            
            try
            {
                // 1. Get Queue (Items currently downloading or paused)
                var categoryFilter = QueueCategoryFilter(_category);
                var queueUrl = categoryFilter == null
                    ? $"{_baseUrl}?mode=queue&apikey={_apiKey}&output=json"
                    : $"{_baseUrl}?mode=queue&category={Uri.EscapeDataString(categoryFilter)}&apikey={_apiKey}&output=json";
                var queueResponse = await _httpClient.GetAsync(queueUrl);
                if (queueResponse.IsSuccessStatusCode)
                {
                    var queueContent = await queueResponse.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(queueContent);
                    if (doc.RootElement.TryGetProperty("queue", out var queue) && 
                        queue.TryGetProperty("slots", out var slots))
                    {
                        foreach (var slot in slots.EnumerateArray())
                        {
                            statusList.Add(new DownloadStatus
                            {
                                Id = slot.GetProperty("nzo_id").GetString() ?? string.Empty,
                                Name = slot.GetProperty("filename").GetString() ?? string.Empty,
                                Size = ParseSize(slot.GetProperty("size").GetString()),
                                Progress = float.Parse(slot.GetProperty("percentage").GetString() ?? "0", CultureInfo.InvariantCulture),
                                State = slot.GetProperty("status").GetString()?.ToLower() == "paused" ? DownloadState.Paused : DownloadState.Downloading,
                                Category = slot.GetProperty("cat").GetString(),
                                DownloadPath = null // Queue doesn't always show final path
                            });
                        }
                    }
                }

                // 2. Get History (Completed items)
                var historyFilter = HistoryCategoryFilter(_category);
                var historyUrl = historyFilter == null
                    ? $"{_baseUrl}?mode=history&apikey={_apiKey}&output=json"
                    : $"{_baseUrl}?mode=history&category={Uri.EscapeDataString(historyFilter)}&apikey={_apiKey}&output=json";
                var historyResponse = await _httpClient.GetAsync(historyUrl);
                if (historyResponse.IsSuccessStatusCode)
                {
                    var historyContent = await historyResponse.Content.ReadAsStringAsync();
                    using var doc = JsonDocument.Parse(historyContent);
                    if (doc.RootElement.TryGetProperty("history", out var history) && 
                        history.TryGetProperty("slots", out var slots))
                    {
                        foreach (var slot in slots.EnumerateArray())
                        {
                            var job = new DownloadStatus
                            {
                                Id = slot.TryGetProperty("nzo_id", out var nzoId) ? nzoId.GetString() ?? string.Empty : string.Empty,
                                Name = slot.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
                                Size = slot.TryGetProperty("size", out var size) ? ParseSize(size.GetString()) : 0,
                                Progress = 100,
                                State = slot.TryGetProperty("status", out var status) ? MapHistoryStatus(status.GetString()) : DownloadState.Unknown,
                                Category = slot.TryGetProperty("category", out var cat) ? cat.GetString() : null,
                                DownloadPath = slot.TryGetProperty("storage", out var storage) ? storage.GetString() : null
                            };
                            // Why SAB gave up on the job, such as missing articles
                            if (job.State == DownloadState.Error && slot.TryGetProperty("fail_message", out var failMessage)
                                && failMessage.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(failMessage.GetString()))
                                job.StatusMessages.Add(failMessage.GetString()!);
                            statusList.Add(job);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error($"[Sabnzbd] Error getting downloads: {ex.Message}");
            }

            return statusList;
        }

        private long ParseSize(string? sizeStr)
        {
            if (string.IsNullOrEmpty(sizeStr)) return 0;
            // Sabnzbd uses "1.2 GB", "500 MB", etc. 
            // For monitoring we just need a rough estimate or 0 if parsing fails
            try 
            {
               var parts = sizeStr.Split(' ');
               if (parts.Length < 2) return 0;
               double val = double.Parse(parts[0], CultureInfo.InvariantCulture);
               return parts[1].ToUpper() switch
               {
                   "KB" => (long)(val * 1024),
                   "MB" => (long)(val * 1024 * 1024),
                   "GB" => (long)(val * 1024 * 1024 * 1024),
                   "TB" => (long)(val * 1024 * 1024 * 1024 * 1024),
                   _ => (long)val
               };
            }
            catch { return 0; }
        }

        private DownloadState MapHistoryStatus(string? status)
        {
            return status?.ToLower() switch
            {
                "completed" => DownloadState.Completed,
                "failed" => DownloadState.Error,
                "verifying" => DownloadState.Checking,
                "repairing" => DownloadState.Checking,
                "extracting" => DownloadState.Checking,
                "moving" => DownloadState.Checking,
                _ => DownloadState.Unknown
            };
        }

        [SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses")]
        [SuppressMessage("Microsoft.Performance", "CA1852:SealInternalTypes")]
        private class SabnzbdVersionResponse
        {
            [JsonPropertyName("version")]
            public string Version { get; set; } = string.Empty;
        }

        [SuppressMessage("Microsoft.Performance", "CA1812:AvoidUninstantiatedInternalClasses")]
        [SuppressMessage("Microsoft.Performance", "CA1852:SealInternalTypes")]
        private class SabnzbdAddResponse
        {
            [JsonPropertyName("status")]
            public bool Status { get; set; }
            
            [JsonPropertyName("nzo_ids")]
            public string[] NzoIds { get; set; } = Array.Empty<string>();
        }
    }
}
