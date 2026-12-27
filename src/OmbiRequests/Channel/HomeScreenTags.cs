using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;
using OmbiRequests.Ombi;
using OmbiRequests.Requests;

namespace OmbiRequests.Channel
{
    /// <summary>
    /// Shows titles that are not in the library in the home rows of the plugin "Home Screen Companion"
    /// (HSC). HSC reads lists (Trakt, MDBList, ...), tags the library items with the same IMDb id, and its
    /// rows show that tag. It keeps the tags per IMDb id, also for titles the library lacks, in a file; this
    /// class puts them on the channel's title until the real one is in the library.
    /// <para>
    /// The channel titles must not get the IMDb id itself, although HSC would then find them: Ombi's library
    /// sync would take them for real titles and report the requests as available, and Emby stores hearts
    /// under that id.
    /// </para>
    /// A title exists once per channel folder; only one of them is tagged.
    /// </summary>
    public class HomeScreenTags : IServerEntryPoint
    {
        private const string StateFileName = "ombirequests-home-tags.json";
        private const string CacheFileName = "homescreencompanion_cache.json";
        private const string ImdbPrefix = "imdb_";
        internal static readonly Guid HscId = new Guid("7c10708f-43e4-4d69-923c-77d01802315b");

        private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(4);
        private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(10);

        /// <summary>Without any sign of a change the tags are compared this often.</summary>
        private static readonly TimeSpan FullInterval = TimeSpan.FromHours(1);
        private static readonly TimeSpan ChangeDelay = TimeSpan.FromMinutes(2);

        /// <summary>HSC writes the items it read at the start of its run, so nothing is written meanwhile.</summary>
        private static readonly TimeSpan BusyDelay = TimeSpan.FromMinutes(1);

        /// <summary>Between two items: many writes in a row would slow down Emby.</summary>
        private static readonly TimeSpan WritePause = TimeSpan.FromMilliseconds(100);

        /// <summary>Ombi's series lists have no IMDb ids; so many are looked up in the details per check, one after another.</summary>
        internal const int LookupsPerCheck = 50;
        private static readonly TimeSpan FailedLookupRetry = TimeSpan.FromHours(6);

        private readonly ILibraryManager libraryManager;
        private readonly IServerApplicationHost appHost;
        private readonly IJsonSerializer json;
        private readonly ILogger logger;
        private readonly DataFile<HomeTagState> file;
        private readonly SemaphoreSlim runLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource stopped = new CancellationTokenSource();
        private readonly object timerLock = new object();
        private readonly Dictionary<int, DateTime> failedLookups = new Dictionary<int, DateTime>();
        private Timer timer;
        private DateTime due = DateTime.MaxValue;

        /// <summary>Tagged items with their tags; replaced as a whole, since Emby's events read it.</summary>
        private volatile Dictionary<long, List<string>> tagged = new Dictionary<long, List<string>>();
        private HomeTagState state;
        private volatile bool changed = true;
        private DateTime lastSync;
        private DateTime lastCacheTime;
        private string summary;

        public HomeScreenTags(ILibraryManager libraryManager, IServerApplicationHost appHost, IApplicationPaths applicationPaths, IJsonSerializer json, ILogManager logManager)
        {
            this.libraryManager = libraryManager;
            this.appHost = appHost;
            this.json = json;
            logger = logManager.GetLogger(Plugin.PluginName);
            file = new DataFile<HomeTagState>(applicationPaths.DataPath, StateFileName, json, logger);
            CacheFile = FindCacheFile;
        }

        public static HomeScreenTags Current { get; private set; }

        /// <summary>Path of HSC's tag file, null if HSC is not installed.</summary>
        internal Func<string> CacheFile { get; set; }

        private static bool IsEnabled
        {
            get
            {
                var config = Plugin.Instance?.Configuration;
                return config != null && config.ShowInHomeScreenCompanion && config.EnableChannel && config.IsConfigured;
            }
        }

        public void Run()
        {
            Current = this;
            LoadState();
            libraryManager.ItemAdded += OnItemAdded;
            libraryManager.ItemUpdated += OnItemUpdated;
            Schedule(StartDelay);
        }

        public void Dispose()
        {
            libraryManager.ItemAdded -= OnItemAdded;
            libraryManager.ItemUpdated -= OnItemUpdated;
            lock (timerLock)
            {
                stopped.Cancel();
                timer?.Dispose();
                timer = null;
            }
        }

        /// <summary>The settings were saved: compare the tags right away.</summary>
        public void SettingsChanged()
        {
            changed = true;
            Schedule(TimeSpan.FromSeconds(5));
        }

        /// <summary>For the settings page.</summary>
        public string Describe()
        {
            if (CacheFile() == null)
            {
                return "Home Screen Companion is not installed.";
            }

            return !IsEnabled ? "Off." : summary ?? "First check a few minutes after Emby's start.";
        }

