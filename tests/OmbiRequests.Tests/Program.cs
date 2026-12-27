// Tests of the plugin against a fake Ombi (FakeOmbi.cs) and stand-ins for Emby's services (Fakes.cs).
// Run: dotnet run --project tests/OmbiRequests.Tests   (exit code = number of failed checks)
// The web app parts are tested in the browser, see tests/web.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using OmbiRequests;
using OmbiRequests.Catalog;
using OmbiRequests.Channel;
using OmbiRequests.Configuration;
using OmbiRequests.Ombi;
using OmbiRequests.Requests;
using OmbiRequests.Tests;

LogProxy.Quiet = args.Contains("--quiet");
var dataDir = Path.Combine(Path.GetTempPath(), "ombirequests-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dataDir);
PathsProxy.DataPath = dataDir;
using var ombiServer = new FakeOmbi();

var fails = 0;
void Check(string label, object actual, object expected)
{
    var ok = Equals(actual, expected);
    fails += ok ? 0 : 1;
    Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {label}: {actual} (expected {expected})");
}

void Section(string title) => Console.WriteLine(Environment.NewLine + "== " + title);

async Task WaitFor(Func<bool> condition)
{
    for (var i = 0; i < 100 && !condition(); i++)
    {
        await Task.Delay(50);
    }
}

var json = Fake.Create<IJsonSerializer, JsonProxy>();
var logger = Fake.Create<ILogger, LogProxy>();
var logManager = Fake.Create<ILogManager, LogManagerProxy>();
var library = Fake.Create<ILibraryManager, LibraryProxy>();
var paths = Fake.Create<IApplicationPaths, PathsProxy>();
BaseItem.LibraryManager = library;
BaseItem.ItemRepository = Fake.Create<IItemRepository, NullProxy>();

// A real plugin instance: notifications and favorites take their services from Plugin.Instance.
var plugin = new Plugin(paths, Fake.Create<IXmlSerializer, XmlProxy>(), Fake.Create<IServerApplicationHost, AppHostProxy>(),
    Fake.Create<IServerConfigurationManager, ServerConfigProxy>(), json, logManager);
plugin.SetAttributes(typeof(Plugin).Assembly.Location, dataDir, new Version(1, 0));
var config = plugin.Configuration;
config.OmbiUrl = ombiServer.Url;
config.ApiKey = "test";
config.CatalogMovieCount = 400;
config.CatalogTvCount = 120;
config.CatalogUpdateIntervalDays = 7;
var ombi = plugin.OmbiClient;
var service = plugin.RequestService;
TitleCatalog NewCatalog() => new TitleCatalog(dataDir, json, ombi, service, () => config, logger);

// ---------------------------------------------------------------------------------------------
Section("User matching");
var users = new List<OmbiUser>
{
    new OmbiUser { userName = "paul@example.com", alias = "Paul", emailAddress = "paul@example.com" },
    new OmbiUser { userName = "anna", alias = "", emailAddress = "anna@example.com" },
    new OmbiUser { userName = "max@example.com", alias = "Familie", emailAddress = "max@example.com" },
    new OmbiUser { userName = "eva@example.com", alias = "Familie", emailAddress = "eva@example.com" },
    new OmbiUser { userName = "tom", alias = "Thomas", emailAddress = "" },
};
var noMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Opa"] = "Thomas", ["Kaputt"] = "gibtsnicht" };
Check("alias of an Emby Connect user", OmbiClient.FindUser(users, noMappings, "Paul", null)?.userName, "paul@example.com");
Check("Emby Connect e-mail", OmbiClient.FindUser(users, noMappings, "Pauli", "paul@example.com")?.userName, "paul@example.com");
Check("same user name, any case", OmbiClient.FindUser(users, noMappings, "ANNA", null)?.userName, "anna");
Check("Emby Connect name matches the e-mail field", OmbiClient.FindUser(users, noMappings, "Annie", "anna@example.com")?.userName, "anna");
Check("an alias two users have is ignored", OmbiClient.FindUser(users, noMappings, "Familie", null)?.userName, null);
Check("mapping to an alias", OmbiClient.FindUser(users, mappings, "Opa", null)?.userName, "tom");
Check("mapping to an unknown name does not fall back", OmbiClient.FindUser(users, mappings, "Kaputt", null)?.userName, null);
Check("unknown user", OmbiClient.FindUser(users, noMappings, "Fremder", null)?.userName, null);
Check("user name wins over the alias of another user",
    OmbiClient.FindUser(new List<OmbiUser> { new OmbiUser { userName = "x", alias = "tom" }, new OmbiUser { userName = "tom" } }, noMappings, "tom", null)?.userName, "tom");

// ---------------------------------------------------------------------------------------------
Section("Catalog: import, states, trailers");
var catalog = NewCatalog();
Check("not imported at start", catalog.IsImported, false);
Check("no update due before the import", catalog.IsUpdateDue(config), false);

var reports = new List<double>();
await catalog.ImportAsync(new SyncProgress(reports), CancellationToken.None);
var entries = await catalog.GetEntriesAsync(CancellationToken.None);
int Count(List<CatalogEntry> list, string type) => list.Count(e => e.MediaType == type);
string StatusOf(string type, int id) => entries.FirstOrDefault(e => e.MediaType == type && e.TmdbId == id)?.Status ?? "(missing)";

Check("movies after import (lists + years)", Count(entries, "movie"), 414);
Check("series after import (lists exhausted)", Count(entries, "tv"), 91);
Check("year 2027 loaded", entries.Any(e => e.TmdbId == 802700), true);
Check("year 2023 only its first page", entries.Count(e => e.TmdbId >= 802300 && e.TmdbId < 802340), 20);
Check("year 2022 not needed", entries.Any(e => e.TmdbId >= 802200 && e.TmdbId < 802240), false);
Check("title from \"now playing\" included", entries.Any(e => e.TmdbId == 200000), true);
Check("no duplicate titles", entries.Select(e => e.GetKey()).Distinct().Count(), entries.Count);
Check("progress never above 100", reports.Max() <= 100.0001, true);
Check("progress never goes back", reports.Zip(reports.Skip(1), (a, b) => b >= a - 0.0001).All(x => x), true);
Check("progress ends at 100", Math.Round(reports.Last(), 3), 100.0);

Check("movie: approved request", StatusOf("movie", 100001), "Approved");
Check("movie: denied request", StatusOf("movie", 100002), "Denied");
Check("movie: request available", StatusOf("movie", 100003), "Available");
Check("movie: pending request", StatusOf("movie", 100004), "Requested");
Check("movie: in the library by TMDb id", StatusOf("movie", 100005), "Available");
Check("movie: in the library by IMDb id", StatusOf("movie", 100006), "Available");
Check("movie: own channel item is not the library", StatusOf("movie", 100007), "None");
Check("movie: nothing", StatusOf("movie", 100008), "None");
Check("series: approved", StatusOf("tv", 500001), "Approved");
Check("series: in the library with an open request", StatusOf("tv", 500002), "PartiallyAvailable");
Check("series: denied", StatusOf("tv", 500003), "Denied");
Check("series: in the library by TVDB id, partly when loaded", StatusOf("tv", 500004), "PartiallyAvailable");
Check("series: in the library by TMDb id", StatusOf("tv", 500005), "Available");
Check("series: all requests available", StatusOf("tv", 500006), "Available");
Check("series: nothing", StatusOf("tv", 500007), "None");
Check("poster link", entries.First(e => e.TmdbId == 100001).PosterUrl, "https://image.tmdb.org/t/p/w342/m100001.jpg");

Check("series trailer from the list", entries.First(e => e.TmdbId == 500002).TrailerUrl, "https://www.youtube.com/watch?v=tv500002");
Check("trailers looked up during the import (Ombi's movie lists have none)",
    entries.Count(e => e.MediaType == "movie" && e.TrailerChecked) + " / " + entries.Count(e => e.MediaType == "movie" && e.TrailerUrl != null), "414 / 414");
Check("movie trailer: trailer before teaser", entries.First(e => e.TmdbId == 100001).TrailerUrl, "https://www.youtube.com/watch?v=m100001");
Check("series without list trailer and without details stay open for the hourly run", entries.Any(e => e.MediaType == "tv" && !e.TrailerChecked), true);
Check("the hourly run finds nothing more", await catalog.FillTrailersAsync(1000, CancellationToken.None), 0);
Check("background from the list", entries.First(e => e.TmdbId == 100001).BackdropUrl, "https://image.tmdb.org/t/p/w1280/bm100001.jpg");
Check("background missing in the list comes from the details", entries.First(e => e.TmdbId == 100003).BackdropUrl, "https://image.tmdb.org/t/p/w1280/bm100003.jpg");
Check("series background from the list", entries.First(e => e.TmdbId == 500007).BackdropUrl, "https://image.tmdb.org/t/p/w1280/bt500007.jpg");
// Catalogs of older versions stored no backgrounds: the hourly run looks them up.
foreach (var e in entries.Where(e => e.MediaType == "movie").Take(3))
{
    e.BackdropUrl = null;
    e.BackdropChecked = false;
}
Check("older catalog: backgrounds looked up by the hourly run", await catalog.FillTrailersAsync(1000, CancellationToken.None) + " " + entries.Count(e => e.MediaType == "movie" && e.BackdropUrl == null), "3 0");
Check("trailer key becomes a link", RequestService.TrailerUrl("dQw4w9WgXcQ", null), "https://www.youtube.com/watch?v=dQw4w9WgXcQ");
Check("trailer link kept", RequestService.TrailerUrl(" https://www.youtube.com/watch?v=abc ", null), "https://www.youtube.com/watch?v=abc");
Check("no YouTube, no trailer", RequestService.TrailerUrl(null, new List<TmdbVideo> { new TmdbVideo { key = "x", site = "Vimeo", type = "Trailer" } }), null);

Check("all titles to hand to Emby", entries.Count(e => e.ListedStatus != e.Status), entries.Count);
catalog.MarkListed(entries);
Check("nothing to hand over after listing", entries.Count(e => e.ListedStatus != e.Status), 0);
catalog.ForgetListed("movie", 100001);
Check("after a request the catalog title is handed over again", entries.Count(e => e.ListedStatus != e.Status) + " " + entries.First(e => e.TmdbId == 100001).ListedStatus, "1 ");
catalog.MarkListed(entries);

var reloaded = NewCatalog();
var reloadedEntries = await reloaded.GetEntriesAsync(CancellationToken.None);
Check("read back: imported", reloaded.IsImported, true);
Check("read back: titles", reloadedEntries.Count, entries.Count);
Check("read back: handed-over states", reloadedEntries.Count(e => e.ListedStatus != e.Status), 0);
Check("read back: trailers", reloadedEntries.Count(e => e.TrailerUrl != null && e.ListedTrailer == e.TrailerUrl), entries.Count(e => e.TrailerUrl != null));
Check("read back: backgrounds", reloadedEntries.Count(e => e.BackdropUrl != null && e.ListedBackdrop == e.BackdropUrl), entries.Count);
Check("no update due right after the import", reloaded.IsUpdateDue(config), false);

ombiServer.ExtraNew = true;
await reloaded.UpdateAsync(new SyncProgress(new List<double>()), CancellationToken.None);
var afterUpdate = await reloaded.GetEntriesAsync(CancellationToken.None);
Check("movies after the update", Count(afterUpdate, "movie"), 421);
Check("series after the update", Count(afterUpdate, "tv"), 94);
Check("existing titles keep their handed-over state", afterUpdate.First(e => e.TmdbId == 100001).ListedStatus, "Approved");
Check("only new titles to hand over", afterUpdate.Count(e => e.ListedStatus != e.Status), 10);
Check("no update due right after the update", reloaded.IsUpdateDue(config), false);

ombiServer.FailTvMain = true;
await reloaded.ImportAsync(new SyncProgress(new List<double>()), CancellationToken.None);
var afterFailedTv = await reloaded.GetEntriesAsync(CancellationToken.None);
Check("movies after a new import", Count(afterFailedTv, "movie"), 400);
Check("series kept when their lists fail", Count(afterFailedTv, "tv"), 94);
Check("new import keeps handed-over states", afterFailedTv.First(e => e.TmdbId == 100001).ListedStatus, "Approved");
Check("new import keeps looked-up trailers", afterFailedTv.First(e => e.TmdbId == 100001).TrailerUrl, "https://www.youtube.com/watch?v=m100001");
Check("new import keeps handed-over backgrounds", afterFailedTv.First(e => e.TmdbId == 100003).ListedBackdrop, "https://image.tmdb.org/t/p/w1280/bm100003.jpg");
ombiServer.FailTvMain = false;

config.CatalogUpdateIntervalDays = 0;
Check("no automatic update with interval 0", reloaded.IsUpdateDue(config), false);
config.CatalogUpdateIntervalDays = 7;

var pageSizes = ombiServer.Calls.Select(c => System.Text.RegularExpressions.Regex.Match(c.Path, @"/(\d+)/(\d+)$")).Where(m => m.Success).Select(m => int.Parse(m.Groups[2].Value)).ToList();
Check("lists loaded in pages", pageSizes.Count > 50, true);
Check("no page larger than 20", pageSizes.Max(), 20);
Check("movies loaded by release year", ombiServer.Calls.Any(c => c.Path.Contains("advancedSearch") && (int?)c.Body?["releaseYear"] == 2027), true);

// ---------------------------------------------------------------------------------------------
Section("Series of Ombi's lists");
var popularSeries = await service.DiscoverAsync(null, await service.GetContentIdentityAsync(CancellationToken.None), "tv:popular", 50, CancellationToken.None);
Check("\"fully available\" without seasons ignored, library decides, missing episodes (details) make it partial",
    string.Join(", ", popularSeries.GroupBy(s => s.Status).OrderBy(g => g.Key).Select(g => g.Key + " " + g.Count())),
    "Available 1, None 47, PartiallyAvailable 2");

// ---------------------------------------------------------------------------------------------
Section("Language of channel and catalog");
Check("Ombi user for German", (await service.GetContentIdentityAsync(CancellationToken.None))?.UserName, "boss");
Check("catalog matches the language", reloaded.Describe(config).Contains("start the import again"), false);
config.Language = UiLanguage.English;
Check("Ombi user for English", (await service.GetContentIdentityAsync(CancellationToken.None))?.UserName, "fritz");
Check("language change asks for a new import", reloaded.Describe(config).Contains("loaded in 'de', the language is now 'en'"), true);
config.Language = UiLanguage.Auto;
Check("lists loaded as the German admin", ombiServer.Calls.Where(c => c.Path.StartsWith("/api/v2/Search/", StringComparison.Ordinal)).All(c => c.User == "boss"), true);
Check("request lists loaded without user", ombiServer.Calls.Where(c => c.Path.StartsWith("/api/v2/Requests/", StringComparison.Ordinal)).All(c => c.User == null), true);

// ---------------------------------------------------------------------------------------------
Section("Channel folders");
var channel = new OmbiChannel(logManager, json);
async Task<string> RootFolders() => string.Join(", ", (await channel.GetChannelItems(new MediaBrowser.Controller.Channels.InternalChannelItemQuery(), CancellationToken.None)).Items.Select(i => i.Name));
// "Erwartete Serien" fails in the fake (like on some Ombi versions) and stays hidden.
Check("all folders by default", await RootFolders(),
    "Beliebte Filme, Aktuell im Kino, Demnächst erscheinende Filme, Bestbewertete Filme, Saisonale Filme, Alle Filme, Angesagte Serien, Beliebte Serien, Bestbewertete Serien, Alle Serien");
config.ChannelShowNotRequested = config.ChannelShowRequested = config.ChannelShowApproved = config.ChannelShowPartiallyAvailable = config.ChannelShowDenied = false;
config.ChannelShowAvailable = true;
// "Angesagte Serien" only has 500002, which misses episodes (details) although it is in the library.
Check("lists with nothing to show are left out", await RootFolders(), "Alle Filme, Beliebte Serien, Alle Serien");
config.ChannelShowNotRequested = config.ChannelShowRequested = config.ChannelShowApproved = config.ChannelShowPartiallyAvailable = config.ChannelShowDenied = true;
config.ChannelShowAvailable = false;
ombiServer.FailTvMain = true;
Check("Ombi not answering keeps the last titles", await RootFolders(),
    "Beliebte Filme, Aktuell im Kino, Demnächst erscheinende Filme, Bestbewertete Filme, Saisonale Filme, Alle Filme, Angesagte Serien, Beliebte Serien, Bestbewertete Serien, Alle Serien");
config.ChannelSeasonalMovies = config.ChannelTopRatedTv = false;
Check("folders switched off", await RootFolders(),
    "Beliebte Filme, Aktuell im Kino, Demnächst erscheinende Filme, Bestbewertete Filme, Alle Filme, Angesagte Serien, Beliebte Serien, Alle Serien");
config.ChannelSeasonalMovies = config.ChannelTopRatedTv = true;
ombiServer.FailTvMain = false;
config.ChannelMovieListSize = 10;
await RootFolders();
var popularFolder = await channel.GetChannelItems(new MediaBrowser.Controller.Channels.InternalChannelItemQuery { FolderId = "ombirequests|list|movie:popular" }, CancellationToken.None);
Check("titles per movie list", popularFolder.Items.Count, 10);
Check("list title brings its background", popularFolder.Items[0].ProviderIds.TryGetValue("OmbiBackdrop", out var listBackdrop) ? listBackdrop : "(none)",
    "https://image.tmdb.org/t/p/w1280/bm100001.jpg");
Check("movies are movies (the TV apps show their background like for series)", popularFolder.Items[0].ContentType, MediaBrowser.Model.Channels.ChannelMediaContentType.Movie);

// Older versions created plain videos; Emby never changes an item's type.
LibraryProxy.ChannelEntity = new MediaBrowser.Controller.Channels.Channel { InternalId = 99 };
var oldMovie = new Video { ExternalId = "ombirequests|movie|100001", InternalId = 90 };
var newMovie = new MediaBrowser.Controller.Entities.Movies.Movie { ExternalId = "ombirequests|movie|100002", InternalId = 91 };
LibraryProxy.ByExternalId.AddRange(new BaseItem[] { oldMovie, newMovie });
await RootFolders();
Check("movies of older versions removed before Emby reads the lists, movies stay", string.Join(",", LibraryProxy.Deleted), "90");
LibraryProxy.ByExternalId.Remove(newMovie);
LibraryProxy.ChannelEntity = null;
config.ChannelMovieListSize = 30;

// Series are series pages without seasons: daily shows alone have thousands of episodes.
async Task<List<MediaBrowser.Controller.Channels.ChannelItemInfo>> Children(string id) =>
    (await channel.GetChannelItems(new MediaBrowser.Controller.Channels.InternalChannelItemQuery { FolderId = id }, CancellationToken.None)).Items;
var seriesItem = (await Children("ombirequests|list|tv:trending")).First(i => i.Id.Contains("|600001|"));
Check("series in a list", $"{seriesItem.Id} {seriesItem.Type}/{seriesItem.FolderType}", "ombirequests|tv|600001|tv:trending Folder/Series");
Check("series folders have no seasons", (await Children("ombirequests|tv|600001|tv:trending")).Count + (await Children("ombirequests|tv|500045|tv:popular")).Count, 0);
Check("seasons of older versions have no episodes any more (Emby removes them)", (await Children("ombirequests|season|600001|1")).Count, 0);
await RootFolders();
await RootFolders();
await Children("ombirequests|list|movie:nowplaying");
await RootFolders();
var unchangedTitles = await Children("ombirequests|list|movie:nowplaying");
Check("titles of a list are only written again when they change", unchangedTitles.Count(i => i.ForceUpdate) + " of " + unchangedTitles.Count, "0 of 30");
ChannelItemIds.TryGetTarget(unchangedTitles[0].Id, out var changedTitle);
OmbiChannel.ForgetListed("movie", changedTitle.TmdbId);
await RootFolders();
Check("after a request the title is sent again", string.Join(",", (await Children("ombirequests|list|movie:nowplaying")).Where(i => i.ForceUpdate).Select(i => i.Id)), unchangedTitles[0].Id);

Check("no metadata or image fetchers for the channel's items", channel.Features.LibraryOptions.TypeOptions.Length, 0);
Check("the lists are kept for a restart (Ombi may start later than Emby)", File.Exists(Path.Combine(dataDir, "ombirequests-channel-lists.json")), true);
var firstName = channel.Name;
config.Language = UiLanguage.English;
Check("after a language switch and a restart the channel keeps its first name (Emby derives its id from it)",
    firstName + " / " + new OmbiChannel(logManager, json).Name, "Anfragen / Anfragen");
config.Language = UiLanguage.Auto;
var catalogSeries = (await Children("ombirequests|list|tv:all:S")).First(i => i.Id.Contains("|500045|"));
Check("catalog series: a series without seasons", $"{catalogSeries.Id} {catalogSeries.FolderType} {(await Children(catalogSeries.Id)).Count}",
    "ombirequests|tv|500045|tv:all Series 0");

var discovered = await service.DiscoverAsync(UserManagerProxy.Boss, null, "tv:popular", 20, CancellationToken.None);
Check("series in the library: missing episodes make it partially available, without details it stays available",
    discovered.First(i => i.TmdbId == 500002).Status + "/" + discovered.First(i => i.TmdbId == 500005).Status, "PartiallyAvailable/Available");
Check("details: in Emby with missing episodes is partially available (Ombi says \"available\")",
    (await service.GetDetailsAsync(UserManagerProxy.Boss, "tv", 500999, CancellationToken.None)).Status, "PartiallyAvailable");

var heartTargets = new[] { "ombirequests|movie|603", "ombirequests|tv|1399|tv:popular", "ombirequests|season|1399|2", "ombirequests|list|movie:popular" }
    .Select(id => ChannelItemIds.TryGetTarget(id, out var target) ? target.MediaType + " " + target.TmdbId : "-");
Check("a heart requests the movie or the whole series; seasons of older versions and folders nothing", string.Join(" | ", heartTargets), "movie 603 | tv 1399 | - | -");

// ---------------------------------------------------------------------------------------------
Section("Channel items: search key, poster, trailer, state after a request");
LibraryProxy.Updates.Clear();
var updater = new ChannelItemUpdater(library, paths, json, logManager);
void Changed(ChannelItemUpdater target, BaseItem item) => target.OnItemChanged(null, new ItemChangeEventArgs(library) { Item = item });
string PosterOf(BaseItem item) => item.GetImageInfo(ImageType.Primary, 0)?.Path;
const string PosterA = "https://image.tmdb.org/t/p/w780/a.jpg";
const string PosterB = "https://image.tmdb.org/t/p/w780/b.jpg";
const string LocalFile = "/config/metadata/library/x/poster.jpg";

var clip = new Video { ExternalId = "ombirequests|movie|603", InternalId = 42 };
clip.SetProviderId("OmbiPoster", PosterA);
clip.SetImage(new ItemImageInfo { Path = PosterA, Type = ImageType.Primary }, 0);
Changed(updater, clip);
Check("search key set", clip.PresentationUniqueKey, "ombirequests|movie|603");
Check("new item keeps its poster", PosterOf(clip), PosterA);
Check("one save for the new item", LibraryProxy.Updates.Count, 1);

clip.SetImage(new ItemImageInfo { Path = LocalFile, Type = ImageType.Primary }, 0);
LibraryProxy.Updates.Clear();
Changed(updater, clip);
Check("downloaded poster left alone", PosterOf(clip), LocalFile);
Check("nothing saved without a change", LibraryProxy.Updates.Count, 0);

clip.SetProviderId("OmbiPoster", PosterB);
Changed(updater, clip);
Check("changed poster applied", PosterOf(clip), PosterB);
Check("saved once for the poster", LibraryProxy.Updates.Count, 1);

var older = new Video { ExternalId = "ombirequests|movie|604", InternalId = 43, PresentationUniqueKey = "ombirequests|movie|604" };
older.SetProviderId("OmbiPoster", PosterA);
older.SetImage(new ItemImageInfo { Path = LocalFile, Type = ImageType.Primary }, 0);
Changed(updater, older);
Check("item of an older version gets the wanted poster", PosterOf(older), PosterA);

string BackdropOf(BaseItem item) => item.GetImageInfo(ImageType.Backdrop, 0)?.Path;
var withBackdrop = new Video { ExternalId = "ombirequests|movie|605", InternalId = 48, PresentationUniqueKey = "ombirequests|movie|605" };
withBackdrop.SetProviderId("OmbiBackdrop", "https://image.tmdb.org/t/p/w1280/a.jpg");
LibraryProxy.Updates.Clear();
Changed(updater, withBackdrop);
Check("background set (channel items can only bring a poster)", BackdropOf(withBackdrop) + " " + LibraryProxy.Updates.Count, "https://image.tmdb.org/t/p/w1280/a.jpg 1");
withBackdrop.SetImage(new ItemImageInfo { Path = LocalFile, Type = ImageType.Backdrop }, 0);
withBackdrop.SetProviderId("OmbiBackdrop", "https://image.tmdb.org/t/p/w1280/b.jpg");
LibraryProxy.Updates.Clear();
Changed(updater, withBackdrop);
Check("a background once set stays (Emby keeps its own copy)", BackdropOf(withBackdrop) + " " + LibraryProxy.Updates.Count, LocalFile + " 0");

var seriesCopy = new Series { ExternalId = "ombirequests|tv|1399|tv:popular", InternalId = 47 };
Changed(updater, seriesCopy);
Check("all copies of a series share one search key", seriesCopy.PresentationUniqueKey, "ombirequests|tv|1399");

clip.SetProviderId("OmbiTrailer", "https://www.youtube.com/watch?v=m603");
Changed(updater, clip);
Check("trailer goes into RemoteTrailers", string.Join(",", clip.RemoteTrailers), "https://www.youtube.com/watch?v=m603");
clip.ProviderIds.Remove("OmbiTrailer");
Changed(updater, clip);
Check("trailer removed again", clip.RemoteTrailers.Length, 0);

var foreign = new Video { InternalId = 45 };
foreign.SetProviderId("OmbiPoster", PosterA);
LibraryProxy.Updates.Clear();
Changed(updater, foreign);
Check("library items are not touched", LibraryProxy.Updates.Count + (PosterOf(foreign) == null ? 0 : 1), 0);

updater.Dispose();
var updater2 = new ChannelItemUpdater(library, paths, json, logManager);
clip.SetImage(new ItemImageInfo { Path = LocalFile, Type = ImageType.Primary }, 0);
LibraryProxy.Updates.Clear();
Changed(updater2, clip);
Check("applied posters survive a restart", PosterOf(clip) == LocalFile && LibraryProxy.Updates.Count == 0, true);

string StateOf(BaseItem item) => item.GetProviderId("OmbiStatus");
BaseItem Titled(string externalId, long id, string state)
{
    // With the keys ChannelItemUpdater gives channel items.
    var item = new Video
    {
        ExternalId = externalId,
        InternalId = id,
        PresentationUniqueKey = ChannelItemIds.PresentationKey(externalId) ?? externalId
    };
    item.SetProviderId("OmbiStatus", state);
    LibraryProxy.ByExternalId.Add(item);
    return item;
}

var inPopular = Titled("ombirequests|movie|603", 50, "None");
var inAll = Titled("ombirequests|movie|603", 51, "None");
var otherMovie = Titled("ombirequests|movie|604", 52, "None");
var show = Titled("ombirequests|tv|1399", 53, "None");
var showInAll = Titled("ombirequests|tv|1399|tv:all", 56, "None");
void RequestChanged(string type, int id, MediaItemDto details, bool withdrawn = false) =>
    updater2.ApplyRequestChange(new RequestChangedEventArgs(type, id, details, withdrawn));

LibraryProxy.Updates.Clear();
RequestChanged("movie", 603, new MediaItemDto { Status = "Approved" });
Check("both folders show the new state", StateOf(inPopular) + "/" + StateOf(inAll), "Approved/Approved");
Check("other titles untouched", StateOf(otherMovie), "None");
Check("one save per changed item", LibraryProxy.Updates.Count, 2);
RequestChanged("movie", 603, null);
Check("known state kept without details", StateOf(inPopular), "Approved");
RequestChanged("movie", 604, null);
Check("without details at least \"requested\"", StateOf(otherMovie), "Requested");
RequestChanged("tv", 1399, new MediaItemDto { Status = "Requested" });
Check("series updated in every copy", StateOf(show) + "/" + StateOf(showInAll), "Requested/Requested");
LibraryProxy.Updates.Clear();
RequestChanged("movie", 603, new MediaItemDto { Status = "Approved" });
Check("nothing saved when the state is the same", LibraryProxy.Updates.Count, 0);
RequestChanged("movie", 604, new MediaItemDto { Status = "None" }, withdrawn: true);
Check("withdrawn: back to \"not requested\"", StateOf(otherMovie), "None");
RequestChanged("movie", 603, null, withdrawn: true);
Check("withdrawn without details: state kept", StateOf(inPopular), "Approved");
updater2.Dispose();

// ---------------------------------------------------------------------------------------------
Section("Placeholder videos of the movies (the Apple TV app needs a media source)");
var placeholderDir = Path.Combine(dataDir, PlaceholderVideos.FolderName);
var allStates = Enum.GetNames(typeof(MediaStatus));
byte[] VideoResource(string status, string lang)
{
    using var stream = typeof(Plugin).Assembly.GetManifestResourceStream($"OmbiRequests.Videos.placeholder-{status}-{lang}.mp4");
    using var memory = new MemoryStream();
    stream?.CopyTo(memory);
    return memory.ToArray();
}

int VideosIn(string lang) => allStates.Count(s => File.Exists(Path.Combine(placeholderDir, s + ".mp4"))
    && File.ReadAllBytes(Path.Combine(placeholderDir, s + ".mp4")).SequenceEqual(VideoResource(s, lang)));
Check("a video per state and language in the plugin", allStates.Count(s => VideoResource(s, "de").Length > 1000 && VideoResource(s, "en").Length > 1000), 6);
await RootFolders();
Check("videos written in the channel's language", VideosIn("de"), 6);
config.Language = UiLanguage.English;
await RootFolders();
Check("a language switch rewrites the videos under the same paths", VideosIn("en"), 6);
config.Language = UiLanguage.Auto;
await RootFolders();
Check("and back", VideosIn("de"), 6);

var listedMovies = (await Children("ombirequests|list|movie:popular")).Concat(await Children("ombirequests|list|movie:all:M")).ToList();
var movieSource = listedMovies[0].MediaSources.SingleOrDefault();
Check("movie: one media source, the video of its state", movieSource?.Path, Path.Combine(placeholderDir, listedMovies[0].ProviderIds["OmbiStatus"] + ".mp4"));
Check("every movie gets the video of its own state",
    listedMovies.Count(i => i.MediaSources.Count == 1 && i.MediaSources[0].Path == Path.Combine(placeholderDir, i.ProviderIds["OmbiStatus"] + ".mp4")) + " of " + listedMovies.Count,
    listedMovies.Count + " of " + listedMovies.Count);
Check("states in the test lists", listedMovies.Select(i => i.ProviderIds["OmbiStatus"]).Distinct().Count() > 1, true);
Check("the source brings its streams, so Emby does not probe the file",
    string.Join(",", movieSource.MediaStreams.Select(s => $"{s.Type} {s.Codec} {s.Width}")) + " " + movieSource.Protocol + " " + movieSource.Container,
    "Video h264 1920,Audio aac  File mp4");
Check("runtime of the video", movieSource.RunTimeTicks, TimeSpan.FromSeconds(10).Ticks);
Check("series have no media source", (await Children("ombirequests|list|tv:popular")).Sum(i => i.MediaSources.Count), 0);

LibraryProxy.Updates.Clear();
var updater3 = new ChannelItemUpdater(library, paths, json, logManager);
string StoredSource(BaseItem item) => PlaceholderVideos.StoredPath(json, item.GetProviderId(PlaceholderVideos.MediaSourcesProviderKey));
var placeholderMovie = new Video { ExternalId = "ombirequests|movie|700", InternalId = 70, PresentationUniqueKey = "ombirequests|movie|700" };
placeholderMovie.SetProviderId("OmbiStatus", "Requested");
Changed(updater3, placeholderMovie);
Check("movie of an older version gets its video right away", StoredSource(placeholderMovie) + " " + LibraryProxy.Updates.Count, Path.Combine(placeholderDir, "Requested.mp4") + " 1");
var storedSources = json.DeserializeFromString<MediaBrowser.Model.Dto.MediaSourceInfo[]>(
    System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(placeholderMovie.GetProviderId("channel_item_mediasources"))));
