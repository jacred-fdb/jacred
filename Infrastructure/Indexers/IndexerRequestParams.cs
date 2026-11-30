using JacRed.Infrastructure.External;
using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace JacRed.Infrastructure.Indexers
{
    public static class IndexerRequestParams
    {
        public static string StripWrappingQuotes(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var s = value.Trim();
            if ((s.StartsWith("\"") && s.EndsWith("\"")) || (s.StartsWith("'") && s.EndsWith("'")))
                s = s.Substring(1, s.Length - 2).Trim();
            return string.IsNullOrEmpty(s) ? null : s;
        }

        public static string NormalizeImdbId(string value)
        {
            var s = StripWrappingQuotes(value);
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            if (AllohaTitleResolver.TryNormalizeId(s, out string canonical, out _))
                return canonical;
            if (s.StartsWith("kp", StringComparison.OrdinalIgnoreCase)) return s.ToLowerInvariant();
            if (s.StartsWith("tt", StringComparison.OrdinalIgnoreCase)) return s.ToLowerInvariant();
            if (Regex.IsMatch(s, @"^\d{7,10}$")) return "tt" + s;
            return s;
        }

        /// <summary>True for <c>tt…</c> / <c>kp…</c> / <c>tmdb…</c> / themoviedb.org URLs.</summary>
        public static bool IsImdbOrKpQuery(string query)
        {
            return AllohaTitleResolver.IsResolvableId(query);
        }

        public static string NormalizeQuery(string query)
        {
            var q = StripWrappingQuotes(query);
            if (string.IsNullOrWhiteSpace(q)) return null;
            q = q.Trim();
            if (AllohaTitleResolver.TryNormalizeId(q, out string canonical, out _))
                return canonical;
            if (Regex.IsMatch(q, @"^\d{7,10}$")) return "tt" + q;
            return q;
        }

        public static string NormalizeTmdbId(string value)
        {
            var s = StripWrappingQuotes(value);
            if (string.IsNullOrWhiteSpace(s)) return null;
            s = s.Trim();
            if (AllohaTitleResolver.TryNormalizeId(s, out string canonical, out _)
                && canonical.StartsWith("tmdb", StringComparison.OrdinalIgnoreCase))
                return canonical;
            if (Regex.IsMatch(s, @"^\d+$"))
                return "tmdb" + s;
            return null;
        }

        public static string ImDbIdFromQuery(IQueryCollection query)
        {
            foreach (var key in new[] { "imdbid", "imdb_id", "imdbId" })
            {
                if (query.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v))
                    return NormalizeImdbId(v.ToString());
            }
            return null;
        }

        public static string ResolveSearchQuery(IQueryCollection query)
        {
            if (query.TryGetValue("q", out var q) && !string.IsNullOrWhiteSpace(q))
                return NormalizeQuery(q.ToString());
            if (query.TryGetValue("Query", out var Q) && !string.IsNullOrWhiteSpace(Q))
                return NormalizeQuery(Q.ToString());
            if (query.TryGetValue("query", out var q2) && !string.IsNullOrWhiteSpace(q2))
                return NormalizeQuery(q2.ToString());
            return ImDbIdFromQuery(query);
        }

        public static bool TvdbIdOnly(IQueryCollection query, string resolvedQuery)
        {
            if (!string.IsNullOrWhiteSpace(resolvedQuery)) return false;
            foreach (var key in new[] { "tvdbid", "rid" })
            {
                if (query.ContainsKey(key) && !string.IsNullOrWhiteSpace(query[key]))
                    return true;
            }
            return false;
        }

        public static List<int> CategoriesFromQuery(IQueryCollection query)
        {
            var cats = new List<int>();
            foreach (var key in query.Keys.Where(k =>
                k.StartsWith("Category[", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("Category[]", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("cat", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("Category", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("categories", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var val in query[key])
                {
                    foreach (var part in (val ?? "").Split(','))
                    {
                        if (int.TryParse(part.Trim(), out int n) && n > 0)
                            cats.Add(n);
                    }
                }
            }
            return cats.Distinct().ToList();
        }

        /// <summary>
        /// Prowlarr Search Feed indexerIds: omit = all; -2 = torrents; -1 = usenet; positive = indexer id.
        /// JacRed exposes a single aggregate torrent indexer with id=1.
        /// </summary>
        public static bool ProwlarrIndexerIdsIncludeJacRed(IQueryCollection query)
        {
            if (!query.ContainsKey("indexerIds") && !query.ContainsKey("indexerids"))
                return true;

            var ids = new List<int>();
            foreach (var key in query.Keys.Where(k => k.Equals("indexerIds", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var val in query[key])
                {
                    foreach (var part in (val ?? "").Split(','))
                    {
                        if (int.TryParse(part.Trim(), out int n))
                            ids.Add(n);
                    }
                }
            }

            if (ids.Count == 0)
                return true;

            // Usenet-only selection → JacRed has nothing
            if (ids.All(id => id == -1))
                return false;

            return ids.Any(id => id == -2 || id == 1);
        }

        /// <summary>Jackett-style tracker filter: Tracker[], Tracker, tracker.</summary>
        public static List<string> TrackersFromQuery(IQueryCollection query)
        {
            var trackers = new List<string>();
            foreach (var key in query.Keys.Where(k =>
                k.StartsWith("Tracker[", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("Tracker[]", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("Tracker", StringComparison.OrdinalIgnoreCase) ||
                k.Equals("tracker", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (var val in query[key])
                {
                    foreach (var part in (val ?? "").Split(','))
                    {
                        var trimmed = part.Trim();
                        if (!string.IsNullOrEmpty(trimmed))
                            trackers.Add(trimmed);
                    }
                }
            }

            return trackers
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static int? SeasonFromQuery(IQueryCollection query)
        {
            if (!query.TryGetValue("season", out var v) || !int.TryParse(v, out int n) || n <= 0) return null;
            return n;
        }

        public static int? EpisodeFromQuery(IQueryCollection query)
        {
            if (query.TryGetValue("ep", out var ep) && int.TryParse(ep, out int n) && n > 0) return n;
            if (query.TryGetValue("episode", out var episode) && int.TryParse(episode, out n) && n > 0) return n;
            return null;
        }

        public static (int? limit, int offset) LimitOffsetFromQuery(IQueryCollection query)
        {
            int offset = 0;
            if (query.TryGetValue("offset", out var off) && int.TryParse(off, out int o) && o > 0)
                offset = o;

            if (!query.TryGetValue("limit", out var lim) || !int.TryParse(lim, out int l) || l <= 0)
                return (null, offset);

            return (l, offset);
        }

        public static int YearFromQuery(IQueryCollection query)
        {
            if (query.TryGetValue("year", out var y) && int.TryParse(y, out int year) && year > 0)
                return year;
            return 0;
        }

        /// <summary>
        /// Maps Torznab/Prowlarr search type to JacRed <c>is_serial</c> (Jackett/Lampa convention):
        /// 1 = movie, 2 = serial. Returns -1 when type does not imply media kind.
        /// </summary>
        public static int IsSerialFromTorznabAction(string t)
        {
            if (t == "moviesearch" || t == "movie") return 1;
            if (t == "tvsearch" || t == "tv") return 2;
            return -1;
        }

        /// <summary>
        /// Infer <c>is_serial</c> from Newznab categories when type alone is ambiguous
        /// (Lampa Prowlarr sends <c>type=search</c> + <c>categories=2000|5000</c> for card search).
        /// </summary>
        public static int IsSerialFromCategories(List<int> categories)
        {
            if (categories == null || categories.Count == 0)
                return -1;

            bool hasTv = categories.Any(c => c >= 5000 && c < 6000);
            bool hasMovie = categories.Any(c => c >= 2000 && c < 3000);

            // Lampa anime cards send 2000/5000 + 5070 together — keep broad movie/serial filter.
            if (hasTv && hasMovie)
                return -1;

            if (hasTv)
            {
                if (categories.Any(c => c == 5020))
                    return 3;
                if (categories.Any(c => c == 5080))
                    return 4;
                if (categories.All(c => c == 5070))
                    return 5;
                return 2;
            }

            if (hasMovie)
            {
                if (categories.Any(c => c == 2010))
                    return 3;
                return 1;
            }

            return -1;
        }

        public static bool IsCardMetadataSearch(string title, string titleOriginal, int? isSerial, List<int> categories, string genres)
        {
            if (!string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(titleOriginal)) return true;
            if (isSerial.HasValue && isSerial.Value >= 0) return true;
            if (categories != null && categories.Count > 0) return true;
            if (!string.IsNullOrWhiteSpace(genres)) return true;
            return false;
        }

        public static (string ru, string en) SplitBilingualQuery(string query)
        {
            if (string.IsNullOrWhiteSpace(query) || !query.Contains(" / ")) return (null, null);
            var parts = query.Split(new[] { " / " }, 2, StringSplitOptions.None);
            var left = parts[0].Trim();
            var right = parts.Length > 1 ? parts[1].Trim() : "";
            if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right)) return (null, null);
            bool leftCyr = Regex.IsMatch(left, @"[а-яА-ЯёЁ]");
            bool rightLat = Regex.IsMatch(right, @"[a-zA-Z]");
            if (leftCyr && rightLat) return (left, right);
            if (Regex.IsMatch(left, @"[a-zA-Z]") && Regex.IsMatch(right, @"[а-яА-ЯёЁ]")) return (right, left);
            return (left, right);
        }

        public static string StripTrailingYear(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            var m = Regex.Match(query.Trim(), @"^(.+?)\s+(19|20)\d{2}$");
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        static readonly Regex SeasonEpisodeTokenRe = new Regex(
            @"\b(S\d{1,2}E\d{1,4}|S\d{1,2}E?\d{0,2}|E\d{1,4}|\d{1,2}x\d{1,4})\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static readonly Regex RussianSeasonSuffixRe = new Regex(
            @"\s*\d{1,2}(-\d{1,2})?\s*сезон\s*.*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static readonly Regex SeasonWordSuffixRe = new Regex(
            @"\b(Сезон|Season)\s*\d{1,2}(?!\d).*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // A trailing S02 or S02E05; not S2000 or "S01 Title". Narrower than SeasonEpisodeTokenRe on purpose:
        // stripping may be loose, a season hint must be unambiguous.
        static readonly Regex TrailingSeasonRe = new Regex(
            @"(?<![\p{L}0-9])S(?<season>[0-9]{1,2})(?:E[0-9]{1,4})?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Season named by a trailing <c>S02</c> / <c>S02E05</c> in a text query, for clients that send it only inside
        /// <c>q=</c> (AIOStreams forced query search). Null when the query has no such token.
        /// </summary>
        public static int? SeasonFromText(string query)
        {
            if (string.IsNullOrWhiteSpace(query) || IsImdbOrKpQuery(query)) return null;

            var m = TrailingSeasonRe.Match(query.Trim());
            if (!m.Success) return null;

            int season = int.Parse(m.Groups["season"].Value);
            return season > 0 ? season : null;
        }

        /// <summary>
        /// Strip inline TV season/episode tokens from text search queries (AIOStreams/Sonarr-style <c>q=</c> params).
        /// Returns null when nothing changed.
        /// </summary>
        public static string StripSeasonEpisode(string query)
        {
            if (string.IsNullOrWhiteSpace(query)) return null;
            if (IsImdbOrKpQuery(query)) return null;

            string original = query.Trim();
            string t = SeasonEpisodeTokenRe.Replace(original, "");
            t = RussianSeasonSuffixRe.Replace(t, "");
            t = SeasonWordSuffixRe.Replace(t, "");
            t = Regex.Replace(t, @"\s{2,}", " ").Trim();

            if (string.IsNullOrEmpty(t) || string.Equals(t, original, StringComparison.OrdinalIgnoreCase))
                return null;

            return t;
        }

        // S01, s1, S01E02, E05 and ranges/tails like S01-S03, S01E01-02, "S01." — what
        // NumQueryParser leaves in the original title of "Ru 2019 S01". Not 4x4 or "Season 1": real titles.
        // The alternatives start with different characters (letter, digit, separator), so the
        // match never backtracks: linear in the input, which comes from an anonymous query.
        static readonly Regex SeasonEpisodeOnlyRe = new Regex(
            @"^[SE]\d(?:[SE]\d|\d|[\s.,:;_\-–])*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        const int SeasonEpisodeOnlyMaxLength = 32;

        /// <summary>
        /// True when the text is nothing but S/E season-episode tokens (<c>S01</c>, <c>S01E02</c>, <c>E05</c>, <c>S01-S03</c>).
        /// </summary>
        public static bool IsSeasonEpisodeOnly(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string t = text.Trim();
            return t.Length <= SeasonEpisodeOnlyMaxLength && SeasonEpisodeOnlyRe.IsMatch(t);
        }
    }
}
