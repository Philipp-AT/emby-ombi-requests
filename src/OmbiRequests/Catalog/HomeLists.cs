using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using OmbiRequests.Configuration;
using OmbiRequests.Ombi;
using OmbiRequests.Requests;

namespace OmbiRequests.Catalog
{
    /// <summary>
    /// The titles of the lists of the plugin "Home Screen Companion" (HSC) that are not in the library. With
    /// "Show missing titles" HSC saves every title of its external and AI lists in a file; this class reads
    /// it, looks the missing ones up in Ombi (a few at a time) and keeps them in a file of its own. They are
    /// shown as the lists "From your lists" (channel, requests page) and in HSC's top lists, see
    /// <see cref="Channel.HomeTopLists"/>.
    /// </summary>
    public class HomeLists
    {
        /// <summary>The part after "movie:" / "tv:" of the two lists.</summary>
        public const string ListName = "lists";

        private const string FileName = "ombirequests-home-lists.json";

        /// <summary>Lookups per run, one after another; the next run continues.</summary>
        internal const int LookupsPerRun = 50;

        /// <summary>Titles kept per HSC list and type, whatever the settings say.</summary>
        internal const int MaxPerList = 100;
        private const int FailuresInRow = 3;

        private static readonly TimeSpan FullInterval = TimeSpan.FromHours(1);
        private static readonly TimeSpan FailedRetry = TimeSpan.FromHours(6);
        private static readonly TimeSpan NotFoundRetry = TimeSpan.FromDays(7);
        private static readonly TimeSpan DetailsMaxAge = TimeSpan.FromDays(30);

        private readonly DataFile<HomeListState> file;
        private readonly RequestService service;
        private readonly TitleCatalog catalog;
        private readonly Func<PluginConfiguration> getConfig;
        private readonly IJsonSerializer json;
        private readonly ILogger logger;
        private readonly SemaphoreSlim runLock = new SemaphoreSlim(1, 1);
        private readonly object stateLock = new object();
        private HomeListState state;
        private DateTime lastRun;
        private DateTime lastFileTime;
        private volatile bool changed = true;

        public HomeLists(string dataPath, IJsonSerializer json, RequestService service, TitleCatalog catalog, Func<PluginConfiguration> getConfig, ILogger logger)
        {
            file = new DataFile<HomeListState>(dataPath, FileName, json, logger);
            this.service = service;
            this.catalog = catalog;
            this.getConfig = getConfig;
            this.json = json;
            this.logger = logger;
            service.RequestChanged += OnRequestChanged;
        }

        /// <summary>Folder and settings object of HSC, null if it is not installed.</summary>
        internal Func<HscSource> Source { get; set; } = () => null;

        /// <summary>Titles of the lists that still have to be looked up in Ombi (settings page).</summary>
        public int Waiting { get; private set; }

        /// <summary>HSC's switch "Show missing titles"; without it there is nothing to read.</summary>
        public bool IsMissingTitlesOn { get; private set; }

        public void Invalidate() => changed = true;

        public static bool IsHomeList(string category) =>
            category == RequestService.Movie + ":" + ListName || category == RequestService.Tv + ":" + ListName;