Check("stored the way Emby stores channel media sources (base64 JSON array)", storedSources.Length + " " + storedSources[0].Container + " " + storedSources[0].MediaStreams.Count, "1 mp4 2");
LibraryProxy.Updates.Clear();
Changed(updater3, placeholderMovie);
Check("nothing saved while the video fits the state", LibraryProxy.Updates.Count, 0);
placeholderMovie.SetProviderId("OmbiStatus", "Approved");
Changed(updater3, placeholderMovie);
Check("a new state (e.g. after a request) switches the video", StoredSource(placeholderMovie) + " " + LibraryProxy.Updates.Count, Path.Combine(placeholderDir, "Approved.mp4") + " 1");
placeholderMovie.ProviderIds.Remove("OmbiStatus");
Changed(updater3, placeholderMovie);
Check("without a state: \"not in Emby yet\"", StoredSource(placeholderMovie), Path.Combine(placeholderDir, "None.mp4"));
var placeholderSeries = new Series { ExternalId = "ombirequests|tv|1399|tv:popular", InternalId = 71 };
var libraryVideo = new Video { InternalId = 72, Name = "Home video" };
Changed(updater3, placeholderSeries);
Changed(updater3, libraryVideo);
Check("series and library items get no video", (StoredSource(placeholderSeries) ?? "-") + " " + (StoredSource(libraryVideo) ?? "-"), "- -");
updater3.Dispose();