        /// <summary>A new library title may replace a tagged one; a new channel title may belong into a row.</summary>
        private void OnItemAdded(object sender, ItemChangeEventArgs e)
        {
            if (!(e.Item is MediaBrowser.Controller.Entities.Movies.Movie || e.Item is MediaBrowser.Controller.Entities.TV.Series) || !IsEnabled)
            {
                return;
            }

            if (tagged.Count > 0 || (e.Item.ExternalId != null && ChannelItemIds.IsOwn(e.Item.ExternalId)))
            {
                changed = true;
                Schedule(ChangeDelay);
            }
        }

        /// <summary>HSC's full sync and a forced channel refresh take the tags off, a title may become available.</summary>
        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            if (e.Item != null && tagged.TryGetValue(e.Item.InternalId, out var tags)
                && (IsAvailable(e.Item.GetProviderId(ChannelItemIds.StatusProviderKey)) || tags.Any(t => !e.Item.ContainsTag(t))))
            {
                changed = true;
                Schedule(BusyDelay);
            }
        }

        /// <summary>An earlier check that is already planned stays.</summary>
        private void Schedule(TimeSpan delay)
        {
            lock (timerLock)
            {
                var time = DateTime.UtcNow + delay;
                if (stopped.IsCancellationRequested || due <= time)
                {
                    return;
                }

                due = time;
                timer?.Dispose();
                timer = new Timer(_ => Task.Run(CheckAsync), null, delay, Timeout.InfiniteTimeSpan);
            }
        }