        /// <summary>HSC's top lists as set up there; null if HSC is not installed or cannot be read.</summary>
        internal List<HscTopList> ReadTopLists()
        {
            var source = Source();
            var config = ReadConfig(source);
            return config?.TopLists?
                .Where(t => !string.IsNullOrWhiteSpace(t.TagName))
                .Select(t => new HscTopList
                {
                    Tag = t.TagName.Trim(),
                    FolderName = Sanitize(t.TagName),
                    Folder = Path.Combine(source.DataFolder, "toplists", Sanitize(t.TagName)),
                    MediaType = string.Equals(t.ContentType, "Shows", StringComparison.OrdinalIgnoreCase) ? RequestService.Tv : RequestService.Movie
                })
                .GroupBy(t => t.FolderName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        /// <summary>The missing titles of one HSC list, in its order, with their last known states.</summary>
        internal List<CatalogEntry> TitlesOf(string tag, string mediaType, int limit)
        {
            lock (stateLock)
            {
                var current = State;
                var titles = current.Titles.ToDictionary(t => t.GetKey());
                return current.Lists.Where(l => string.Equals(l.Tag, tag, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(l => l.Titles)
                    .Distinct()
                    .Where(titles.ContainsKey)
                    .Select(k => titles[k])
                    .Where(t => t.MediaType == mediaType && !IsInLibrary(t.Status))
                    .Take(limit <= 0 ? MaxPerList : limit)
                    .Select(t => t.Copy())
                    .ToList();
            }
        }

        internal int Count(string mediaType)
        {
            lock (stateLock)
            {
                return State.Titles.Count(t => t.MediaType == mediaType && !IsInLibrary(t.Status));
            }
        }

        /// <summary>The missing titles of all lists: first the first of each list, then the second ones, ...</summary>
        /// <param name="fresh">Asks Ombi for the current request states (channel); otherwise the last known ones.</param>
        public async Task<List<MediaItemDto>> GetAsync(string mediaType, bool fresh, CancellationToken cancellationToken)
        {
            if (fresh)
            {
                await UpdateStatesAsync(cancellationToken).ConfigureAwait(false);
            }

            lock (stateLock)
            {
                var current = State;
                var titles = current.Titles.Where(t => t.MediaType == mediaType).ToDictionary(t => t.GetKey());
                return current.Lists
                    .SelectMany(l => l.Titles.Where(titles.ContainsKey).Select((key, position) => new { key, position }))
                    .OrderBy(t => t.position)
                    .Select(t => t.key)
                    .Distinct()
                    .Select(k => titles[k].ToDto())
                    .ToList();
            }
        }

        /// <summary>Reads HSC's file again if something may have changed, and looks up new titles.</summary>
        /// <returns>True if other titles are missing than before.</returns>
        public async Task<bool> UpdateAsync(CancellationToken cancellationToken)
        {
            await runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var source = Source();
                var hsc = ReadConfig(source);
                if (source != null && hsc == null)
                {
                    // Not readable: keep what is known.
                    return false;
                }

                IsMissingTitlesOn = hsc?.ShowMissingTitles == true;
                var config = getConfig();
                var wanted = IsMissingTitlesOn && config.IsConfigured
                             && (config.ShowInTopLists || (config.EnableChannel && (config.ChannelListsMovies || config.ChannelListsTv)));
                if (!wanted)
                {
                    Waiting = 0;
                    changed = true;
                    return Store(new List<HomeList>(), new List<CatalogEntry>());
                }

                var path = Path.Combine(source.DataFolder, "missing_titles", "sources.json");
                var fileTime = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                if (!changed && Waiting == 0 && fileTime == lastFileTime && DateTime.UtcNow - lastRun < FullInterval)
                {
                    return false;
                }

                var movies = service.LibraryIndex.Ids(RequestService.Movie);
                var series = service.LibraryIndex.Ids(RequestService.Tv);
                if (movies == null || series == null)
                {
                    return false;
                }

                // A damaged or half written file throws, the known titles stay.
                var sources = ReadLists(hsc, source.DataFolder, path);

                // Set before: a change while this runs is not lost.
                changed = false;
                var result = await CollectAsync(sources, movies, series, config, cancellationToken).ConfigureAwait(false);
                await catalog.UpdateStatesAsync(result.Item2, cancellationToken).ConfigureAwait(false);
                lastFileTime = fileTime;
                lastRun = DateTime.UtcNow;
                return Store(result.Item1, result.Item2);
            }
            finally
            {
                runLock.Release();
            }
        }

        private async Task<Tuple<List<HomeList>, List<CatalogEntry>>> CollectAsync(
            List<Tuple<string, List<HscTitle>>> sources,
            Dictionary<string, List<long>> movies,
            Dictionary<string, List<long>> series,
            PluginConfiguration config,
            CancellationToken cancellationToken)
        {
            var language = service.ContentLanguage;
            Dictionary<string, CatalogEntry> known;
            Dictionary<string, string> keys;
            Dictionary<string, DateTime> retry;
            lock (stateLock)
            {
                // Titles and posters come in the configured language.
                var sameLanguage = string.Equals(State.Language, language, StringComparison.OrdinalIgnoreCase);
                known = sameLanguage ? State.Titles.ToDictionary(t => t.GetKey()) : new Dictionary<string, CatalogEntry>();
                keys = new Dictionary<string, string>(State.Keys);
                retry = State.Retry.Where(r => r.Value > DateTime.UtcNow).ToDictionary(r => r.Key, r => r.Value);
            }

            bool Has(string mediaType, int tmdbId, string imdbId, string tvdbId) =>
                (mediaType != RequestService.Tv && LibraryIndex.Find(movies, tmdbId, imdbId, tvdbId).Count > 0)
                || (mediaType != RequestService.Movie && LibraryIndex.Find(series, tmdbId, imdbId, tvdbId).Count > 0);

            var lists = sources.Select(s => new HomeList { Tag = s.Item1 }).ToList();
            var used = new Dictionary<string, CatalogEntry>();
            var counts = new Dictionary<string, int>();
            var waiting = new Dictionary<int, int>();
            int budget = LookupsPerRun, failuresInRow = 0;
            var stopped = false;

            // By position, so the top of every list is looked up before the rest of the first one.
            var order = sources.SelectMany((s, list) => s.Item2.Select((title, position) => new { list, title, position })).OrderBy(t => t.position);
            foreach (var next in order)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var title = next.title;
                var id = title.GetId();
                keys.TryGetValue(id, out var key);
                var mediaType = key != null ? key.Split(':')[0] : title.MediaType;

                bool IsFull(string type) => counts.TryGetValue(next.list + type, out var count) && count >= PerList(config, type);
                if (mediaType != null ? IsFull(mediaType) : IsFull(RequestService.Movie) && IsFull(RequestService.Tv))
                {
                    continue;
                }

                // Without a type the TMDb id says nothing: movies and series count separately.
                if (Has(mediaType, mediaType == null ? 0 : title.TmdbId, title.Imdb, null))
                {
                    continue;
                }

                CatalogEntry entry = null;
                if (key != null && !used.TryGetValue(key, out entry))
                {
                    known.TryGetValue(key, out entry);
                }

                if (entry == null || DateTime.UtcNow - entry.AddedUtc > DetailsMaxAge)
                {
                    if (retry.ContainsKey(id))
                    {
                        // Failed lately; an old entry is still good.
                    }
                    else if (budget <= 0 || stopped)
                    {
                        waiting[next.list] = waiting.TryGetValue(next.list, out var before) ? before + 1 : 1;
                    }
                    else
                    {
                        budget--;
                        try
                        {
                            var tmdbId = key != null ? int.Parse(key.Split(':')[1], CultureInfo.InvariantCulture) : title.TmdbId;
                            var details = await service.FindTitleAsync(mediaType, tmdbId, title.Imdb, title.Name, title.Year, cancellationToken).ConfigureAwait(false);
                            failuresInRow = 0;
                            if (details == null || details.TmdbId <= 0 || string.IsNullOrEmpty(details.Title))
                            {
                                retry[id] = DateTime.UtcNow + NotFoundRetry;
                            }
                            else
                            {
                                entry = CatalogEntry.From(details, DateTime.UtcNow);
                                entry.ImdbId = string.IsNullOrEmpty(entry.ImdbId) ? title.Imdb : entry.ImdbId;
                                keys[id] = key = entry.GetKey();
                            }
                        }
                        catch (OmbiException ex)
                        {
                            logger.Debug("Home Screen Companion: no details for \"{0}\": {1}", title.Name, ex.Message);
                            retry[id] = DateTime.UtcNow + FailedRetry;
                            stopped = ++failuresInRow >= FailuresInRow;
                        }
                    }
                }

                if (entry == null || IsFull(entry.MediaType) || Has(entry.MediaType, entry.TmdbId, entry.ImdbId, entry.TvdbId))
                {
                    continue;
                }

                used[key] = entry;
                if (!lists[next.list].Titles.Contains(key))
                {
                    lists[next.list].Titles.Add(key);
                    var counter = next.list + entry.MediaType;
                    counts[counter] = counts.TryGetValue(counter, out var count) ? count + 1 : 1;
                }
            }

            if (stopped)
            {
                // Ombi is probably down, not the titles unknown.
                retry = retry.Where(r => r.Value > DateTime.UtcNow + FailedRetry).ToDictionary(r => r.Key, r => r.Value);
                logger.Warn("Home Screen Companion: looking up titles stopped after {0} failures in a row, tried again later", FailuresInRow);
            }

            // Not more than the lists still have room for.
            Waiting = waiting.Sum(w =>
            {
                var room = new[] { RequestService.Movie, RequestService.Tv }
                    .Sum(type => PerList(config, type) - (counts.TryGetValue(w.Key + type, out var count) ? count : 0));
                return Math.Min(w.Value, room);
            });
            var ids = new HashSet<string>(sources.SelectMany(s => s.Item2).Select(t => t.GetId()));
            lock (stateLock)
            {
                State.Language = language;
                State.Keys = keys.Where(k => ids.Contains(k.Key)).ToDictionary(k => k.Key, k => k.Value);
                State.Retry = retry.Where(k => ids.Contains(k.Key)).ToDictionary(k => k.Key, k => k.Value);
            }

            return Tuple.Create(lists, used.Values.Select(e => e.Copy()).ToList());
        }

        /// <summary>Enough for the channel's folder and for the rows ("0 = all" there has a limit here).</summary>
        private static int PerList(PluginConfiguration config, string mediaType)
        {
            var folder = mediaType == RequestService.Movie ? config.ChannelMovieListSize : config.ChannelTvListSize;
            var row = config.HomeScreenCompanionTitles <= 0 ? MaxPerList : config.HomeScreenCompanionTitles;
            return Math.Min(MaxPerList, Math.Max(folder, row));
        }

        private bool Store(List<HomeList> lists, List<CatalogEntry> titles)
        {
            lock (stateLock)
            {
                var current = State;
                string Content(IEnumerable<HomeList> all) => string.Join("\n", all.Select(l => l.Tag + "|" + string.Join(",", l.Titles)));
                var other = Content(current.Lists) != Content(lists);
                if (lists.Count == 0 && titles.Count == 0 && !other && current.Titles.Count == 0)
                {
                    return false;
                }

                current.Lists = lists;
                current.Titles = titles;
                file.Save(current);
                return other;
            }
        }

        private async Task UpdateStatesAsync(CancellationToken cancellationToken)
        {
            List<CatalogEntry> titles;
            lock (stateLock)
            {
                titles = State.Titles.Select(t => t.Copy()).ToList();
            }

            if (titles.Count == 0)
            {
                return;
            }

            await catalog.UpdateStatesAsync(titles, cancellationToken).ConfigureAwait(false);
            lock (stateLock)
            {
                var byKey = titles.ToDictionary(t => t.GetKey(), t => t.Status);
                foreach (var title in State.Titles.Where(t => byKey.ContainsKey(t.GetKey())))
                {
                    title.Status = byKey[title.GetKey()];
                }
            }
        }

        /// <summary>The state after a request, without waiting for the next run.</summary>
        private void OnRequestChanged(object sender, RequestChangedEventArgs e)
        {
            lock (stateLock)
            {
                var title = State.Titles.FirstOrDefault(t => t.MediaType == e.MediaType && t.TmdbId == e.TmdbId);
                if (title == null)
                {
                    return;
                }

                if (!string.IsNullOrEmpty(e.Details?.Status) && (e.Withdrawn || e.Details.Status != nameof(MediaStatus.None)))
                {
                    title.Status = e.Details.Status;
                }
                else if (!e.Withdrawn && title.Status == nameof(MediaStatus.None))
                {
                    title.Status = nameof(MediaStatus.Requested);
                }
            }
        }

        internal static bool IsInLibrary(string status) => status == nameof(MediaStatus.Available) || status == nameof(MediaStatus.PartiallyAvailable);

        private HomeListState State
        {
            get
            {
                if (state == null)
                {
                    state = file.Load();
                    state.Lists = state.Lists ?? new List<HomeList>();
                    state.Titles = (state.Titles ?? new List<CatalogEntry>()).GroupBy(t => t.GetKey()).Select(g => g.First()).ToList();
                    state.Keys = state.Keys ?? new Dictionary<string, string>();
                    state.Retry = state.Retry ?? new Dictionary<string, DateTime>();
                }

                return state;
            }
        }

        // ---------- HSC's files and settings ----------

        /// <summary>
        /// HSC's settings object, copied through JSON into the few fields needed here: its classes are not
        /// known to this plugin.
        /// </summary>
        private HscConfiguration ReadConfig(HscSource source)
        {
            if (source?.Configuration == null || string.IsNullOrEmpty(source.DataFolder))
            {
                return null;
            }

            try
            {
                return json.DeserializeFromString<HscConfiguration>(json.SerializeToString(source.Configuration));
            }
            catch (Exception ex)
            {
                logger.ErrorException("Reading the settings of Home Screen Companion failed", ex);
                return null;
            }
        }

        /// <summary>The titles per tag, in the order of the list; several lists can fill one tag.</summary>
        private List<Tuple<string, List<HscTitle>>> ReadLists(HscConfiguration config, string dataFolder, string path)
        {
            if (!File.Exists(path))
            {
                return new List<Tuple<string, List<HscTitle>>>();
            }

            var stored = json.DeserializeFromFile<HscSourcesFile>(path)?.Sources ?? new List<HscStoredSource>();
            var byKey = stored.Where(s => s.Key != null).GroupBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Items ?? new List<HscStoredTitle>(), StringComparer.OrdinalIgnoreCase);

            // TMDb ids HSC looked up itself (only with a TMDb key there).
            var lookupsPath = Path.Combine(dataFolder, "missing_titles", "tmdb_series.json");
            var lookups = new Dictionary<string, HscLookup>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(lookupsPath))
            {
                foreach (var lookup in json.DeserializeFromFile<HscLookupsFile>(lookupsPath)?.Lookups ?? new List<HscLookup>())
                {
                    if (!string.IsNullOrEmpty(lookup.Imdb))
                    {
                        lookups[lookup.Imdb] = lookup;
                    }
                }
            }

            return (config.Tags ?? new List<HscTag>())
                .Where(t => t.Active && !string.IsNullOrWhiteSpace(t.Tag) && SourceKey(t) != null)
                .GroupBy(t => t.Tag.Trim(), StringComparer.OrdinalIgnoreCase)
                .Select(g => Tuple.Create(g.Key, g
                    .SelectMany(t => byKey.TryGetValue(SourceKey(t), out var items) ? items : new List<HscStoredTitle>())
                    .Select(i => ToTitle(i, lookups))
                    .Where(t => t.Imdb != null || t.TmdbId > 0 || !string.IsNullOrWhiteSpace(t.Name))
                    .GroupBy(t => t.GetId())
                    .Select(t => t.First())
                    .ToList()))
                .ToList();
        }