var playback = new PlaceholderPlayback(Fake.Create<IUserDataManager, UserDataManagerProxy>(), logManager);
void Playback(BaseItem item, UserDataSaveReason reason, UserItemData data) =>
    playback.OnUserDataSaved(null, new UserDataSaveEventArgs { SaveReason = reason, User = UserManagerProxy.Boss, Item = item, UserData = data });
UserDataManagerProxy.Saved.Clear();
UserDataManagerProxy.Current = new UserItemData { Played = true, PlayCount = 1, LastPlayedDate = DateTimeOffset.UtcNow, IsFavorite = true };
Playback(placeholderMovie, UserDataSaveReason.PlaybackFinished, UserDataManagerProxy.Current);
await WaitFor(() => UserDataManagerProxy.Saved.Count > 0);
var reset = UserDataManagerProxy.Saved.FirstOrDefault();
Check("after the placeholder the movie is not watched, the heart stays",
    reset.Data == null ? "(nothing saved)" : $"{reset.Data.Played} {reset.Data.PlayCount} {reset.Data.PlaybackPositionTicks} {reset.Data.LastPlayedDate == null} {reset.Data.IsFavorite} {reset.Reason}",
    "False 0 0 True True TogglePlayed");
UserDataManagerProxy.Saved.Clear();
Playback(placeholderMovie, UserDataSaveReason.PlaybackProgress, new UserItemData { PlaybackPositionTicks = 50_000_000 });
await WaitFor(() => UserDataManagerProxy.Saved.Count > 0);
Check("no resume position either", UserDataManagerProxy.Saved.FirstOrDefault().Data?.PlaybackPositionTicks, 0L);
UserDataManagerProxy.Saved.Clear();
Playback(placeholderMovie, UserDataSaveReason.TogglePlayed, new UserItemData { Played = true });
Playback(placeholderMovie, UserDataSaveReason.UpdateUserRating, new UserItemData { Played = true, IsFavorite = true });
Playback(placeholderMovie, UserDataSaveReason.PlaybackStart, new UserItemData());
Playback(new MediaBrowser.Controller.Entities.Movies.Movie { Name = "Dune", InternalId = 73 }, UserDataSaveReason.PlaybackFinished, new UserItemData { Played = true });
await Task.Delay(300);
Check("own resets, the heart, untouched states and library movies are left alone", UserDataManagerProxy.Saved.Count, 0);
UserDataManagerProxy.Current = null;

