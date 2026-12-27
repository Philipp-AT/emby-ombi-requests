using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Logging;
using OmbiRequests.Catalog;
using OmbiRequests.Requests;

namespace OmbiRequests.Channel
{
    /// <summary>
    /// Adds the missing titles of a list at the end of its top list in the plugin "Home Screen Companion"
    /// (HSC). A top list there is a library of its own with a folder of copies (.strm files), sorted by rank.
    /// <para>
    /// This class gives that library a second folder, which belongs to this plugin: a .strm file per movie
    /// (it plays the placeholder video of the state) and a folder per series. HSC only touches its own folder.
    /// Once Emby has read them, the items get the same external id, state, pictures and tag as the channel's
    /// titles, so banner, heart and state changes work the same way (<see cref="ChannelItemUpdater"/>).
    /// </para>
    /// The items carry no IMDb, TMDb or TVDB ids, for the reasons given in <see cref="HomeScreenTags"/>.
    /// It also keeps <see cref="HomeLists"/> up to date.
    /// </summary>
    public class HomeTopLists : IServerEntryPoint
    {
        internal const string FolderName = "ombirequests-toplists";

        /// <summary>Emby takes a folder for a series only if it has a season folder; this one is ignored, so no season appears.</summary>
        private const string SeasonFolder = "Season 01";
        private const string IgnoreFile = ".embyignore";

        /// <summary>HSC sorts by rank ("01", "02", ...).</summary>
        private const string SortPrefix = "zzz";

        private static readonly MetadataFields[] OwnFields = { MetadataFields.Name, MetadataFields.Overview, MetadataFields.SortName };

        private static readonly TimeSpan StartDelay = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan ChangeDelay = TimeSpan.FromMinutes(1);

        /// <summary>HSC works on its libraries, or Emby is still reading new files.</summary>
        private static readonly TimeSpan BusyDelay = TimeSpan.FromSeconds(30);

        /// <summary>Emby is asked again to read files it has not added.</summary>
        private static readonly TimeSpan RefreshWait = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan RefreshRetry = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan WritePause = TimeSpan.FromMilliseconds(100);

        private readonly ILibraryManager libraryManager;
        private readonly IProviderManager providerManager;
        private readonly IFileSystem fileSystem;
        private readonly IServerApplicationHost appHost;
        private readonly ILogger logger;
        private readonly string dataPath;
        private readonly string root;
        private readonly SemaphoreSlim runLock = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource stopped = new CancellationTokenSource();
        private readonly object timerLock = new object();
        private readonly Dictionary<long, DateTime> refreshRequested = new Dictionary<long, DateTime>();
        private Timer timer;
        private DateTime due = DateTime.MaxValue;

        /// <summary>External ids of the placeholders; replaced as a whole, since Emby's events read it.</summary>
        private volatile HashSet<string> ids = new HashSet<string>();
        private string summary;

        public HomeTopLists(
            ILibraryManager libraryManager,
            IProviderManager providerManager,
            IFileSystem fileSystem,
            IServerApplicationHost appHost,
            IApplicationPaths applicationPaths,
            ILogManager logManager)
        {
            this.libraryManager = libraryManager;
            this.providerManager = providerManager;
            this.fileSystem = fileSystem;
            this.appHost = appHost;
            logger = logManager.GetLogger(Plugin.PluginName);
            dataPath = applicationPaths.DataPath;
            root = Path.Combine(dataPath, FolderName);
        }

        public static HomeTopLists Current { get; private set; }

