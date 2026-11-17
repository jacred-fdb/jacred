using JacRed.Application.Index;
using JacRed.Application.Search;
using JacRed.Infrastructure.External;
using JacRed.Infrastructure.Persistence;
using JacRed.Infrastructure.Tracks;
using JacRed.Infrastructure.Utils;
using JacRed.Models.Api;
using JacRed.Models.AppConf;
using JacRed.Models.Details;
using JacRed.Models.Tracks;
using Microsoft.Extensions.Caching.Memory;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace JacRed.Infrastructure.Indexers
{
    public static class IndexerSearchEngine
    {
        public static async Task<List<Result>> SearchCombinedAsync(IndexerSearchRequest req, IMemoryCache cache, IJackettSearchService jackettSearch)
        {
            // Belt-and-suspenders: NUM query-only → card fields (also applied in JackettSearchService).
            NumQueryParser.ApplyToRequest(req);

            var settings = IndexerSearchOptions.Resolve();
            string query = IndexerRequestParams.NormalizeQuery(req.Query);

            string titleRu = req.Title;
            string titleEn = req.TitleOriginal;
            if (string.IsNullOrWhiteSpace(titleRu) && string.IsNullOrWhiteSpace(titleEn))
            {
                var split = IndexerRequestParams.SplitBilingualQuery(query);
                titleRu = split.ru;
                titleEn = split.en;
            }

            bool imdbMode = !req.CardMode && IndexerRequestParams.IsImdbOrKpQuery(query);
            var batches = new List<IEnumerable<Result>>();

            if (imdbMode)
            {
                var resolved = await AllohaTitleResolver.ResolveAsync(query, null, cache);
                int franchiseYear = resolved.IsSeries ? 0 : resolved.Year;
                var found = new List<List<Result>> { await V1SearchAsync(resolved.Search, resolved.AltName, exact: true, settings.v1Sort, req.Trackers, req.Season, cache, req.RqNum, franchiseYear, resolved.Year, resolved.AlternativeName) };
                if (!string.IsNullOrWhiteSpace(resolved.AlternativeName))
                    found.Add(await V1SearchAsync(resolved.AlternativeName, resolved.AltName, exact: true, settings.v1Sort, req.Trackers, req.Season, cache, req.RqNum, franchiseYear, resolved.Year, resolved.Search));

                // The year by torrent, over the copies of both names: a copy of unknown year must not keep a torrent its other
                // copies date otherwise (a remake), and a copy dated by a remaster must not drop one the others date right.
                List<Result> otherYearCopies = null;
                var infoHashKey = IndexerResultMerger.InfoHashKeys();
                var byTorrent = req.Year <= 0 && resolved.Year > 0 && AppInit.conf.alloha?.filterByYear == true
                    ? IndexerResultFilters.FilterTorrentsByYear(found, resolved.Year, movieLike: !resolved.IsSeries, out otherYearCopies, infoHashKey)
                    : found.ToArray();
                // The type of each record before the merge: the merge keeps the first record's info, and one torrent may also
                // sit under another name and type ("Магическая битва 2" typed as a cartoon on another tracker).
                bool byType = (req.Categories == null || req.Categories.Count == 0) && !string.IsNullOrWhiteSpace(resolved.Type);
                foreach (var items in byTorrent)
                    batches.Add(byType ? IndexerResultFilters.FilterByType(items, resolved.Type) : items);
                // The copies dated otherwise of a kept torrent come last: their seeders and voices count, its info is not theirs.
                return IndexerResultMerger.MergeAndSort(batches.ToArray(), otherYearCopies, infoHashKey);
            }

            var category = BuildCategoryDict(req.Categories);
            int isSerial = ResolveIsSerial(req);

            if (req.CardMode)
            {
                // Episodes in brackets alone ("Холод (1-10 из 10)") do not fill the card: the search without the year
                // still runs, and it finds the other seasons and spellings.
                batches.Add(jackettSearch.SearchResults(req.ApiKey, query, titleRu, titleEn, req.Year, category, isSerial, req.RqNum, cache, out bool nameFound));
                if (!nameFound)
                {
                    foreach (var variant in BuildQueryVariants(query, titleRu, titleEn, settings))
                        batches.Add(jackettSearch.SearchResults(req.ApiKey, variant, null, null, 0, null, isSerial, req.RqNum, cache, out _));
                }
                // A pass of its own: "Звёздные войны: Империя наносит ответный удар" (1980) must not stand
                // in for the search without the year, which finds "Эпизод 5 - Империя наносит ответный удар".
                batches.Add(jackettSearch.SearchResults(req.ApiKey, query, titleRu, titleEn, req.Year, category, isSerial, req.RqNum, cache, out _, franchise: true));
            }
            else
            {
                foreach (var variant in BuildQueryVariants(query, titleRu, titleEn, settings))
                    batches.Add(jackettSearch.SearchResults(req.ApiKey, variant, null, null, 0, null, isSerial, req.RqNum, cache, out _));
            }

            foreach (var pair in V1Pairs(query, titleRu, titleEn, settings, req.CardMode))
                batches.Add(await V1SearchAsync(pair.search, pair.altname, exact: false, settings.v1Sort, req.Trackers, req.Season, cache, req.RqNum));

            return IndexerResultMerger.MergeAndSort(batches.ToArray());
        }

        static Dictionary<string, string> BuildCategoryDict(List<int> categories)
        {
            if (categories == null || categories.Count == 0) return null;
            var dict = new Dictionary<string, string>();
            for (int i = 0; i < categories.Count; i++)
                dict[$"Category[{i}]"] = categories[i].ToString();
            return dict;
        }

        static int ResolveIsSerial(IndexerSearchRequest req)
        {
            if (req.IsSerial >= 0) return req.IsSerial;
            return req.IsSerial;
        }

        internal static List<string> BuildQueryVariants(string query, string titleRu, string titleEn, SearchSettings settings)
        {
            var variants = new List<string>();
            bool skipCombined = !string.IsNullOrWhiteSpace(query) && query.Contains(" / ") && (!string.IsNullOrWhiteSpace(titleRu) || !string.IsNullOrWhiteSpace(titleEn));

            if (!string.IsNullOrWhiteSpace(query) && !skipCombined)
            {
                string strippedSeason = settings.stripSeasonEpisode
                    ? IndexerRequestParams.StripSeasonEpisode(query)
                    : null;

                if (settings.stripTrailingYear)
                {
                    var strippedYear = IndexerRequestParams.StripTrailingYear(query);
                    if (!string.IsNullOrWhiteSpace(strippedYear)) variants.Add(strippedYear);
                }

                if (!string.IsNullOrWhiteSpace(strippedSeason))
                    variants.Add(strippedSeason);

                if (settings.stripTrailingYear && !string.IsNullOrWhiteSpace(strippedSeason))
                {
                    var strippedYearFromSeason = IndexerRequestParams.StripTrailingYear(strippedSeason);
                    if (!string.IsNullOrWhiteSpace(strippedYearFromSeason))
                        variants.Add(strippedYearFromSeason);
                }

                if (!variants.Contains(query)) variants.Add(query);
            }

            foreach (var term in new[] { titleRu, titleEn })
            {
                // "Ru 2019 S01" parses into title "Ru 2019" + original "S01": a bare season
                // token as a fuzzy query matches the first season of every other show.
                if (!string.IsNullOrWhiteSpace(term) && !variants.Contains(term)
                    && !IndexerRequestParams.IsSeasonEpisodeOnly(term))
                    variants.Add(term);
            }

            if (variants.Count == 0 && !string.IsNullOrWhiteSpace(query))
                variants.Add(query);

            return variants;
        }

        static List<(string search, string altname)> V1Pairs(string query, string titleRu, string titleEn, SearchSettings settings, bool cardMode)
        {
            var mode = (settings.mergeV1 ?? "auto").ToLowerInvariant();
            if (mode == "false" || mode == "0") return new List<(string, string)>();

            // auto: v1 fuzzy только для fuzzy mode, не для card (Lampa card search)
            if (cardMode && mode == "auto")
                return new List<(string, string)>();

            if (mode == "true" || mode == "1")
                return V1SearchPairs(query, titleRu, titleEn, settings, null);

            return V1SearchPairs(query, titleRu, titleEn, settings, Math.Max(1, settings.maxV1Pairs));
        }

        internal static List<(string search, string altname)> V1SearchPairs(string query, string titleRu, string titleEn, SearchSettings settings, int? maxPairs)
        {
            // Same as BuildQueryVariants: a bare season token ("S01") as search or altname
            // matches the first season of every other show.
            if (IndexerRequestParams.IsSeasonEpisodeOnly(titleRu)) titleRu = null;
            if (IndexerRequestParams.IsSeasonEpisodeOnly(titleEn)) titleEn = null;

            var pairs = new List<(string, string)>();
            var seen = new HashSet<string>();

            void add(string search, string altname = null)
            {
                if (string.IsNullOrWhiteSpace(search)) return;
                string key = search + "\0" + (altname ?? "");
                if (!seen.Add(key)) return;
                pairs.Add((search, altname));
            }

            if (!string.IsNullOrWhiteSpace(titleRu) && !string.IsNullOrWhiteSpace(titleEn))
            {
                add(titleEn, titleRu);
                add(titleRu, titleEn);
            }
            else if (!string.IsNullOrWhiteSpace(titleRu))
                add(titleRu, titleEn);
            else if (!string.IsNullOrWhiteSpace(titleEn))
                add(titleEn, titleRu);

            foreach (var term in BuildQueryVariants(query, titleRu, titleEn, settings))
            {
                add(term);
                if (!string.IsNullOrWhiteSpace(titleRu) && !term.Contains(titleRu)) add(term, titleRu);
                if (!string.IsNullOrWhiteSpace(titleEn) && !term.Contains(titleEn)) add(term, titleEn);
            }

            if (maxPairs.HasValue && maxPairs.Value > 0 && pairs.Count > maxPairs.Value)
                return pairs.Take(maxPairs.Value).ToList();
            return pairs;
        }

        static async Task<List<Result>> V1SearchAsync(string search, string altname, bool exact, string sort, List<string> trackers, int? season, IMemoryCache cache, bool rqnum, int franchiseYear = 0, int titleYear = 0, string otherName = null)
        {
            if (string.IsNullOrWhiteSpace(search)) return new List<Result>();

            (search, altname) = await ResolveImdbSearchAsync(search, altname, cache);

            var torrents = new Dictionary<string, TorrentDetails>();
            void add(TorrentDetails t)
            {
                if (AppInit.conf.synctrackers != null && !AppInit.conf.synctrackers.Contains(t.trackerName)) return;
                if (AppInit.conf.disable_trackers != null && AppInit.conf.disable_trackers.Contains(t.trackerName)) return;
                if (!MatchesTrackerFilter(t.trackerName, trackers)) return;
                if (!torrents.TryGetValue(t.url, out var val) || t.updateTime > val.updateTime)
                    torrents[t.url] = t;
            }

            string sn = StringConvert.SearchName(search);
            string altSn = StringConvert.SearchName(altname);

            if (string.IsNullOrEmpty(sn) && string.IsNullOrEmpty(altSn))
                return new List<Result>();

            if (exact)
            {
                var keys = FastDbIndex.Default.ExactKeys(sn, altSn);
                // kinozal names a film of a series "Джеймс Бонд 007: Голдфингер / James Bond 007: Goldfinger".
                // Alloha gives the original name as search and the Russian one as altname.
                // Only a film of the film year: "Механик: Воскрешение" (2016) is not "Воскрешение" (2015).
                // FilterByType is skipped when the client sends categories, so the type is checked here.
                bool franchise = franchiseYear > 0;
                if (franchise)
                    keys.UnionWith(FastDbIndex.Default.FranchiseKeys(altSn, sn, FastDbIndex.MaxFranchiseKeys));
                // "Холод (1-10 из 10)", and for a season "Монолог фармацевта 2 / Kusuriya no Hitorigoto 2nd Season".
                int formSeason = season ?? 0;
                // A spin-off seen from the title's other name searched apart drops its buckets here too.
                keys.UnionWith(FastDbIndex.Default.TitleFormKeys(sn, altSn, formSeason, titleYear, StringConvert.SearchName(otherName)));

                foreach (string key in keys)
                {
                    foreach (var t in FileDB.OpenRead(key, true).Values)
                    {
                        if (t.types == null) continue;
                        string n = t._sn ?? StringConvert.SearchName(t.name);
                        string o = t._so ?? StringConvert.SearchName(t.originalname);
                        if (n == sn || o == sn || (altSn != null && (n == altSn || o == altSn))
                            || (franchise && t.relased == franchiseYear && IsFilm(t.types)
                                && FastDbIndex.IsFranchiseMatch(t.name, t.originalname, altSn, sn))
                            || ((!franchise || IsFilm(t.types)) && ReleaseTitleForms.Matches(t, sn, altSn, formSeason)))
                            add(t);
                    }
                }
            }
            else
            {
                var mdb = FileDB.masterDb.Where(i => (sn != null && i.Key.Contains(sn)) || (altSn != null && i.Key.Contains(altSn)));
                if (!AppInit.conf.evercache.enable || AppInit.conf.evercache.validHour > 0)
                    mdb = mdb.Take(AppInit.conf.maxreadfile);
                foreach (var val in mdb)
                {
                    foreach (var t in FileDB.OpenRead(val.Key, true).Values)
                    {
                        if (t.types != null) add(t);
                    }
                }
            }

            IEnumerable<TorrentDetails> query = torrents.Values;
            switch (sort ?? "sid")
            {
                case "pir": query = query.OrderByDescending(i => i.pir); break;
                case "size": query = query.OrderByDescending(i => i.size); break;
                default: query = query.OrderByDescending(i => i.sid); break;
            }

            if (season.HasValue && season.Value > 0)
                // No stored seasons: match the season in the title.
                query = query.Where(i => i.seasons != null && i.seasons.Count > 0
                    ? i.seasons.Contains(season.Value)
                    : SeasonEpisodeFilter.TitleHasSeason(i.title, season.Value));

            return query.Take(2000).Select(i => MapV1(i, rqnum)).ToList();
        }

        static bool IsFilm(string[] types) =>
            types.Contains("movie") || types.Contains("multfilm") || types.Contains("documovie") || types.Contains("anime");

        static bool MatchesTrackerFilter(string trackerName, List<string> trackers) =>
            TrackerNameMatching.Matches(trackerName, trackers);

        static async Task<(string search, string altname)> ResolveImdbSearchAsync(string search, string altname, IMemoryCache cache)
        {
            var resolved = await AllohaTitleResolver.ResolveAsync(search, altname, cache);
            return (resolved.Search, resolved.AltName);
        }

        // Null, not empty: the Torznab formatter then falls back to an ffprobe merged in from another batch.
        static List<string> Subtitles(List<ffStream> ffprobe)
        {
            var subs = TorznabLanguages.Subtitles(ffprobe);
            return subs.Count > 0 ? subs : null;
        }

        internal static Result MapV1(TorrentDetails i, bool rqnum)
        {
            var cats = new HashSet<int>();
            string catDesc = null;
            if (i.types != null)
            {
                foreach (var type in i.types)
                {
                    switch (type)
                    {
                        case "movie": cats.Add(2000); catDesc = "Movies"; break;
                        case "serial": cats.Add(5000); catDesc = "TV"; break;
                        case "anime": cats.Add(5070); catDesc = "TV/Anime"; break;
                    }
                }
            }

            return new Result
            {
                Tracker = i.trackerName,
                Details = i.url != null && i.url.StartsWith("http") ? i.url : null,
                Title = i.title,
                Size = i.size,
                PublishDate = i.createTime,
                Category = cats,
                CategoryDesc = catDesc,
                Seeders = i.sid,
                Peers = i.pir,
                MagnetUri = i.magnet,
                ffprobe = rqnum || !AppInit.conf.tracks ? null : i.ffprobe,
                // Stored languages come from metadata only; add the audio tracks, as JackettResultBuilder does.
                languages = TracksDB.Languages(i, i.ffprobe),
                // Torznab subs need the stored tracks even when ffprobe is not returned.
                subs = !rqnum && !AppInit.conf.tracks ? Subtitles(i.ffprobe) : null,
                info = rqnum ? null : new TorrentInfo
                {
                    name = i.name,
                    originalname = i.originalname,
                    relased = i.relased,
                    sizeName = i.sizeName,
                    voices = i.voices,
                    seasons = i.seasons,
                    types = i.types
                }
            };
        }
    }
}