        private static HscTitle ToTitle(HscStoredTitle item, Dictionary<string, HscLookup> lookups)
        {
            HscLookup lookup = null;
            if (!string.IsNullOrEmpty(item.Imdb))
            {
                lookups.TryGetValue(item.Imdb, out lookup);
            }

            var type = item.Type ?? lookup?.Type;
            return new HscTitle
            {
                Name = item.Name,
                Year = item.Year,
                Imdb = string.IsNullOrEmpty(item.Imdb) ? null : item.Imdb,
                TmdbId = int.TryParse(string.IsNullOrEmpty(item.Tmdb) ? lookup?.Tmdb : item.Tmdb, NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0,
                MediaType = type == "movie" ? RequestService.Movie : type == "show" ? RequestService.Tv : null
            };
        }

        /// <summary>HSC's key of a list in its file, null for sources without a list.</summary>
        private static string SourceKey(HscTag tag)
        {
            if (string.Equals(tag.SourceType, "AI", StringComparison.OrdinalIgnoreCase))
            {
                return "ai|" + tag.Tag.Trim() + "|" + (tag.AiPrompt ?? string.Empty).Trim();
            }

            return (string.IsNullOrEmpty(tag.SourceType) || string.Equals(tag.SourceType, "External", StringComparison.OrdinalIgnoreCase)) && !string.IsNullOrWhiteSpace(tag.Url)
                ? "url|" + tag.Url.Trim()
                : null;
        }

        /// <summary>HSC's folder name of a top list (same rules as there).</summary>
        private static string Sanitize(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var safe = new string(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray()).Trim('.');
            return string.IsNullOrWhiteSpace(safe) ? "unknown" : safe;
        }
    }