        public void Run()
        {
            Current = this;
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

        public void SettingsChanged()
        {
            Plugin.Instance?.HomeLists.Invalidate();
            Schedule(TimeSpan.FromSeconds(5));
        }

        /// <summary>A placeholder's video follows its state.</summary>
        public void RequestChanged()
        {
            if (ids.Count > 0)
            {
                Schedule(TimeSpan.FromSeconds(10));
            }
        }

        /// <summary>The PresentationUniqueKeys of a title's placeholders.</summary>
        public IEnumerable<string> KeysOf(string mediaType, int tmdbId)
        {
            var start = ChannelItemIds.TopList(mediaType, tmdbId, string.Empty);
            return ids.Where(i => i.StartsWith(start, StringComparison.Ordinal)).ToList();
        }

        /// <summary>For the settings page.</summary>
        public string Describe()
        {
            var lists = Plugin.Instance?.HomeLists;
            if (lists?.Source() == null)
            {
                return "Home Screen Companion is not installed.";
            }

            if (summary == null)
            {
                return "First check a few minutes after Emby's start.";
            }

            return lists.IsMissingTitlesOn ? summary : "Turn on 'Show missing titles' in Home Screen Companion (Settings > Features) and run its sync once.";
        }

        private void OnItemAdded(object sender, ItemChangeEventArgs e)
        {
            var item = e.Item;
            if (!(item is MediaBrowser.Controller.Entities.Movies.Movie || item is MediaBrowser.Controller.Entities.TV.Series))
            {
                return;
            }

            if (IsOwnPath(item.Path))
            {
                Schedule(TimeSpan.FromSeconds(10));
            }
            else if (item.ExternalId == null || !ChannelItemIds.IsOwn(item.ExternalId))
            {
                // Perhaps a title that was missing until now.
                Plugin.Instance?.HomeLists.Invalidate();
                if (ids.Count > 0)
                {
                    Schedule(ChangeDelay);
                }
            }
        }

        /// <summary>A refresh with "replace all metadata" takes the state off the placeholder.</summary>
        private void OnItemUpdated(object sender, ItemChangeEventArgs e)
        {
            var item = e.Item;
            if (item != null && IsOwnPath(item.Path) && (item is Video || item is MediaBrowser.Controller.Entities.TV.Series)
                && string.IsNullOrEmpty(item.GetProviderId(ChannelItemIds.StatusProviderKey)))
            {
                Schedule(BusyDelay);
            }
        }

        private bool IsOwnPath(string path) => path != null && path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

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
                if (HomeScreenTags.IsHscRunning(appHost))
                {
                    next = BusyDelay;
                }
                else
                {
                    if (await Plugin.Instance.HomeLists.UpdateAsync(stopped.Token).ConfigureAwait(false))
                    {
                        OmbiChannel.RequestRefresh(TimeSpan.FromSeconds(5));
                    }

                    if (!await SyncAsync(WritePause, stopped.Token).ConfigureAwait(false))
                    {
                        next = BusyDelay;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Emby stops.
            }
            catch (Exception ex)
            {
                logger.ErrorException("Adding the missing titles to the top lists of Home Screen Companion failed, tried again later", ex);
            }

            Schedule(next);
        }

        /// <summary>Brings files, libraries and items in line with the missing titles.</summary>
        /// <returns>False if Emby is still reading new files, and the next check should follow soon.</returns>
        internal async Task<bool> SyncAsync(TimeSpan pause, CancellationToken cancellationToken)
        {
            await runLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var plugin = Plugin.Instance;
                var config = plugin.Configuration;
                var libraries = libraryManager.GetVirtualFolders();
                var topLists = new List<HscTopList>();
                if (config.ShowInTopLists && config.IsConfigured && plugin.HomeLists.Source() != null)
                {
                    topLists = plugin.HomeLists.ReadTopLists();
                    if (topLists == null)
                    {
                        // HSC's settings cannot be read right now: leave everything as it is.
                        return true;
                    }
                }

                PlaceholderVideos.EnsureFiles(dataPath, plugin.RequestService.IsGerman, logger);
                var rows = topLists
                    .Select(t => new Row
                    {
                        List = t,
                        Library = libraries.FirstOrDefault(l => (l.Locations ?? new string[0]).Any(p => SamePath(p, t.Folder))),
                        Titles = plugin.HomeLists.TitlesOf(t.Tag, t.MediaType, config.HomeScreenCompanionTitles)
                    })
                    .Where(r => r.Library != null && r.Titles.Count > 0)
                    .ToList();

                ids = new HashSet<string>(rows.SelectMany(r => r.Titles.Select(t => ChannelItemIds.TopList(t.MediaType, t.TmdbId, r.List.FolderName))));
                RemoveOthers(libraries, rows);
                var complete = true;
                foreach (var row in rows)
                {
                    try
                    {
                        complete &= await SyncRowAsync(row, pause, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        // The other lists do not depend on it.
                        logger.ErrorException("Adding the missing titles to the top list {0} failed", ex, row.List.Tag);
                    }
                }

                Summarize(plugin, topLists.Count, rows);
                return complete;
            }
            finally
            {
                runLock.Release();
            }
        }

        private async Task<bool> SyncRowAsync(Row row, TimeSpan pause, CancellationToken cancellationToken)
        {
            var folder = Path.Combine(root, row.List.FolderName);
            Directory.CreateDirectory(folder);

            // The files first: Emby creates the items as soon as it sees them.
            var titles = row.Titles.Select((t, index) => new Placeholder
            {
                Title = t,
                Path = Path.Combine(folder, BaseName(t.TmdbId) + (t.MediaType == RequestService.Movie ? ".strm" : string.Empty)),
                SortName = SortPrefix + (index + 1).ToString("0000", CultureInfo.InvariantCulture)
            }).ToList();
            foreach (var title in titles)
            {
                WriteFiles(folder, title);
            }

            RemoveStale(folder, titles);

            var libraryId = long.Parse(row.Library.ItemId, CultureInfo.InvariantCulture);
            if (!(row.Library.Locations ?? new string[0]).Any(l => SamePath(l, folder)))
            {
                if (!(libraryManager.GetItemById(libraryId) is CollectionFolder library))
                {
                    return true;
                }

                libraryManager.AddMediaPaths(library, new[] { new MediaPathInfo { Path = folder } }, false);
                logger.Info("Top list {0}: folder for missing titles added to the library {1}", row.List.Tag, row.Library.Name);
            }

            var missing = 0;
            foreach (var title in titles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = libraryManager.FindByPath(title.Path, title.Title.MediaType != RequestService.Movie);
                if (item == null)
                {
                    missing++;
                }
                else if (Prepare(item, title, row.List.FolderName))
                {
                    await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
                }
            }

            if (missing == 0)
            {
                refreshRequested.Remove(libraryId);
                return true;
            }

            if (!refreshRequested.TryGetValue(libraryId, out var asked) || DateTime.UtcNow - asked > RefreshRetry)
            {
                // Like HSC does it: only this library, not a scan of all.
                refreshRequested[libraryId] = DateTime.UtcNow;
                providerManager.QueueRefresh(libraryId, new MetadataRefreshOptions(fileSystem) { Recursive = true }, RefreshPriority.Normal);
                logger.Info("Top list {0}: {1} missing titles added, Emby reads them now", row.List.Tag, missing);
            }

            // Something keeps Emby from adding them: no need to look every half a minute.
            return DateTime.UtcNow - refreshRequested[libraryId] > RefreshWait;
        }

        /// <summary>Makes a library item a placeholder like the channel's titles. ChannelItemUpdater adds the rest (pictures, trailer, tag, key).</summary>
        /// <returns>True if something was written.</returns>
        private static bool Prepare(BaseItem item, Placeholder placeholder, string folderName)
        {
            var title = placeholder.Title;
            var externalId = ChannelItemIds.TopList(title.MediaType, title.TmdbId, folderName);
            var changed = false;
            var pictures = false;

            void SetId(string key, string value)
            {
                if (!string.IsNullOrEmpty(value) && item.GetProviderId(key) != value)
                {
                    item.SetProviderId(key, value);
                    changed = true;
                    pictures |= key == ChannelItemIds.StatusProviderKey;
                }
            }

            if (item.ExternalId != externalId)
            {
                item.ExternalId = externalId;
                changed = true;
            }

            SetId(ChannelItemIds.StatusProviderKey, title.Status);
            SetId(ChannelItemIds.PosterProviderKey, OmbiChannel.LargePoster(title.PosterUrl));
            SetId(ChannelItemIds.BackdropProviderKey, title.BackdropUrl);
            SetId(ChannelItemIds.TrailerProviderKey, title.TrailerUrl);
            SetId(ChannelItemIds.TitleProviderKey, title.GetKey());
            if (item.Name != title.Title)
            {
                item.Name = title.Title;
                changed = true;
            }

            if (item.SortName != placeholder.SortName)
            {
                item.SortName = placeholder.SortName;
                changed = true;
            }

            if ((item.Overview ?? string.Empty) != (title.Overview ?? string.Empty))
            {
                item.Overview = title.Overview;
                changed = true;
            }

            if (title.Year.HasValue && item.ProductionYear != title.Year)
            {
                item.ProductionYear = title.Year;
                changed = true;
            }

            var rating = title.Rating.HasValue ? (float)Math.Round(title.Rating.Value, 1) : (float?)null;
            if (rating.HasValue && item.CommunityRating != rating)
            {
                item.CommunityRating = rating;
                changed = true;
            }

            var locked = item.LockedFields ?? new MetadataFields[0];
            if (OwnFields.Any(f => !locked.Contains(f)))
            {
                item.LockedFields = locked.Union(OwnFields).ToArray();
                changed = true;
            }

            if (changed)
            {
                item.UpdateToRepository(pictures ? ItemUpdateType.ImageUpdate : ItemUpdateType.MetadataEdit);
                Diagnostics.ItemWritten();
            }

            return changed;
        }

        private void WriteFiles(string folder, Placeholder placeholder)
        {
            var title = placeholder.Title;
            if (title.MediaType == RequestService.Movie)
            {
                WriteIfChanged(Path.Combine(folder, BaseName(title.TmdbId) + ".nfo"), Nfo("movie", title));

                // The video of the state, like in the channel.
                WriteIfChanged(placeholder.Path, PlaceholderVideos.GetPath(dataPath, title.Status));
                return;
            }

            Directory.CreateDirectory(placeholder.Path);
            WriteIfChanged(Path.Combine(placeholder.Path, IgnoreFile), SeasonFolder + "\n");
            WriteIfChanged(Path.Combine(placeholder.Path, "tvshow.nfo"), Nfo("tvshow", title));
            Directory.CreateDirectory(Path.Combine(placeholder.Path, SeasonFolder));
        }

        private static string Nfo(string type, CatalogEntry title)
        {
            var text = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n<" + type + ">\n");
            text.Append("  <title>").Append(SecurityElement.Escape(title.Title)).Append("</title>\n");
            if (title.Year.HasValue)
            {
                text.Append("  <year>").Append(title.Year.Value.ToString(CultureInfo.InvariantCulture)).Append("</year>\n");
            }

            // No ids: Ombi would take the placeholder for the real title.
            return text.Append("  <lockedfields>Name|Overview|SortName</lockedfields>\n</" + type + ">").ToString();
        }

        /// <summary>Every changed file is work for Emby.</summary>
        private static void WriteIfChanged(string path, string content)
        {
            if (!File.Exists(path) || File.ReadAllText(path) != content)
            {
                File.WriteAllText(path, content);
            }
        }

        /// <summary>
        /// File name of a title: letters only, because Emby reads years, parts and episodes from numbers in
        /// names ("2012" is a TMDb id too). The real name comes from the nfo file.
        /// </summary>
        internal static string BaseName(int tmdbId)
        {
            return "request" + new string(tmdbId.ToString(CultureInfo.InvariantCulture).Select(c => (char)('a' + (c - '0'))).ToArray());
        }

        /// <summary>Titles that are available now or left the list.</summary>
        private void RemoveStale(string folder, List<Placeholder> titles)
        {
            var wanted = new HashSet<string>(titles.Select(t => Path.GetFileNameWithoutExtension(t.Path)), StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.GetFileSystemEntries(folder).Where(p => !wanted.Contains(Path.GetFileNameWithoutExtension(p))))
            {
                var isFolder = Directory.Exists(path);
                if (isFolder)
                {
                    Directory.Delete(path, true);
                }
                else
                {
                    File.Delete(path);
                }

                var item = isFolder || path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase) ? libraryManager.FindByPath(path, isFolder) : null;
                if (item != null)
                {
                    libraryManager.DeleteItem(item, new DeleteOptions { DeleteFileLocation = false, DeleteFromExternalProvider = false });
                }
            }
        }