var letters = new[] { ("Ärger im Paradies", "A"), ("the Matrix", "T"), ("(500) Days of Summer", "#"), ("東京物語", "#"), (string.Empty, "#"), ("Élite", "E") };
Check("A-Z folder of titles", string.Join(" ", letters.Select(l => OmbiChannel.LetterOf(l.Item1))), string.Join(" ", letters.Select(l => l.Item2)));

// ---------------------------------------------------------------------------------------------
Section("Other plugins' poster overlays");
ImageProcessorProxy.Enhancers = new IImageEnhancer[] { new FakeCoverArt(), new StatusBannerEnhancer() };
var filter = new ForeignOverlayFilter(Fake.Create<IImageProcessor, ImageProcessorProxy>());
filter.Run();
filter.Run();
var registered = ImageProcessorProxy.Enhancers;
Check("enhancers kept, none wrapped twice", registered.Length + "/" + registered[0].GetType().Name + "/" + registered[1].GetType().Name, "2/ChannelExcludingEnhancer/StatusBannerEnhancer");
var libraryMovie = new MediaBrowser.Controller.Entities.Movies.Movie { Name = "Dune" };
Check("Cover Art leaves channel posters out", registered[0].Supports(new Video { ExternalId = "ombirequests|movie|603" }, ImageType.Primary), false);
Check("Cover Art leaves channel folders out", registered[0].Supports(new Folder { ExternalId = "ombirequests|list|movie:all:A" }, ImageType.Primary), false);
Check("Cover Art still works for the library", registered[0].Supports(libraryMovie, ImageType.Primary), true);
Check("cache key passed through", registered[0].GetConfigurationCacheKey(libraryMovie, ImageType.Primary), "coverart-v1");
config.HideOtherOverlays = false;
Check("switched off: Cover Art takes channel posters again", registered[0].Supports(new Video { ExternalId = "ombirequests|movie|603" }, ImageType.Primary), true);
config.HideOtherOverlays = true;

// ---------------------------------------------------------------------------------------------
Section("Quota, withdrawing, approvals");
var boss = UserManagerProxy.Boss;
var changes = new List<RequestChangedEventArgs>();
service.RequestChanged += (sender, e) => changes.Add(e);

var bossQuotas = await service.GetQuotasAsync(await service.GetIdentityAsync(boss, CancellationToken.None), CancellationToken.None);
Check("quota only where Ombi has a limit", string.Join(",", bossQuotas.Select(q => $"{q.MediaType} {q.Remaining}/{q.Limit}")), "movie 3/10");
var annaQuotas = await service.GetQuotasAsync(await service.GetIdentityAsync(UserManagerProxy.Anna, CancellationToken.None), CancellationToken.None);
Check("no quota without limits", annaQuotas.Count, 0);

var withdrawn = await service.WithdrawAsync(boss, "movie", 100004, null, CancellationToken.None);
Check("own pending movie request withdrawn", withdrawn.Success, true);
Check("Ombi deletes exactly that request", string.Join(",", ombiServer.Calls.Where(c => c.Method == "DELETE").Select(c => c.Path)), "/api/v1/Request/movie/4");
Check("message about it", withdrawn.Message, "Die Anfrage für \"Movie 100004\" wurde zurückgezogen.");
Check("event for the banner", changes.LastOrDefault()?.Withdrawn == true && changes.Last().TmdbId == 100004, true);
Check("someone else's request stays", (await service.WithdrawAsync(boss, "movie", 100009, null, CancellationToken.None)).Message, "Es gibt keine Anfrage von dir für diesen Titel.");
Check("approved request stays", (await service.WithdrawAsync(boss, "movie", 100011, null, CancellationToken.None)).Message,
    "Die Anfrage für \"Movie 100011\" ist schon genehmigt und kann nicht mehr zurückgezogen werden.");
Check("approved request: no withdraw button", (await service.GetMyRequestsAsync(boss, CancellationToken.None)).First(r => r.TmdbId == 100011).CanWithdraw, false);
config.WithdrawApprovedRequests = true;
Check("approved request: withdraw button with the setting", (await service.GetMyRequestsAsync(boss, CancellationToken.None)).First(r => r.TmdbId == 100011).CanWithdraw, true);
Check("approved request withdrawn with the setting", (await service.WithdrawAsync(boss, "movie", 100011, null, CancellationToken.None)).Success
    && !ombiServer.MovieRequests.Any(r => (int)r["theMovieDbId"] == 100011), true);
config.WithdrawApprovedRequests = false;
Check("available request stays", (await service.WithdrawAsync(UserManagerProxy.Anna, "movie", 100003, null, CancellationToken.None)).Message,
    "\"Movie 100003\" ist schon in Emby verfügbar.");
Check("season 1 alone does not take a request for seasons 1+2", (await service.WithdrawAsync(boss, "tv", 500008, new List<int> { 1 }, CancellationToken.None)).Success, false);
Check("seasons 1+2 withdrawn", (await service.WithdrawAsync(boss, "tv", 500008, new List<int> { 1, 2 }, CancellationToken.None)).Success, true);
Check("season request deleted", ombiServer.Calls.Any(c => c.Method == "DELETE" && c.Path == "/api/v1/Request/tv/child/80"), true);
Check("another episode does not take an episode request", (await service.WithdrawAsync(boss, "tv", 590001, null, new List<string> { "1:5" }, CancellationToken.None)).Success, false);
Check("episode request withdrawn", (await service.WithdrawAsync(boss, "tv", 590001, null, new List<string> { "1:4" }, CancellationToken.None)).Success
    && ombiServer.Calls.Any(c => c.Method == "DELETE" && c.Path == "/api/v1/Request/tv/child/90"), true);

// Season requests stay while somebody wants one of their seasons, and only those (anna's S1 and S2 of 590003).
var seasonWishes = new RequestInterest(null, null, null);
var seasonService = new RequestService(ombi, () => config, Fake.Create<IServerConfigurationManager, ServerConfigProxy>(), new Lazy<ILibraryManager>(() => library), logger, seasonWishes);
var fritz = new User { Name = "fritz", InternalId = 9 };
seasonWishes.Add("tv", 590003, 8, new List<int> { 1, 2 });
seasonWishes.Add("tv", 590003, 7, new List<int> { 1 });
seasonWishes.Add("tv", 590003, 9, new List<int> { 2 });
bool ChildExists(int id) => ombiServer.TvRequests.Any(r => (int)r["id"] == id);
Check("the owner withdraws: both stay, others want them", (await seasonService.WithdrawAsync(UserManagerProxy.Anna, "tv", 590003, null, CancellationToken.None)).Success + " " + ChildExists(97) + " " + ChildExists(98),
    "False True True");
await seasonService.WithdrawAsync(boss, "tv", 590003, new List<int> { 1 }, CancellationToken.None);
Check("the last one wanting season 1 withdraws: only the season 1 request goes", ChildExists(97) + " " + ChildExists(98), "False True");
await seasonService.WithdrawAsync(fritz, "tv", 590003, new List<int> { 2 }, CancellationToken.None);
Check("then season 2 as well", ChildExists(98), false);

// Wishes of series count per season and episode: somebody wanting season 2 does not keep season 1.
var wishes = new RequestInterest(null, null, null);
wishes.Add("tv", 1, 8, new List<int> { 1 });
wishes.Add("tv", 1, 7, new List<int> { 2 });
Check("someone else's season does not count", wishes.OthersCount("tv", 1, 8, new List<int> { 1 }), 0);
wishes.Add("tv", 1, 9);
Check("a wish for the whole series counts for every season", wishes.OthersCount("tv", 1, 8, new List<int> { 1 }), 1);
wishes.Add("tv", 1, 7, null, new List<string> { "1:3" });
Check("an episode wish counts for its season", wishes.OthersCount("tv", 1, 8, new List<int> { 1 }), 2);
Check("withdrawing a season takes back its episode wishes", wishes.Remove("tv", 1, 7, new List<int> { 1 }) + " " + wishes.OthersCount("tv", 1, 8, new List<int> { 1 }), "True 1");
Check("everybody who wants a part of the series", wishes.Users("tv", 1).Count, 3);

Check("managing all requests follows the Ombi roles (admin, user, power user, admin role switched off)",
    string.Join(",", new[] { "boss", "anna", "power", "former" }.Select(n => service.CanManageRequestsAsync(new User { Name = n }, CancellationToken.None).Result)),
    "True,False,True,False");
Check("status tells the web app", (await service.GetStatusAsync(boss, CancellationToken.None)).IsAdmin + "/" + (await service.GetStatusAsync(UserManagerProxy.Anna, CancellationToken.None)).IsAdmin, "True/False");
var all = await service.GetAllRequestsAsync(false, CancellationToken.None);
Check("all requests without available ones, newest first", string.Join(", ", all.Select(p => $"{p.MediaType} {p.TmdbId} {p.Status}")),
    "tv 500002 Requested, tv 500003 Denied, tv 500001 Approved, movie 100009 Requested, movie 100002 Denied, movie 100001 Approved");
Check("requester shown", all.First(p => p.TmdbId == 100009).RequestedBy, "Anna");
Check("with available ones", (await service.GetAllRequestsAsync(true, CancellationToken.None)).Count(p => p.Status == "Available"), 3);
var approved = await service.DecideAsync(boss, "movie", 5, 100009, null, CancellationToken.None);
Check("approved", approved.Success && (bool)ombiServer.MovieRequests.First(r => (int)r["id"] == 5)["approved"], true);
var denied = await service.DecideAsync(boss, "tv", 21, 500002, "Gibt es schon", CancellationToken.None);
Check("denied with reason", denied.Success ? (string)ombiServer.TvRequests.First(r => (int)r["id"] == 21)["deniedReason"] : "failed", "Gibt es schon");
Check("nothing waiting any more", (await service.GetAllRequestsAsync(false, CancellationToken.None)).Count(p => p.Status == "Requested"), 0);
await service.DecideAsync(boss, "movie", 5, 100009, "Doch nicht", CancellationToken.None);
var deniedLater = (await service.GetAllRequestsAsync(false, CancellationToken.None)).First(p => p.RequestId == 5);
Check("approved request denied afterwards", deniedLater.Status + " / " + deniedLater.DeniedReason, "Denied / Doch nicht");
await service.DecideAsync(boss, "movie", 5, 100009, null, CancellationToken.None);
Check("denied request approved again", (await service.GetAllRequestsAsync(false, CancellationToken.None)).First(p => p.RequestId == 5).Status, "Approved");
Check("unknown request reported", (await service.DecideAsync(boss, "movie", 999, 0, null, CancellationToken.None)).Success, false);

// Two users want the same movie: the request stays until nobody wants it any more, in either order.
var anna = UserManagerProxy.Anna;
bool MovieRequested(int tmdb) => ombiServer.MovieRequests.Any(r => (int)r["theMovieDbId"] == tmdb);
Check("first user requests", (await service.RequestAsync(anna, "movie", 100060, TvRequestScope.All, null, null, CancellationToken.None)).Success, true);
Check("second user gets \"already requested\"", (await service.RequestAsync(boss, "movie", 100060, TvRequestScope.All, null, null, CancellationToken.None)).Success, false);
var shared = (await service.GetAllRequestsAsync(false, CancellationToken.None)).First(p => p.TmdbId == 100060);
Check("admin list: requester and who else wants it", shared.RequestedBy + " / " + string.Join(",", shared.AlsoWantedBy), "Anna / boss");
var kept = await service.WithdrawAsync(anna, "movie", 100060, null, CancellationToken.None);
Check("the owner withdraws: kept for the other user", kept.Message + " / " + MovieRequested(100060),
    "\"Movie 100060\" bleibt angefragt, weil ihn sich noch jemand anderes wünscht. / True");