        private async Task CheckAsync()
        {
            lock (timerLock)
            {
                due = DateTime.MaxValue;
            }

            var next = CheckInterval;
            try
            {
                if (IsHscRunning(appHost))
                {
                    next = BusyDelay;
                }
                else
                {
                    await SyncAsync(WritePause, stopped.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Emby stops.
            }
            catch (Exception ex)
            {
                changed = true;
                logger.ErrorException("Comparing the tags of Home Screen Companion failed", ex);
            }

            Schedule(next);
        }

        /// <summary>Puts HSC's tags on the channel titles that are not in the library and takes them off the others.</summary>
        internal async Task SyncAsync(TimeSpan pause, CancellationToken cancellationToken)
        {
            await runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                LoadState();
                var path = IsEnabled ? CacheFile() : null;
                if (path == null)
                {
                    // Switched off or HSC removed.
                    if (tagged.Count > 0)
                    {
                        await ApplyAsync(new Dictionary<long, List<string>>(), pause, cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }

                var titles = await LoadTitlesAsync(cancellationToken).ConfigureAwait(false);
                var cacheTime = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                var isDue = changed || cacheTime != lastCacheTime || DateTime.UtcNow - lastSync >= FullInterval;
                var missingIds = titles.Any(NeedsLookup);
                if (!isDue && !missingIds)
                {
                    return;
                }

                var wanted = ReadCache(path);
                var index = Plugin.Instance.RequestService.LibraryIndex;
                var movies = index.Ids(RequestService.Movie);
                var series = index.Ids(RequestService.Tv);
                if (movies == null || series == null)
                {
                    // Unknown what the library has: leave everything as it is.
                    return;
                }

                // Only while a list has titles that are neither in the library nor known in the channel.
                if (missingIds && HasUnknown(wanted, titles, movies, series) && await LookUpAsync(titles, cancellationToken).ConfigureAwait(false) > 0)
                {
                    isDue = true;
                }

                if (!isDue)
                {
                    return;
                }

                // Set before: a change while this runs is not lost.
                changed = false;
                var target = new Dictionary<long, List<string>>();
                var byImdbId = titles.Where(t => !string.IsNullOrEmpty(t.ImdbId))
                    .GroupBy(t => t.ImdbId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                var limit = Plugin.Instance.Configuration.HomeScreenCompanionTitles;
                var perTag = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

                // The file has the titles in the order of the list, so the ones at its top come first. HSC's
                // own limit only counts library titles: it reads on until it has enough of them, and all
                // missing ones on the way are in the file.
                foreach (var pair in wanted)
                {
                    var tags = pair.Value.Where(t => limit <= 0 || !perTag.TryGetValue(t, out var used) || used < limit).ToList();
                    if (tags.Count == 0 || !byImdbId.TryGetValue(pair.Key, out var title)
                        || LibraryIndex.Find(title.MediaType == RequestService.Movie ? movies : series, title.TmdbId, title.ImdbId, title.TvdbId).Count > 0)
                    {
                        continue;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    var key = ChannelItemIds.Title(title.MediaType, title.TmdbId);
                    var item = libraryManager.GetItemList(new InternalItemsQuery { PresentationUniqueKey = key, IncludeItemTypes = new[] { "Movie", "Series" } })
                        .Where(i => i.ExternalId != null && ChannelItemIds.PresentationKey(i.ExternalId) == key
                                    && !IsAvailable(i.GetProviderId(ChannelItemIds.StatusProviderKey)))
                        .OrderBy(i => tagged.ContainsKey(i.InternalId) ? 0 : 1)
                        .ThenBy(i => i.InternalId)
                        .FirstOrDefault();
                    if (item == null)
                    {
                        continue;
                    }

                    target[item.InternalId] = tags;
                    foreach (var tag in tags)
                    {
                        perTag[tag] = perTag.TryGetValue(tag, out var used) ? used + 1 : 1;
                    }
                }

                await ApplyAsync(target, pause, cancellationToken).ConfigureAwait(false);
                lastCacheTime = cacheTime;
                lastSync = DateTime.UtcNow;
                summary = string.Format(CultureInfo.InvariantCulture, "{0:N0} titles of the channel are in the lists of Home Screen Companion ({1:yyyy-MM-dd HH:mm}). Series without a known IMDb id: {2:N0}{3}",
                    target.Count, DateTime.Now, titles.Count(t => t.MediaType == RequestService.Tv && string.IsNullOrEmpty(t.ImdbId)), titles.Any(NeedsLookup) ? " (being looked up)." : ".");
            }
            finally
            {
                runLock.Release();
            }
        }

        private async Task ApplyAsync(Dictionary<long, List<string>> target, TimeSpan pause, CancellationToken cancellationToken)
        {
            var before = tagged;
            int added = 0, removed = 0;

            // Noted before the first write: after a stop in between, the next run still knows what to take off.
            var noted = before.ToDictionary(p => p.Key, p => p.Value);
            foreach (var pair in target)
            {
                noted[pair.Key] = pair.Value.Union(before.TryGetValue(pair.Key, out var old) ? old : new List<string>(), StringComparer.OrdinalIgnoreCase).ToList();
            }

            SaveTagged(noted);
            foreach (var id in noted.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = libraryManager.GetItemById(id);
                if (item?.ExternalId == null || !ChannelItemIds.IsOwn(item.ExternalId))
                {
                    continue;
                }

                var wanted = target.TryGetValue(id, out var tags) ? tags : new List<string>();
                var current = item.Tags ?? new string[0];
                var stale = noted[id].Except(wanted, StringComparer.OrdinalIgnoreCase).ToList();
                var result = current.Where(t => !stale.Contains(t, StringComparer.OrdinalIgnoreCase)).Union(wanted, StringComparer.OrdinalIgnoreCase).ToArray();
                if (result.SequenceEqual(current))
                {
                    continue;
                }

                added += result.Length > current.Length ? 1 : 0;
                removed += result.Length < current.Length ? 1 : 0;
                item.SetTags(result);
                item.UpdateToRepository(ItemUpdateType.None);
                Diagnostics.ItemWritten();
                await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
            }

            SaveTagged(target);
            if (added + removed > 0)
            {
                logger.Info("Home Screen Companion: tags set on {0} channel titles, taken off {1}", added, removed);
            }
        }

        /// <summary>The titles of the channel with the IMDb ids known so far, those of the short lists first.</summary>
        private async Task<List<MediaItemDto>> LoadTitlesAsync(CancellationToken cancellationToken)
        {
            var plugin = Plugin.Instance;
            var config = plugin.Configuration;
            var titles = await OmbiChannel.LoadedTitlesAsync(cancellationToken).ConfigureAwait(false);
            if (config.ChannelAllMovies || config.ChannelAllTv)
            {
                titles.AddRange(plugin.Catalog.KnownEntries()
                    .Where(e => e.MediaType == RequestService.Movie ? config.ChannelAllMovies : config.ChannelAllTv)
                    .Select(e => e.ToDto()));
            }

            var result = titles.GroupBy(t => ChannelItemIds.Title(t.MediaType, t.TmdbId))
                .Select(g => new MediaItemDto
                {
                    MediaType = g.First().MediaType,
                    TmdbId = g.First().TmdbId,
                    Status = g.First().Status,
                    ImdbId = g.Select(t => t.ImdbId).FirstOrDefault(i => !string.IsNullOrEmpty(i)),
                    TvdbId = g.Select(t => t.TvdbId).FirstOrDefault(i => !string.IsNullOrEmpty(i))
                })
                .ToList();
            foreach (var show in result.Where(t => t.MediaType == RequestService.Tv && string.IsNullOrEmpty(t.ImdbId)))
            {
                show.ImdbId = state.SeriesImdbIds.TryGetValue(Key(show.TmdbId), out var known) ? known : plugin.RequestService.KnownSeriesImdbId(show.TmdbId);
            }

            return result;
        }

        /// <summary>An empty id means: looked up, there is none.</summary>
        private bool NeedsLookup(MediaItemDto title)
        {
            return title.MediaType == RequestService.Tv && title.ImdbId == null && !IsAvailable(title.Status)
                   && !(failedLookups.TryGetValue(title.TmdbId, out var failed) && DateTime.UtcNow - failed < FailedLookupRetry);
        }

        private static bool HasUnknown(Dictionary<string, List<string>> wanted, List<MediaItemDto> titles, Dictionary<string, List<long>> movies, Dictionary<string, List<long>> series)
        {
            var known = new HashSet<string>(titles.Where(t => !string.IsNullOrEmpty(t.ImdbId)).Select(t => t.ImdbId), StringComparer.OrdinalIgnoreCase);
            return wanted.Keys.Any(id => !known.Contains(id) && !movies.ContainsKey("Imdb=" + id) && !series.ContainsKey("Imdb=" + id));
        }

        /// <returns>Number of IMDb ids found.</returns>
        private async Task<int> LookUpAsync(List<MediaItemDto> titles, CancellationToken cancellationToken)
        {
            int found = 0, looked = 0, failuresInRow = 0;
            foreach (var title in titles.Where(NeedsLookup).Take(LookupsPerCheck).ToList())
            {
                try
                {
                    title.ImdbId = await Plugin.Instance.RequestService.GetSeriesImdbIdAsync(title.TmdbId, cancellationToken).ConfigureAwait(false) ?? string.Empty;
                    state.SeriesImdbIds[Key(title.TmdbId)] = title.ImdbId;
                    found += title.ImdbId.Length > 0 ? 1 : 0;
                    looked++;
                    failuresInRow = 0;
                }
                catch (OmbiException ex)
                {
                    failedLookups[title.TmdbId] = DateTime.UtcNow;
                    logger.Debug("No IMDb id for series {0}: {1}", title.TmdbId, ex.Message);
                    if (++failuresInRow == 3)
                    {
                        // Ombi is probably down.
                        break;
                    }
                }
            }

            if (looked > 0)
            {
                file.Save(state);
            }

            return found;
        }

        /// <summary>HSC's file: "imdb_tt0133093": ["Trending"], also for titles that are not in the library.</summary>
        private Dictionary<string, List<string>> ReadCache(string path)
        {
            var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(path))
            {
                foreach (var pair in json.DeserializeFromFile<Dictionary<string, List<string>>>(path) ?? new Dictionary<string, List<string>>())
                {
                    var tags = pair.Value?.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
                    if (tags?.Count > 0 && pair.Key.StartsWith(ImdbPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        result[pair.Key.Substring(ImdbPrefix.Length)] = tags;
                    }
                }
            }

            return result;
        }

        private IPlugin FindHsc() => appHost.Plugins?.FirstOrDefault(p => p.Id == HscId);

        private string FindCacheFile()
        {
            var folder = FindHsc()?.DataFolderPath;
            return string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, CacheFileName);
        }

        /// <summary>A task of HSC runs.</summary>
        internal static bool IsHscRunning(IServerApplicationHost appHost)
        {
            var assembly = appHost.Plugins?.FirstOrDefault(p => p.Id == HscId)?.GetType().Assembly;
            return assembly != null && Plugin.Instance?.TaskManager?.ScheduledTasks?
                .Any(t => t.State != TaskState.Idle && t.ScheduledTask.GetType().Assembly == assembly) == true;
        }

        /// <summary>The real title is in the library then; of a partly available series too.</summary>
        private static bool IsAvailable(string status) => status == nameof(MediaStatus.Available) || status == nameof(MediaStatus.PartiallyAvailable);

        private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);

        private void LoadState()
        {
            if (state == null)
            {
                state = file.Load();
                tagged = state.Tagged.ToDictionary(p => long.Parse(p.Key, CultureInfo.InvariantCulture), p => p.Value);
            }
        }

        private void SaveTagged(Dictionary<long, List<string>> items)
        {
            var same = items.Count == tagged.Count && items.All(p => tagged.TryGetValue(p.Key, out var tags) && tags.SequenceEqual(p.Value));
            tagged = items;
            if (!same)
            {
                state.Tagged = items.ToDictionary(p => Key(p.Key), p => p.Value);
                file.Save(state);
            }
        }
    }

    /// <summary>Content of the file of <see cref="HomeScreenTags"/>.</summary>
    public class HomeTagState
    {
        /// <summary>Tags set on channel items, by Emby's internal item id.</summary>
        public Dictionary<string, List<string>> Tagged { get; set; } = new Dictionary<string, List<string>>();

        /// <summary>IMDb ids of series by TMDb id; empty if Ombi has none.</summary>
        public Dictionary<string, string> SeriesImdbIds { get; set; } = new Dictionary<string, string>();
    }
}