        /// <summary>Takes the folders of lists without missing titles (or switched off) out of their libraries and deletes them.</summary>
        private void RemoveOthers(List<VirtualFolderInfo> libraries, List<Row> rows)
        {
            var wanted = rows.Select(r => Path.Combine(root, r.List.FolderName)).ToList();
            foreach (var library in libraries)
            {
                foreach (var location in (library.Locations ?? new string[0]).Where(l => IsOwnPath(l)).ToList())
                {
                    // Also a folder in the wrong library: HSC made a new one for the list.
                    if (rows.Any(r => r.Library == library && SamePath(Path.Combine(root, r.List.FolderName), location)))
                    {
                        continue;
                    }

                    libraryManager.RemoveMediaPath(long.Parse(library.ItemId, CultureInfo.InvariantCulture), location);
                    logger.Info("Folder for missing titles taken out of the library {0}", library.Name);
                }
            }

            if (!Directory.Exists(root))
            {
                return;
            }

            foreach (var folder in Directory.GetDirectories(root).Where(d => !wanted.Any(w => SamePath(w, d))))
            {
                Directory.Delete(folder, true);
            }
        }

        /// <summary>The plugin is being uninstalled.</summary>
        public void RemoveAll()
        {
            try
            {
                RemoveOthers(libraryManager.GetVirtualFolders(), new List<Row>());
            }
            catch (Exception ex)
            {
                logger.ErrorException("Removing the missing titles from the top lists failed", ex);
            }
        }