var last = await service.WithdrawAsync(boss, "movie", 100060, null, CancellationToken.None);
Check("the other user withdraws too: request gone", last.Message + " / " + MovieRequested(100060), "Die Anfrage für \"Movie 100060\" wurde zurückgezogen. / False");

await service.RequestAsync(anna, "movie", 100061, TvRequestScope.All, null, null, CancellationToken.None);
await service.RequestAsync(boss, "movie", 100061, TvRequestScope.All, null, null, CancellationToken.None);
Check("the other user withdraws first: only the wish goes", (await service.WithdrawAsync(boss, "movie", 100061, null, CancellationToken.None)).Message + " / " + MovieRequested(100061),
    "Dein Wunsch nach \"Movie 100061\" ist entfernt, die Anfrage eines anderen Benutzers bleibt bestehen. / True");
Check("then the owner: request gone", (await service.WithdrawAsync(anna, "movie", 100061, null, CancellationToken.None)).Success && !MovieRequested(100061), true);

await service.RequestAsync(anna, "movie", 100062, TvRequestScope.All, null, null, CancellationToken.None);
await service.RequestAsync(boss, "movie", 100062, TvRequestScope.All, null, null, CancellationToken.None);
await service.WithdrawAsync(anna, "movie", 100062, null, CancellationToken.None);
await service.RequestAsync(anna, "movie", 100062, TvRequestScope.All, null, null, CancellationToken.None);
Check("the owner wants it again: the other user's withdrawal leaves it", (await service.WithdrawAsync(boss, "movie", 100062, null, CancellationToken.None)).Success && MovieRequested(100062), true);

// An admin deletes a request: gone, and nobody's wish counts any more.
var annaRequest = (int)ombiServer.MovieRequests.First(r => (int)r["theMovieDbId"] == 100062)["id"];
var deleted = await service.DeleteRequestAsync(boss, "movie", annaRequest, 100062, CancellationToken.None);
Check("admin deletes a request", deleted.Message + " / " + MovieRequested(100062), "Anfrage gelöscht. Der Titel kann wieder angefragt werden. / False");
Check("wishes forgotten", (await service.WithdrawAsync(anna, "movie", 100062, null, CancellationToken.None)).Message, "Es gibt keine Anfrage von dir für diesen Titel.");

// ---------------------------------------------------------------------------------------------
Section("Library pages: missing episodes, problem reports");
BaseItem.UserManager = Fake.Create<IUserManager, UserManagerProxy>();
var libraryFilm = new MediaBrowser.Controller.Entities.Movies.Movie { Name = "Dune (Bibliothek)", InternalId = 70 };
libraryFilm.SetProviderId("Tmdb", "100030");
var librarySeries = new MediaBrowser.Controller.Entities.TV.Series { Name = "Serie (Bibliothek)", InternalId = 71 };
librarySeries.SetProviderId("Tmdb", "500999");
LibraryProxy.ById[70] = libraryFilm;
LibraryProxy.ById[71] = librarySeries;
LibraryProxy.ById[72] = new Video { ExternalId = "ombirequests|movie|603", InternalId = 72 };

var filmInfo = await service.GetLibraryItemAsync(boss, "70", CancellationToken.None);
Check("movie: problem report possible", $"{filmInfo?.MediaType} {filmInfo?.TmdbId} {filmInfo?.CanReportIssue} {filmInfo?.IssueCategories.Count}", "movie 100030 True 2");
var seriesInfo = await service.GetLibraryItemAsync(boss, "71", CancellationToken.None);
Check("series: missing episodes counted (not the requested ones)", seriesInfo?.MissingEpisodes, 1);
Check("channel items are no library titles", await service.GetLibraryItemAsync(boss, "72", CancellationToken.None), null);
Check("unknown item", await service.GetLibraryItemAsync(boss, "999", CancellationToken.None), null);
LibraryProxy.Hidden.Add(71);
Check("titles the user may not see", await service.GetLibraryItemAsync(boss, "71", CancellationToken.None), null);
LibraryProxy.Hidden.Clear();

var reported = await service.ReportIssueAsync(boss, "70", 2, "Ton fehlt", "ab Minute 5", CancellationToken.None);
var issue = ombiServer.Issues.LastOrDefault();
Check("problem reported", reported.Success, true);
Check("issue sent to Ombi", $"{issue?["title"]} | {issue?["requestType"]} | {issue?["providerId"]} | {issue?["subject"]} | {issue?["issueCategoryId"]}",
    "Dune (Bibliothek) | 1 | 100030 | Ton fehlt | 2");
Check("reported as the user", ombiServer.Calls.Last(c => c.Path == "/api/v1/Issues").User, "boss");
Check("unknown category refused", (await service.ReportIssueAsync(boss, "70", 99, "x", "y", CancellationToken.None)).Success, false);

// ---------------------------------------------------------------------------------------------
Section("Favorites: heart requests, removing it withdraws");
SessionManagerProxy.Messages.Clear();
var favorites = new FavoriteRequestHandler(Fake.Create<IUserDataManager, UserDataManagerProxy>(), Fake.Create<ISessionManager, SessionManagerProxy>(), paths, json, logManager);
var channelMovie = new Video { ExternalId = "ombirequests|movie|100050", InternalId = 60 };
void Heart(bool favorite) => favorites.OnUserDataSaved(null, new UserDataSaveEventArgs
{
    SaveReason = UserDataSaveReason.UpdateUserRating,
    User = boss,
    Item = channelMovie,
    UserData = new UserItemData { IsFavorite = favorite }
});

Heart(true);
await WaitFor(() => SessionManagerProxy.Messages.Count >= 1);
Check("heart requests as the user", ombiServer.Calls.Any(c => c.Method == "POST" && c.Path == "/api/v1/Request/movie" && c.User == "boss"), true);
Check("confirmation with quota", SessionManagerProxy.Messages.LastOrDefault().Text, "\"Movie 100050\" wurde angefragt. Noch 3 Filmanfragen übrig.");
var requestId = (int)ombiServer.MovieRequests.Last()["id"];
Heart(false);
await WaitFor(() => SessionManagerProxy.Messages.Count >= 2);
Check("removing the heart withdraws", ombiServer.Calls.Any(c => c.Method == "DELETE" && c.Path == "/api/v1/Request/movie/" + requestId), true);
Check("message about it", SessionManagerProxy.Messages.LastOrDefault().Header, "Anfrage zurückgezogen");
var deletesBefore = ombiServer.Calls.Count(c => c.Method == "DELETE");
var otherTitle = new Video { ExternalId = "ombirequests|movie|100001", InternalId = 61 };
favorites.OnUserDataSaved(null, new UserDataSaveEventArgs { SaveReason = UserDataSaveReason.UpdateUserRating, User = boss, Item = otherTitle, UserData = new UserItemData { IsFavorite = false } });
await Task.Delay(300);
Check("titles not requested with the heart are left alone", ombiServer.Calls.Count(c => c.Method == "DELETE"), deletesBefore);

var requestedByAnna = new Video { ExternalId = "ombirequests|movie|100009", InternalId = 62 };
SessionManagerProxy.Messages.Clear();
favorites.OnUserDataSaved(null, new UserDataSaveEventArgs { SaveReason = UserDataSaveReason.UpdateUserRating, User = boss, Item = requestedByAnna, UserData = new UserItemData { IsFavorite = true } });
await WaitFor(() => SessionManagerProxy.Messages.Count >= 1);
favorites.OnUserDataSaved(null, new UserDataSaveEventArgs { SaveReason = UserDataSaveReason.UpdateUserRating, User = boss, Item = requestedByAnna, UserData = new UserItemData { IsFavorite = false } });
await WaitFor(() => SessionManagerProxy.Messages.Count >= 2);
Check("heart on someone else's request: removing it only takes back the wish", SessionManagerProxy.Messages.LastOrDefault().Text + " / " + ombiServer.MovieRequests.Any(r => (int)r["id"] == 5),
    "Dein Wunsch nach \"Movie 100009\" ist entfernt, die Anfrage eines anderen Benutzers bleibt bestehen. / True");

// ---------------------------------------------------------------------------------------------
Section("\"Now available\" messages");
SessionManagerProxy.Messages.Clear();
AvailabilityNotifier.SessionStartDelay = TimeSpan.Zero;
var notifier = new AvailabilityNotifier(Fake.Create<IUserManager, UserManagerProxy>(), Fake.Create<ISessionManager, SessionManagerProxy>(), paths, json, logManager);
await notifier.CheckAsync();
Check("first check only remembers", SessionManagerProxy.Messages.Count, 0);
ombiServer.MovieRequests.First(r => (int)r["id"] == 1)["available"] = true;
ombiServer.MovieRequests.First(r => (int)r["id"] == 5)["available"] = true;
await notifier.CheckAsync();
Check("message to the online requester", string.Join(" | ", SessionManagerProxy.Messages.Select(m => m.SessionId + ": " + m.Text)), "boss-web: \"Movie 100001\" ist jetzt in Emby verfügbar.");
Check("offline requester waits", notifier.PendingCount, 1);
await notifier.CheckAsync();
Check("no second message for the same title", SessionManagerProxy.Messages.Count, 1);
SessionManagerProxy.Sessions.Add(new SessionInfo { Id = "anna-tv", UserInternalId = 8 });
notifier.OnSessionStarted(null, new SessionEventArgs { SessionInfo = SessionManagerProxy.Sessions.Last() });
await WaitFor(() => SessionManagerProxy.Messages.Count >= 2);
Check("message when the user comes online", SessionManagerProxy.Messages.LastOrDefault().SessionId + ": " + SessionManagerProxy.Messages.LastOrDefault().Text, "anna-tv: \"Movie 100009\" ist jetzt in Emby verfügbar.");
Check("nothing waiting any more", notifier.PendingCount, 0);
var restarted = new AvailabilityNotifier(Fake.Create<IUserManager, UserManagerProxy>(), Fake.Create<ISessionManager, SessionManagerProxy>(), paths, json, logManager);
await restarted.CheckAsync();
Check("after a restart nothing is sent twice", SessionManagerProxy.Messages.Count, 2);
notifier.Dispose();
restarted.Dispose();

// ---------------------------------------------------------------------------------------------
Section("Lists of the requests page: cached, pages at once");
var callsBefore = ombiServer.Calls.Count(c => c.Path.StartsWith("/api/v2/Search/movie/upcoming/", StringComparison.Ordinal));
int ListCalls(string list) => ombiServer.Calls.Count(c => c.Path.StartsWith("/api/v2/Search/movie/" + list + "/", StringComparison.Ordinal)) - callsBefore;
var firstLoad = await service.DiscoverAsync(boss, null, "movie:upcoming", 40, CancellationToken.None);
Check("two pages for 40 titles", ListCalls("upcoming"), 2);
var again = await service.DiscoverAsync(UserManagerProxy.Anna, null, "movie:upcoming", 40, CancellationToken.None);
Check("shown again: from the cache, same titles", ListCalls("upcoming") + " " + (string.Join(",", again.Select(i => i.TmdbId)) == string.Join(",", firstLoad.Select(i => i.TmdbId))), "2 True");
again[0].Status = "Changed";
Check("every caller gets its own copies", (await service.DiscoverAsync(boss, null, "movie:upcoming", 40, CancellationToken.None))[0].Status != "Changed", true);
await service.RequestAsync(boss, "movie", firstLoad[0].TmdbId, TvRequestScope.All, null, null, CancellationToken.None);
var afterRequest = await service.DiscoverAsync(boss, null, "movie:upcoming", 40, CancellationToken.None);
Check("after a request the list is there at once, with the new state", afterRequest[0].Status, "Requested");
await WaitFor(() => ListCalls("upcoming") >= 3);
Check("only the page with the title is loaded again, in the background", ListCalls("upcoming"), 3);
await service.WarmUpAsync(CancellationToken.None);
var loadedAhead = ombiServer.Calls.Count(c => c.Path.StartsWith("/api/v2/Search/movie/popular/", StringComparison.Ordinal));
await service.DiscoverAsync(UserManagerProxy.Anna, OmbiIdentity.ForAlias("someone"), "movie:popular", 40, CancellationToken.None);
Check("lists loaded ahead serve everybody with the channel's language",
    ombiServer.Calls.Count(c => c.Path.StartsWith("/api/v2/Search/movie/popular/", StringComparison.Ordinal)), loadedAhead);

