using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using OmbiRequests.Channel;

namespace OmbiRequests.Requests
{
    /// <summary>
    /// Provider ids ("Tmdb=603") of all movies and series in Emby's libraries with their items, to tell
    /// whether a title is already there. Emby cannot use a database index for provider ids: every query by
    /// them reads all movies or series, so a page with 200 titles must not ask for each one.
    /// </summary>
    internal sealed class LibraryIndex
    {
        private static readonly string[] ProviderKeys = { "Tmdb", "Imdb", "Tvdb" };
        private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

        /// <summary>After a failed read, and at least between two reads while new items are being added.</summary>
        private static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(1);

        private readonly Lazy<ILibraryManager> libraryManager;
        private readonly ILogger logger;
        private readonly object loadLock = new object();
        private Tuple<Dictionary<string, List<long>>, Dictionary<string, List<long>>, DateTime> cached;
        private DateTime lastAttempt;
        private volatile bool outdated;

        public LibraryIndex(Lazy<ILibraryManager> libraryManager, ILogger logger)
        {
            this.libraryManager = libraryManager;
            this.logger = logger;
        }

        /// <summary>A movie or series was added to the library: the next lookup reads it again.</summary>
        public void Invalidate() => outdated = true;

        /// <summary>Whether the movie or series is in the library, from ids read at most 10 minutes ago.</summary>
        public bool Contains(string mediaType, int tmdbId, string imdbId, string tvdbId)
        {
            return Find(mediaType, tmdbId, imdbId, tvdbId).Count > 0;
        }

        /// <summary>Internal ids of the library items of a title (several, e.g. in two libraries).</summary>
        public List<long> Find(string mediaType, int tmdbId, string imdbId, string tvdbId)
        {
            var ids = Ids(mediaType);
            return ids == null ? new List<long>() : Find(ids, tmdbId, imdbId, tvdbId);
        }

        /// <returns>Provider ids of all movies or series with their items; null if the library cannot be read.</returns>
        public Dictionary<string, List<long>> Ids(string mediaType)
        {
            // One caller reads, the others wait for it: the lists of a page ask at the same time.
            lock (loadLock)
            {
                var now = DateTime.UtcNow;
                var due = cached == null || outdated || now - cached.Item3 >= CacheDuration;
                if (due && now - lastAttempt >= MinInterval)
                {
                    lastAttempt = now;
                    outdated = false;
                    var movies = Load("Movie");
                    var series = movies == null ? null : Load("Series");
                    if (series != null)
                    {
                        cached = Tuple.Create(movies, series, DateTime.UtcNow);
                    }
                }

                return mediaType == RequestService.Movie ? cached?.Item1 : cached?.Item2;
            }
        }

        public static List<long> Find(Dictionary<string, List<long>> ids, int tmdbId, string imdbId, string tvdbId)
        {
            var result = new List<long>();
            void Take(string key)
            {
                if (ids.TryGetValue(key, out var items))
                {
                    result.AddRange(items.Where(i => !result.Contains(i)));
                }
            }

            Take("Tmdb=" + tmdbId.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(imdbId))
            {
                Take("Imdb=" + imdbId);
            }

            if (!string.IsNullOrEmpty(tvdbId) && tvdbId != "0")
            {
                Take("Tvdb=" + tvdbId);
            }

            return result;
        }

        /// <param name="itemType">"Movie" or "Series".</param>
        private Dictionary<string, List<long>> Load(string itemType)
        {
            var started = DateTime.UtcNow;
            try
            {
                var ids = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
                var items = libraryManager.Value.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { itemType },
                    Recursive = true,

                    // Leaves out the channel's own items (thousands with a catalog), which have none of them.
                    HasAnyProviderId = ProviderKeys,

                    // Only what is compared: the whole library otherwise comes with all fields.
                    DtoOptions = new DtoOptions(false)
                    {
                        Fields = new[] { ItemFields.ProviderIds, ItemFields.ExternalId },
                        EnableImages = false,
                        EnableUserData = false
                    }
                });

                foreach (var item in items)
                {
                    // Entries of older plugin versions were created as movies/series with TMDb ids.
                    if (item.ExternalId != null && ChannelItemIds.IsOwn(item.ExternalId))
                    {
                        continue;
                    }

                    foreach (var key in ProviderKeys)
                    {
                        var value = item.GetProviderId(key);
                        if (!string.IsNullOrEmpty(value))
                        {
                            var id = key + "=" + value;
                            (ids.TryGetValue(id, out var same) ? same : ids[id] = new List<long>()).Add(item.InternalId);
                        }
                    }
                }

                Diagnostics.LibraryRead(DateTime.UtcNow - started);
                return ids;
            }
            catch (Exception ex)
            {
                logger.ErrorException("Reading the {0} items of the library failed", ex, itemType);
                return null;
            }
        }
    }
}