    /// <summary>Where HSC keeps its files, and its settings object.</summary>
    internal sealed class HscSource
    {
        public string DataFolder { get; set; }

        public object Configuration { get; set; }
    }

    /// <summary>A top list of HSC: a library of its own on <see cref="Folder"/>.</summary>
    internal sealed class HscTopList
    {
        public string Tag { get; set; }

        public string FolderName { get; set; }

        public string Folder { get; set; }

        public string MediaType { get; set; }
    }

    internal sealed class HscTitle
    {
        public string Name { get; set; }

        public int? Year { get; set; }

        public string Imdb { get; set; }

        public int TmdbId { get; set; }

        /// <summary>"movie", "tv" or null if the list does not say.</summary>
        public string MediaType { get; set; }

        public string GetId() => Imdb ?? (TmdbId > 0
            ? "tmdb:" + MediaType + ":" + TmdbId.ToString(CultureInfo.InvariantCulture)
            : "name:" + MediaType + ":" + (Name ?? string.Empty).Trim().ToLowerInvariant() + ":" + Year?.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>Content of the file of <see cref="HomeLists"/>.</summary>
    public class HomeListState
    {
        public string Language { get; set; }

        public List<HomeList> Lists { get; set; } = new List<HomeList>();

        public List<CatalogEntry> Titles { get; set; } = new List<CatalogEntry>();

        /// <summary>HSC's title ("tt0133093") to ours ("movie:603").</summary>
        public Dictionary<string, string> Keys { get; set; } = new Dictionary<string, string>();

        /// <summary>Titles Ombi did not know or answer, and when they are looked up again.</summary>
        public Dictionary<string, DateTime> Retry { get; set; } = new Dictionary<string, DateTime>();
    }

    public class HomeList
    {
        public string Tag { get; set; }

        /// <summary>"movie:603", in the order of the list.</summary>
        public List<string> Titles { get; set; } = new List<string>();
    }

    // The parts of HSC's settings and files that are read here, with its names.
    public class HscConfiguration
    {
        public bool ShowMissingTitles { get; set; }

        public List<HscTag> Tags { get; set; }

        public List<HscTopListSettings> TopLists { get; set; }
    }

    public class HscTag
    {
        public bool Active { get; set; }

        public string Tag { get; set; }

        public string Url { get; set; }

        public string SourceType { get; set; }

        public string AiPrompt { get; set; }
    }

    public class HscTopListSettings
    {
        public string TagName { get; set; }

        public string ContentType { get; set; }
    }

    public class HscSourcesFile
    {
        public List<HscStoredSource> Sources { get; set; }
    }

    public class HscStoredSource
    {
        public string Key { get; set; }

        public List<HscStoredTitle> Items { get; set; }
    }

    public class HscStoredTitle
    {
        public string Name { get; set; }

        public string Imdb { get; set; }

        public string Tmdb { get; set; }

        /// <summary>"movie", "show" or null.</summary>
        public string Type { get; set; }

        public int? Year { get; set; }
    }

    public class HscLookupsFile
    {
        public List<HscLookup> Lookups { get; set; }
    }

    public class HscLookup
    {
        public string Imdb { get; set; }

        public string Tmdb { get; set; }

        public string Type { get; set; }
    }
}