// ---------------------------------------------------------------------------------------------
Section("Ombi or its proxy busy (503)");
int CallsTo(string path) => ombiServer.Calls.Count(c => c.Path == path);
ombiServer.BusyResponses = 1;
var readBefore = CallsTo("/api/v2/Search/movie/100777");
Check("a read is tried again", (await plugin.OmbiClient.GetMovieAsync(null, 100777, CancellationToken.None))?.theMovieDbId + " after " + (CallsTo("/api/v2/Search/movie/100777") - readBefore) + " calls",
    "100777 after 2 calls");
await service.GetIdentityAsync(boss, CancellationToken.None);
ombiServer.BusyResponses = 1;
var postsBefore = CallsTo("/api/v1/Request/movie");
string busyOutcome;
try
{
    busyOutcome = (await service.RequestAsync(boss, "movie", 100031, TvRequestScope.All, null, null, CancellationToken.None)).Success.ToString();
}
catch (OmbiException ex)
{
    busyOutcome = "HTTP " + (int?)ex.StatusCode;
}
Check("a request is never sent twice", busyOutcome + " after " + (CallsTo("/api/v1/Request/movie") - postsBefore) + " call", "HTTP 503 after 1 call");

// ---------------------------------------------------------------------------------------------
Section("Who may use the requests page and the requests folder");
var everybody = new[] { boss, UserManagerProxy.Anna };
UserAccess.ApplyPageUsers(config, everybody, "7");
Check("page off for the users not selected, on for users created later",
    config.RequestsPageDisabledUsers + " / " + config.IsRequestsPageEnabled(8) + " / " + config.IsRequestsPageEnabled(99), "8 / False / True");
Check("the web app learns it", (await service.GetStatusAsync(UserManagerProxy.Anna, CancellationToken.None)).PageEnabled + "/" + (await service.GetStatusAsync(boss, CancellationToken.None)).PageEnabled, "False/True");
Check("selection shown again", UserAccess.PageUsers(config, everybody), "7");
config.RequestsPageDisabledUsers = string.Empty;

var embyUsers = Fake.Create<IUserManager, UserManagerProxy>();
var accessLog = logManager.GetLogger("test");
var channelIds = new List<string> { "ours", "other" };
Check("folder: everybody has all channels at first", UserAccess.FolderUsers(embyUsers, everybody, "ours"), "7,8");
UserAccess.ApplyFolderUsers(embyUsers, everybody, "7", "ours", channelIds, accessLog);
var annaPolicy = embyUsers.GetUserPolicy(UserManagerProxy.Anna);
Check("folder taken away, the other channels stay", annaPolicy.EnableAllChannels + " " + string.Join(",", annaPolicy.EnabledChannels) + " / " + UserAccess.FolderUsers(embyUsers, everybody, "ours"),
    "False other / 7");
UserAccess.ApplyFolderUsers(embyUsers, everybody, "7,8", "ours", channelIds, accessLog);
Check("given back: all channels again", embyUsers.GetUserPolicy(UserManagerProxy.Anna).EnableAllChannels, true);
Check("channel list without the requests channel: nothing changes", UserAccess.ApplyFolderUsers(embyUsers, everybody, "7", "ours", new List<string> { "other" }, accessLog), 0);
UserManagerProxy.Policies.Clear();

// ---------------------------------------------------------------------------------------------
Section("Refresh only when something changed, and only as deep as needed");
await channel.RefreshAsync();
ChannelManagerProxy.Folders.Clear();
await channel.RefreshAsync();
Check("nothing changed: Emby does not read the channel", ChannelManagerProxy.Folders.Count, 0);
OmbiChannel.ForgetListed("movie", 200001);
await channel.RefreshAsync();
Check("after a request it is read, without the series of the catalog",
    ChannelManagerProxy.Folders.Contains("ombirequests|list|movie:nowplaying") + " " + ChannelManagerProxy.Folders.Count(f => f.StartsWith("ombirequests|tv|", StringComparison.Ordinal) && f.EndsWith("|tv:all", StringComparison.Ordinal)), "True 0");

config.ChannelMovieListSize = 30;
var fullList = (await Children("ombirequests|list|movie:popular")).Count;
ombiServer.FailPaths.Add("/api/v2/Search/movie/popular/20/");
service.GetType().GetField("listPages", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).SetValue(service,
    Activator.CreateInstance(service.GetType().GetField("listPages", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).FieldType));
await RootFolders();
Check("a list of which a later page fails keeps all its titles", (await Children("ombirequests|list|movie:popular")).Count, fullList);
ombiServer.FailPaths.Clear();
Check("folders are not written again when they are unchanged",
    (await channel.GetChannelItems(new MediaBrowser.Controller.Channels.InternalChannelItemQuery(), CancellationToken.None)).Items.Count(i => i.ForceUpdate), 0);

// ---------------------------------------------------------------------------------------------
Section("Library: read once for all titles of a page");
await service.DiscoverAsync(boss, await service.GetIdentityAsync(boss, CancellationToken.None), "movie:popular", 40, CancellationToken.None);
LibraryProxy.Queries = 0;
await service.DiscoverAsync(boss, await service.GetIdentityAsync(boss, CancellationToken.None), "movie:popular", 40, CancellationToken.None);
Check("no query per title", LibraryProxy.Queries, 0);

// ---------------------------------------------------------------------------------------------
Section("Withdrawing a whole series from \"My requests\" (sent as seasons)");
ombiServer.TvRequests.Add(FakeOmbi.ChildRequest(120, 590010, "anna", new[] { 1, 2 }));
seasonWishes.Add("tv", 590010, 8);
Check("the user's own wish for the whole series does not keep it",
    (await seasonService.WithdrawAsync(UserManagerProxy.Anna, "tv", 590010, new List<int> { 1, 2 }, CancellationToken.None)).Success + " " + ChildExists(120) + " " + seasonWishes.Users("tv", 590010).Count,
    "True False 0");
ombiServer.TvRequests.Add(FakeOmbi.ChildRequest(121, 590011, "anna", new[] { 1, 2 }));
seasonWishes.Add("tv", 590011, 8);
seasonWishes.Add("tv", 590011, 7, new List<int> { 2 });
Check("somebody else's wish still does",
    (await seasonService.WithdrawAsync(UserManagerProxy.Anna, "tv", 590011, new List<int> { 1, 2 }, CancellationToken.None)).Success + " " + ChildExists(121), "False True");

// ---------------------------------------------------------------------------------------------
Section("Heart on, off and on again in quick succession");
channelMovie = new Video { ExternalId = "ombirequests|movie|100060", InternalId = 63 };
SessionManagerProxy.Messages.Clear();
Heart(true);
Heart(false);
Heart(true);
Heart(true);
await WaitFor(() => SessionManagerProxy.Messages.Count >= 3);
await Task.Delay(200);
Check("every change counts, one after another; the same state twice does not",
    string.Join(", ", SessionManagerProxy.Messages.Where(m => m.SessionId == "boss-web").Select(m => m.Header)), "Anfrage gesendet, Anfrage zurückgezogen, Anfrage gesendet");
Check("requested at the end", ombiServer.MovieRequests.Count(r => (int)r["theMovieDbId"] == 100060), 1);

// ---------------------------------------------------------------------------------------------
Section("Availability that comes and goes, failing lookups, damaged files");
SessionManagerProxy.Messages.Clear();
var flipping = new AvailabilityNotifier(Fake.Create<IUserManager, UserManagerProxy>(), Fake.Create<ISessionManager, SessionManagerProxy>(), paths, json, logManager);
await flipping.CheckAsync();
SessionManagerProxy.Messages.Clear();
ombiServer.MovieRequests.First(r => (int)r["id"] == 1)["available"] = false;
await flipping.CheckAsync();
ombiServer.MovieRequests.First(r => (int)r["id"] == 1)["available"] = true;
await flipping.CheckAsync();
Check("no second message when Ombi loses the availability for a while", SessionManagerProxy.Messages.Count, 0);
flipping.Dispose();

var failing = new CatalogEntry { MediaType = "tv", TmdbId = 1 };
var lookupNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
var pauses = new List<double>();
for (var i = 0; i < 4; i++)
{
    failing.LookupFailed(lookupNow);
    pauses.Add((failing.NextLookupUtc.Value - lookupNow).TotalDays);
}
Check("a lookup that keeps failing waits longer each time (days)", string.Join(",", pauses), "1,7,30,30");

var backupFile = new DataFile<List<string>>(dataDir, "backup-test.json", json, logger);
backupFile.Save(new List<string> { "first" });
backupFile.Save(new List<string> { "second" });
File.WriteAllText(Path.Combine(dataDir, "backup-test.json"), "{ broken");
Check("damaged file: the content before the last save", string.Join(",", backupFile.Load()) + " " + backupFile.LoadFailed, "first False");
File.WriteAllText(Path.Combine(dataDir, "backup-test.json"), "{ broken");
File.WriteAllText(Path.Combine(dataDir, "backup-test.json.bak"), "{ broken");
Check("nothing readable is told", backupFile.Load().Count + " " + backupFile.LoadFailed, "0 True");

var brokenDir = Path.Combine(dataDir, "broken");
Directory.CreateDirectory(brokenDir);
File.WriteAllText(Path.Combine(brokenDir, "ombirequests-catalog.json"), "{ broken");
var brokenResult = "no error";
try
{
    await new TitleCatalog(brokenDir, json, ombi, service, () => config, logger).GetEntriesAsync(CancellationToken.None);
}
catch (InvalidOperationException)
{
    brokenResult = "error";
}
Check("unreadable catalog: an error, so Emby keeps the titles", brokenResult, "error");

var builtBefore = new CatalogEntry { MediaType = "movie", TmdbId = 100010, Status = "None" };
var stored = afterFailedTv.First(e => e.TmdbId == 100010);
stored.ListedStatus = null;
builtBefore.PosterUrl = stored.PosterUrl;
reloaded.MarkListed(new[] { builtBefore });
Check("a trailer found while Emby reads the channel is still to be sent", stored.ListedTrailer == null && stored.HasUnlistedChanges(), true);

// ---------------------------------------------------------------------------------------------
Section("Menu entry of the web app");
var release = new TaskCompletionSource<bool>();
ombiServer.HoldPath = "/api/v2/Search/tv/moviedb/";
ombiServer.HoldUntil = release.Task;
var slowCalls = Enumerable.Range(0, 6).Select(_ => ombi.GetTvAsync(null, 500002, CancellationToken.None)).ToList();
await Task.Delay(300);
var statusCall = service.GetStatusAsync(boss, CancellationToken.None);
Check("the status does not wait for slow series details", await Task.WhenAny(statusCall, Task.Delay(5000)) == statusCall && slowCalls.All(c => !c.IsCompleted), true);
release.SetResult(true);
await Task.WhenAll(slowCalls);
ombiServer.HoldPath = null;

ombiServer.Calls.Clear();
var quickStatus = await service.GetStatusAsync(boss, CancellationToken.None, withQuotas: false);
Check("the quick status asks Ombi for no quotas", quickStatus.CanRequest + " " + ombiServer.Calls.Count(c => c.Path.Contains("quota", StringComparison.OrdinalIgnoreCase) || c.Path.Contains("remaining", StringComparison.OrdinalIgnoreCase)), "True 0");

// ---------------------------------------------------------------------------------------------
Section("Tag for API clients");
Check("channel titles bring the tag, folders do not",
    string.Join(",", (await Children("ombirequests|list|movie:popular"))[0].Tags) + " / " + ((await channel.GetChannelItems(new MediaBrowser.Controller.Channels.InternalChannelItemQuery(), CancellationToken.None)).Items[0].Tags?.Count ?? 0), "request-placeholder / 0");