        private void Summarize(Plugin plugin, int topLists, List<Row> rows)
        {
            var movies = plugin.HomeLists.Count(RequestService.Movie);
            var series = plugin.HomeLists.Count(RequestService.Tv);
            summary = string.Format(CultureInfo.InvariantCulture, "{0:N0} movies and {1:N0} series of your lists are missing in Emby ({2:yyyy-MM-dd HH:mm}).{3} {4}",
                movies, series, DateTime.Now,
                plugin.HomeLists.Waiting > 0 ? string.Format(CultureInfo.InvariantCulture, " {0:N0} more are being looked up.", plugin.HomeLists.Waiting) : string.Empty,
                plugin.Configuration.ShowInTopLists
                    ? string.Format(CultureInfo.InvariantCulture, "Added to {0} of {1} top lists: {2:N0} titles.", rows.Count, topLists, rows.Sum(r => r.Titles.Count))
                    : "Not added to top lists (off).");
        }

        private static bool SamePath(string a, string b) =>
            string.Equals((a ?? string.Empty).Replace('\\', '/').TrimEnd('/'), (b ?? string.Empty).Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        private sealed class Row
        {
            public HscTopList List { get; set; }

            public VirtualFolderInfo Library { get; set; }

            public List<CatalogEntry> Titles { get; set; }
        }

        private sealed class Placeholder
        {
            public CatalogEntry Title { get; set; }

            /// <summary>The .strm file or the series' folder.</summary>
            public string Path { get; set; }

            public string SortName { get; set; }
        }
    }
}