var untaggedMovie = new MediaBrowser.Controller.Entities.Movies.Movie { ExternalId = "ombirequests|movie|700001", InternalId = 701 };
untaggedMovie.MarkTaggedItemsLoaded(); // Emby loads tags with the first read and would replace these.
untaggedMovie.SetTags(new[] { "own" });
var taggedSeries = new MediaBrowser.Controller.Entities.TV.Series { ExternalId = "ombirequests|tv|700002|tv:all", InternalId = 702, PresentationUniqueKey = "ombirequests|tv|700002" };
taggedSeries.MarkTaggedItemsLoaded();
taggedSeries.SetTags(new[] { "request-placeholder" });
var foreignMovie = new MediaBrowser.Controller.Entities.Movies.Movie { ExternalId = "other|1", InternalId = 703 };
var itemsBefore = LibraryProxy.ByExternalId.ToList();
LibraryProxy.ByExternalId.Clear();
LibraryProxy.ByExternalId.AddRange(new BaseItem[] { untaggedMovie, taggedSeries, foreignMovie });
foreach (var item in LibraryProxy.ByExternalId)
{
    LibraryProxy.ById[item.InternalId] = item;
}

LibraryProxy.ChannelEntity = new MediaBrowser.Controller.Channels.Channel { InternalId = 99 };
LibraryProxy.Updates.Clear();
await updater.TagOldItemsAsync(TimeSpan.Zero, CancellationToken.None);
await updater.TagOldItemsAsync(TimeSpan.Zero, CancellationToken.None);
Check("titles of older versions get it once, own tags stay", string.Join(",", untaggedMovie.Tags) + " " + string.Join(",", LibraryProxy.Updates), "own,request-placeholder ombirequests|movie|700001");
Check("other items stay untouched", foreignMovie.Tags.Length, 0);
LibraryProxy.ChannelEntity = null;
LibraryProxy.ByExternalId.Clear();
LibraryProxy.ByExternalId.AddRange(itemsBefore);

// ---------------------------------------------------------------------------------------------
Section("Fewer calls to Ombi: search, library pages, request lists");
int ShowCalls() => ombiServer.Calls.Count(c => c.Path.StartsWith("/api/v2/Search/tv/moviedb/", StringComparison.Ordinal));
int RequestListCalls() => ombiServer.Calls.Count(c => c.Path.StartsWith("/api/v2/Requests/", StringComparison.Ordinal));
object Cache(string name) => service.GetType().GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(service);
void ForgetShows()
{
    ((System.Collections.IDictionary)Cache("channelShowCache")).Clear();
    ((System.Collections.IDictionary)Cache("detailsCache")).Clear();
}

ForgetShows();
ombiServer.Calls.Clear();
var firstSearch = await service.SearchAsync(boss, "show", "all", CancellationToken.None);
var firstCalls = ShowCalls();
((System.Collections.IDictionary)Cache("detailsCache")).Clear();
var secondSearch = await service.SearchAsync(boss, "show", "all", CancellationToken.None);
Check("search: series are loaded once and kept", firstCalls + " " + ShowCalls() + " " + secondSearch.All(i => i.Year == 2019 && i.Seasons == null), "2 2 True");

ForgetShows();
var releaseShows = new TaskCompletionSource<bool>();
ombiServer.HoldPath = "/api/v2/Search/tv/moviedb/";
ombiServer.HoldUntil = releaseShows.Task;
var searchTime = System.Diagnostics.Stopwatch.StartNew();
var quickSearch = await service.SearchAsync(boss, "show", "all", CancellationToken.None);
Check("search: does not wait for slow series", quickSearch.Count + " " + (searchTime.Elapsed < TimeSpan.FromSeconds(10)) + " " + quickSearch[0].Title, "2 True Show 500002");
releaseShows.SetResult(true);
ombiServer.HoldPath = null;

ForgetShows();
await service.GetLibraryItemAsync(boss, "71", CancellationToken.None);
((System.Collections.IDictionary)Cache("detailsCache")).Clear();
ombiServer.Calls.Clear();
Check("library pages: the next page of the series asks Ombi for nothing", (await service.GetLibraryItemAsync(boss, "71", CancellationToken.None)).MissingEpisodes + " " + ShowCalls(), "1 0");

ForgetShows();
ombiServer.Calls.Clear();
await service.GetAllRequestsAsync(false, CancellationToken.None);
await service.GetAllRequestsAsync(true, CancellationToken.None);
var listCalls = RequestListCalls();
service.GetType().GetMethod("ForgetDetails", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Invoke(service, new object[] { "movie", 1 });
await service.GetAllRequestsAsync(false, CancellationToken.None);
Check("all requests: loaded once, and again after a change", listCalls + " " + RequestListCalls(), "2 4");

var appHostProxy = Fake.Create<MediaBrowser.Controller.IServerApplicationHost, AppHostProxy>();
var injector = new OmbiRequests.Web.WebAppInjector(Fake.Create<IServerConfigurationManager, ServerConfigProxy>(), appHostProxy, logger);
var webSource = Path.Combine(PathsProxy.DataPath, "dashboard-ui");
void OldCopy(string emby)
{
    Directory.CreateDirectory(injector.CopyPath);
    File.WriteAllText(Path.Combine(injector.CopyPath, "index.html"), "<body><script src=\"../OmbiRequests/web/client.js?v=0123456789ab\" defer></script></body>");
    File.WriteAllText(Path.Combine(injector.CopyPath, ".ombirequests"), emby + "|0123456789ab|" + webSource);
    ServerConfigProxy.Configuration.DashboardSourcePath = injector.CopyPath;
}

OldCopy(appHostProxy.ApplicationVersion?.ToString());
injector.DisableIfOutdated();
injector.DisableIfOutdated();
Check("a plugin update keeps the web app copy and changes only the script tag",
    injector.IsActive + " " + File.ReadAllText(Path.Combine(injector.CopyPath, "index.html")),
    "True <body><script src=\"../OmbiRequests/web/client.js\" defer></script></body>");
OldCopy("1.2.3.4");
injector.DisableIfOutdated();
Check("the copy of another Emby version is not served", injector.IsActive, false);
ServerConfigProxy.Configuration.DashboardSourcePath = null;

// ---------------------------------------------------------------------------------------------
Section("Home Screen Companion");
var hscFile = Path.Combine(dataDir, "homescreencompanion_cache.json");
var homeTags = new HomeScreenTags(library, appHostProxy, paths, json, logManager);
Check("not installed: nothing to do", homeTags.Describe(), "Home Screen Companion is not installed.");
homeTags.CacheFile = () => hscFile;
BaseItem HomeItem(BaseItem item, long id, string externalId, string status, params string[] tags)
{
    item.InternalId = id;
    item.ExternalId = externalId;
    item.PresentationUniqueKey = ChannelItemIds.PresentationKey(externalId);
    item.SetProviderId(ChannelItemIds.StatusProviderKey, status);
    item.MarkTaggedItemsLoaded();
    item.SetTags(tags);
    LibraryProxy.ById[id] = item;
    return item;
}

string TagsOf(BaseItem item) => string.Join(",", item.Tags);
var lists = (Dictionary<string, List<MediaItemDto>>)typeof(OmbiChannel).GetField("lastLoaded", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static).GetValue(null);
var listsBefore = lists.ToDictionary(l => l.Key, l => l.Value);
var catalogFolders = (config.ChannelAllMovies, config.ChannelAllTv);
lists.Clear();
(config.ChannelAllMovies, config.ChannelAllTv) = (false, false);
lists["movie:popular"] = new List<MediaItemDto>
{
    new MediaItemDto { MediaType = "movie", TmdbId = 810001, ImdbId = "tt810001", Status = "None" },
    new MediaItemDto { MediaType = "movie", TmdbId = 100005, ImdbId = "tt100005", Status = "Available" },
    new MediaItemDto { MediaType = "movie", TmdbId = 810003, ImdbId = "tt810003", Status = "None" }
};
lists["tv:popular"] = new List<MediaItemDto> { new MediaItemDto { MediaType = "tv", TmdbId = 600123, Status = "Requested" } };
var missingMovie = HomeItem(new MediaBrowser.Controller.Entities.Movies.Movie(), 811, "ombirequests|movie|810001", "None", "request-placeholder");
var missingCopy = HomeItem(new MediaBrowser.Controller.Entities.Movies.Movie(), 812, "ombirequests|movie|810001", "None", "request-placeholder");
var presentMovie = HomeItem(new MediaBrowser.Controller.Entities.Movies.Movie(), 813, "ombirequests|movie|100005", "None", "request-placeholder");
var unlistedMovie = HomeItem(new MediaBrowser.Controller.Entities.Movies.Movie(), 814, "ombirequests|movie|810003", "None", "request-placeholder");
var missingSeries = HomeItem(new Series(), 815, "ombirequests|tv|600123|tv:popular", "Requested", "request-placeholder");
var libraryBefore = LibraryProxy.ByExternalId.ToList();
LibraryProxy.ByExternalId.Clear();
LibraryProxy.ByExternalId.AddRange(new[] { missingCopy, missingMovie, presentMovie, unlistedMovie, missingSeries });
void WriteHsc(string content, int minute)
{
    File.WriteAllText(hscFile, content);
    File.SetLastWriteTimeUtc(hscFile, new DateTime(2026, 1, 1, 0, minute, 0, DateTimeKind.Utc));
}

ombiServer.ShowImdbId = "tt0600123";
WriteHsc("{\"imdb_tt810001\":[\"Trending\"],\"imdb_tt100005\":[\"Trending\"],\"imdb_tt0600123\":[\"Trending\",\"Shows\"],\"imdb_tt99\":[]}", 1);
LibraryProxy.Updates.Clear();
await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
Check("switched off: no tags", LibraryProxy.Updates.Count, 0);

config.ShowInHomeScreenCompanion = true;
service.LibraryIndex.Ids("movie");
await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
Check("a missing title gets the tag, on one copy only", TagsOf(missingMovie) + " " + TagsOf(missingCopy), "request-placeholder,Trending request-placeholder");
Check("a title in the library and one on no list do not", TagsOf(presentMovie) + " " + TagsOf(unlistedMovie), "request-placeholder request-placeholder");
Check("a series is found by the IMDb id of its details", TagsOf(missingSeries), "request-placeholder,Shows,Trending");
Check("the items get no IMDb id (Ombi would report them as available)", new[] { missingMovie, missingSeries }.All(i => i.GetProviderId("Imdb") == null), true);

LibraryProxy.Updates.Clear();
ombiServer.Calls.Clear();
await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
Check("nothing new: nothing written, Ombi not asked", LibraryProxy.Updates.Count + " " + ombiServer.Calls.Count, "0 0");

// HSC's own sync takes the tags off (it does not know the titles).
missingMovie.SetTags(new[] { "request-placeholder" });
typeof(HomeScreenTags).GetMethod("OnItemUpdated", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
    .Invoke(homeTags, new object[] { null, new ItemChangeEventArgs(library) { Item = missingMovie } });
await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
Check("tags HSC removed come back", TagsOf(missingMovie), "request-placeholder,Trending");

missingMovie.SetProviderId(ChannelItemIds.StatusProviderKey, "Available");
missingCopy.SetProviderId(ChannelItemIds.StatusProviderKey, "Available");
WriteHsc("{\"imdb_tt810001\":[\"Trending\"],\"imdb_tt0600123\":[\"Shows\"]}", 2);
homeTags = new HomeScreenTags(library, appHostProxy, paths, json, logManager) { CacheFile = () => hscFile };
await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
Check("available: the tag is taken off, also after a restart", TagsOf(missingMovie), "request-placeholder");
Check("a tag whose list lost the title is taken off", TagsOf(missingSeries), "request-placeholder,Shows");

// The list has the third movie first, then the series (now also without the tag "Shows").
config.HomeScreenCompanionTitles = 1;
WriteHsc("{\"imdb_tt100005\":[\"Top\"],\"imdb_tt810003\":[\"Top\"],\"imdb_tt0600123\":[\"Top\",\"Shows\"]}", 3);
await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
Check("limit per tag: from the top of the list, library titles do not count", TagsOf(unlistedMovie) + " " + TagsOf(missingSeries), "request-placeholder,Top request-placeholder,Shows");
config.HomeScreenCompanionTitles = 0;
homeTags.SettingsChanged();
await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
Check("limit 0: all", TagsOf(unlistedMovie) + " " + TagsOf(missingSeries), "request-placeholder,Top request-placeholder,Shows,Top");
config.HomeScreenCompanionTitles = 10;
WriteHsc("{\"imdb_tt0600123\":[\"Shows\"]}", 4);
await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
homeTags.Dispose();

WriteHsc("{ damaged", 5);
var damaged = false;
try
{
    await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
}
catch (System.Text.Json.JsonException)
{
    damaged = true;
}

Check("a half written file changes nothing", damaged + " " + TagsOf(missingSeries), "True request-placeholder,Shows");
config.ShowInHomeScreenCompanion = false;
await homeTags.SyncAsync(TimeSpan.Zero, CancellationToken.None);
Check("switched off: the tags are gone", TagsOf(missingSeries), "request-placeholder");
LibraryProxy.ByExternalId.Clear();
LibraryProxy.ByExternalId.AddRange(libraryBefore);
lists.Clear();
foreach (var pair in listsBefore)
{
    lists[pair.Key] = pair.Value;
}

(config.ChannelAllMovies, config.ChannelAllTv) = catalogFolders;

// ---------------------------------------------------------------------------------------------
Section("Home Screen Companion: missing titles and top lists");
BaseItem.LocalizationManager = Fake.Create<MediaBrowser.Model.Globalization.ILocalizationManager, LocalizationProxy>();
BaseItem.ConfigurationManager = Fake.Create<IServerConfigurationManager, ServerConfigProxy>();
var hscFolder = Path.Combine(dataDir, "hsc");
Directory.CreateDirectory(Path.Combine(hscFolder, "missing_titles"));
var sourcesFile = Path.Combine(hscFolder, "missing_titles", "sources.json");
var hscSettings = new HscConfiguration
{
    ShowMissingTitles = false,
    Tags = new List<HscTag>
    {
        new HscTag { Active = true, Tag = "Top", Url = " https://list/1 ", SourceType = "External" },
        new HscTag { Active = false, Tag = "Off", Url = "https://list/off", SourceType = "External" }
    },
    TopLists = new List<HscTopListSettings>
    {
        new HscTopListSettings { TagName = "Top", ContentType = "Movies" }
    }
};
void WriteSources(params HscStoredTitle[] items)
{
    File.WriteAllText(sourcesFile, json.SerializeToString(new HscSourcesFile
    {
        Sources = new List<HscStoredSource>
        {
            new HscStoredSource { Key = "url|https://list/1", Items = items.ToList() },
            new HscStoredSource { Key = "url|https://list/off", Items = new List<HscStoredTitle> { new HscStoredTitle { Name = "Off", Tmdb = "820099", Type = "movie" } } }
        }
    }));
}

HscStoredTitle Listed(string type, int id) => new HscStoredTitle { Name = "T" + id, Tmdb = id.ToString(), Type = type, Imdb = "tt" + id };
var homeLists = plugin.HomeLists;
homeLists.Source = () => new HscSource { DataFolder = hscFolder, Configuration = hscSettings };
config.HomeScreenCompanionTitles = 2;
ombiServer.ShowImdbId = null;
WriteSources(Listed("movie", 100005), Listed("movie", 820001), Listed("show", 600200), Listed("movie", 820002), Listed("movie", 820003));
string Titles(IEnumerable<MediaItemDto> items) => string.Join(",", items.Select(i => i.TmdbId));
async Task<string> Missing(string type) => Titles(await service.DiscoverAsync(null, null, type + ":lists", 50, CancellationToken.None));

await homeLists.UpdateAsync(CancellationToken.None);
Check("\"Show missing titles\" is off: no titles", await Missing("movie") + "|" + homeLists.IsMissingTitlesOn, "|False");
hscSettings.ShowMissingTitles = true;
Check("the missing titles are found", await homeLists.UpdateAsync(CancellationToken.None), true);
Check("movies in the order of the list, without the one in the library and inactive lists", await Missing("movie"), "820001,820002,820003");
Check("series separately", await Missing("tv"), "600200");
ombiServer.Calls.Clear();
Check("nothing new: Ombi not asked", await homeLists.UpdateAsync(CancellationToken.None) + " " + ombiServer.Calls.Count, "False 0");
File.WriteAllText(sourcesFile, "{ damaged");
var damagedSources = false;
try
{
    await homeLists.UpdateAsync(CancellationToken.None);
}
catch (System.Text.Json.JsonException)
{
    damagedSources = true;
}

Check("a damaged file changes nothing", damagedSources + " " + await Missing("movie"), "True 820001,820002,820003");
WriteSources(Listed("movie", 100005), Listed("movie", 820001), Listed("show", 600200), Listed("movie", 820002), Listed("movie", 820003));

// HSC's library of the top list; Emby adds the items itself, here the test does.
LibraryProxy.Libraries.Clear();
var hscCopies = Path.Combine(hscFolder, "toplists", "Top");
var topLibrary = new VirtualFolderInfo { Name = "Top", ItemId = "9001", Locations = new[] { hscCopies } };
LibraryProxy.Libraries.Add(topLibrary);
LibraryProxy.ById[9001] = new CollectionFolder { InternalId = 9001 };
var topLists = new HomeTopLists(library, Fake.Create<IProviderManager, ProviderManagerProxy>(), Fake.Create<MediaBrowser.Model.IO.IFileSystem, NullProxy>(), appHostProxy, paths, logManager);
typeof(HomeTopLists).GetProperty("Current").SetValue(null, topLists);
var topFolder = Path.Combine(dataDir, "ombirequests-toplists", "Top");
string StrmOf(int id) => Path.Combine(topFolder, HomeTopLists.BaseName(id) + ".strm");
Task<bool> SyncTop() => topLists.SyncAsync(TimeSpan.Zero, CancellationToken.None);

config.ShowInTopLists = false;
await SyncTop();
Check("switched off: no folder", Directory.Exists(topFolder) + " " + topLibrary.Locations.Length, "False 1");
config.ShowInTopLists = true;
Check("new files: Emby has to read them", await SyncTop(), false);
Check("the limit counts per top list, series are left out", string.Join(",", new[] { 820001, 820002, 820003, 600200 }.Select(i => File.Exists(StrmOf(i)))), "True,True,False,False");
Check("the folder is added to HSC's library, which is refreshed once",
    string.Join("|", topLibrary.Locations.Select(l => l == topFolder)) + " " + string.Join(",", ProviderManagerProxy.Refreshed), "False|True 9001");
Check("the file plays the video of the state", File.ReadAllText(StrmOf(820001)), PlaceholderVideos.GetPath(dataDir, "None"));
Check("no ids in the nfo file", System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(Path.ChangeExtension(StrmOf(820001), ".nfo")), "imdb|tmdb|tvdb|uniqueid"), false);
await SyncTop();
Check("not asked again right away", ProviderManagerProxy.Refreshed.Count, 1);

var topItems = new List<BaseItem>();
foreach (var id in new[] { 820001, 820002 })
{
    var item = new MediaBrowser.Controller.Entities.Movies.Movie { Path = StrmOf(id), InternalId = id, SortName = "t" };
    item.MarkTaggedItemsLoaded();
    LibraryProxy.ByPath[item.Path] = LibraryProxy.ById[id] = item;
    topItems.Add(item);
}

Check("complete once Emby has the items", await SyncTop(), true);
var topUpdater = new ChannelItemUpdater(library, paths, json, logManager);
topItems.ForEach(i => topUpdater.OnItemChanged(null, new ItemChangeEventArgs(library) { Item = i }));
var first = topItems[0];
Check("the item is a placeholder like in the channel",
    first.ExternalId + " " + first.GetProviderId("OmbiStatus") + " " + first.SortName + " " + TagsOf(first), "ombirequests|movie|820001|top:Top None zzz0001 request-placeholder");
Check("own key, so Emby does not take it for a version of the channel's title", first.PresentationUniqueKey, "ombirequests|movie|820001|top:Top");
Check("poster, background and landscape picture",
    string.Join(",", new[] { ImageType.Primary, ImageType.Backdrop, ImageType.Thumb }.Select(t => first.GetImageInfo(t, 0) != null)), "True,True,True");
Check("no real ids", new[] { "Imdb", "Tmdb", "Tvdb" }.All(k => first.GetProviderId(k) == null), true);
Check("no media source of the channel", first.GetProviderId(PlaceholderVideos.MediaSourcesProviderKey), null);
var topBanner = new StatusBannerEnhancer();
Check("banner on both pictures, not on the background",
    string.Join(",", new[] { ImageType.Primary, ImageType.Thumb, ImageType.Backdrop }.Select(t => topBanner.Supports(first, t))), "True,True,False");
Check("the heart requests the title", ChannelItemIds.TryGetTarget(first.ExternalId, out var topTarget) + " " + topTarget.MediaType + " " + topTarget.TmdbId, "True movie 820001");
LibraryProxy.Updates.Clear();
await SyncTop();
Check("nothing new: nothing written", LibraryProxy.Updates.Count, 0);

LibraryProxy.ByExternalId.AddRange(topItems);
topUpdater.ApplyRequestChange(new RequestChangedEventArgs("movie", 820001, new MediaItemDto { Status = "Requested" }));
Check("after a request the banner changes right away", first.GetProviderId("OmbiStatus") + " " + topItems[1].GetProviderId("OmbiStatus"), "Requested None");
typeof(HomeLists).GetMethod("OnRequestChanged", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
    .Invoke(homeLists, new object[] { null, new RequestChangedEventArgs("movie", 820001, new MediaItemDto { Status = "Requested" }) });
await SyncTop();
Check("the state stays, the video follows", first.GetProviderId("OmbiStatus") + " " + File.ReadAllText(StrmOf(820001)), "Requested " + PlaceholderVideos.GetPath(dataDir, "Requested"));

typeof(HomeLists).GetMethod("OnRequestChanged", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
    .Invoke(homeLists, new object[] { null, new RequestChangedEventArgs("movie", 820001, new MediaItemDto { Status = "Available" }) });
LibraryProxy.Deleted.Clear();
Check("available: the next title moves up", await SyncTop() + " " + File.Exists(StrmOf(820001)) + " " + File.Exists(StrmOf(820003)), "False False True");
Check("available: the placeholder is gone", string.Join(",", LibraryProxy.Deleted), "820001");

// A series list: Emby needs a season folder, which it must ignore.
hscSettings.TopLists[0].ContentType = "Shows";
await SyncTop();
var seriesFolder = Path.Combine(topFolder, HomeTopLists.BaseName(600200));
Check("series list: a folder with an ignored season, no movies",
    Directory.Exists(Path.Combine(seriesFolder, "Season 01")) + " " + File.ReadAllText(Path.Combine(seriesFolder, ".embyignore")).Trim() + " " + Directory.GetFiles(topFolder).Length, "True Season 01 0");

Directory.CreateDirectory(hscCopies);
File.WriteAllText(Path.Combine(hscCopies, "01.strm"), "x");
config.ShowInTopLists = false;
await SyncTop();
Check("switched off: our folder is gone, HSC's stays",
    string.Join(",", topLibrary.Locations.Select(l => l == hscCopies)) + " " + Directory.Exists(topFolder) + " " + File.Exists(Path.Combine(hscCopies, "01.strm")), "True False True");

// Without a TMDb id: searched by name, only the same IMDb id counts.
ombiServer.ShowImdbId = "tt0500045";
WriteSources(new HscStoredTitle { Name = "Show 500045", Imdb = "tt0500045", Type = "show" }, new HscStoredTitle { Name = "Show 7", Imdb = "tt7", Type = "show" });
await homeLists.UpdateAsync(CancellationToken.None);
Check("a title with only an IMDb id is found by name and id, another one is not", (await Missing("tv")).Split(',').Length + " " + homeLists.Waiting, "1 0");
homeLists.Source = () => null;
await homeLists.UpdateAsync(CancellationToken.None);
Check("HSC removed: the lists are empty", await Missing("movie") + await Missing("tv"), string.Empty);
typeof(HomeTopLists).GetProperty("Current").SetValue(null, null);

// ---------------------------------------------------------------------------------------------
Directory.Delete(dataDir, true);
Console.WriteLine();
Console.WriteLine(fails == 0 ? "ALL PASSED" : fails + " FAILED");
return fails;
