using JacRed.Infrastructure.Trackers;
using JacRed.Models.Api;
using MonoTorrent;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace JacRed.Infrastructure.Indexers
{
    public static class IndexerResultMerger
    {
        public static List<Result> MergeAndSort(params IEnumerable<Result>[] batches)
        {
            var map = new Dictionary<string, Result>(StringComparer.OrdinalIgnoreCase);
            // Whether map[key].Seeders came from a tracker with reliable counts.
            var reliableSeeders = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

            foreach (var batch in batches)
            {
                if (batch == null) continue;
                foreach (var item in batch)
                {
                    if (item == null) continue;
                    string key = InfoHashKey(item);
                    if (string.IsNullOrEmpty(key))
                    {
                        key = "md5:" + Md5(item.Title + "|" + item.MagnetUri);
                    }

                    if (!map.TryGetValue(key, out var existing))
                    {
                        // Inputs may be shared with other requests (FileDB cache records,
                        // IMemoryCache result lists): merge into a copy, never into the input.
                        map[key] = item.Clone();
                        reliableSeeders[key] = UnreliableSeeders.AnyReliable(item.Tracker);
                        continue;
                    }

                    if (IsLaterCopy(item, existing))
                        TakeRecord(existing, item);

                    // The latest date of the copies, as in the card merge (JackettResultBuilder keeps the latest createTime).
                    if (item.PublishDate > existing.PublishDate)
                        existing.PublishDate = item.PublishDate;

                    bool itemReliable = UnreliableSeeders.AnyReliable(item.Tracker);
                    if (itemReliable && !reliableSeeders[key])
                    {
                        existing.Seeders = item.Seeders;
                        existing.Peers = item.Peers;
                        reliableSeeders[key] = true;
                    }
                    else if (itemReliable == reliableSeeders[key] && item.Seeders > existing.Seeders)
                    {
                        existing.Seeders = item.Seeders;
                        existing.Peers = Math.Max(existing.Peers, item.Peers);
                    }

                    if (item.info?.voices != null)
                    {
                        existing.info ??= new TorrentInfo();
                        existing.info.voices ??= new HashSet<string>();
                        foreach (var v in item.info.voices) existing.info.voices.Add(v);
                    }

                    if (existing.ffprobe == null && item.ffprobe != null)
                        existing.ffprobe = item.ffprobe;

                    existing.subs ??= item.subs;

                    if ((existing.languages == null || existing.languages.Count == 0) && item.languages != null && item.languages.Count > 0)
                        existing.languages = item.languages;

                    if (existing.info == null && item.info != null)
                        existing.info = item.info.Clone();
                }
            }

            return map.Values.OrderByDescending(r => r.Seeders).ThenByDescending(r => r.Peers).ToList();
        }

        /// <summary>
        /// Whether a copy updated at <paramref name="time"/> is later than one updated at <paramref name="than"/>.
        /// Copies written by one sync pass get times a few microseconds apart, in the order of writing: those count as equal.
        /// </summary>
        internal static bool IsLaterUpdate(DateTime time, DateTime than) => time - than > TimeSpan.FromSeconds(1);

        /// <summary>
        /// A later record of the same topic: a renamed topic stays in its old bucket (and under an old domain or slug)
        /// with the old title. Other copies keep the first one's record.
        /// </summary>
        static bool IsLaterCopy(Result item, Result existing) =>
            IsLaterUpdate(item.UpdateTime, existing.UpdateTime)
            && IsSameTopic(item.Tracker, item.Details, existing.Tracker, existing.Details);

        static readonly Regex ViewTopicId = new(@"viewtopic\.php\?(?:[^#]*&)?t=(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // `/details.php` only: `userdetails.php?id=` is a profile.
        static readonly Regex DetailsId = new(@"/details\.php\?(?:[^#]*&)?id=(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex TorrentPathId = new(@"/torrent/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // A DLE post: `/section/57542-slug.html`.
        static readonly Regex PostId = new(@"/(\d+)-[^/?#]*\.html", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Trackers whose url carries the topic id, by the url forms their parsers write. On other trackers one torrent
        /// can legitimately sit on several pages (the episodes of a lostfilm season pack share a hash).
        /// </summary>
        static readonly Dictionary<string, Regex> TopicIdInUrl = new(StringComparer.OrdinalIgnoreCase)
        {
            ["rutracker"] = ViewTopicId,
            ["nnmclub"] = ViewTopicId,
            ["mazepa"] = ViewTopicId,
            ["korsars"] = ViewTopicId,
            ["anibelka"] = ViewTopicId,
            ["kinozal"] = DetailsId,
            ["bitru"] = DetailsId,
            ["baibako"] = DetailsId,
            ["rudub"] = DetailsId,
            ["rutor"] = TorrentPathId,
            ["megapeer"] = TorrentPathId,
            ["torrentby"] = new(@"^https?://[^/]+/(\d+)/", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["toloka"] = new(@"^https?://[^/]+/t(\d+)(?:$|[/?#])", RegexOptions.IgnoreCase | RegexOptions.Compiled),
            ["ultradox"] = PostId,
            ["selezen"] = PostId,
        };

        /// <summary>
        /// Whether two records are copies of one topic: the same tracker and the same topic id in the url
        /// (under another domain, or with another slug). Unknown on trackers without a topic id in the url.
        /// </summary>
        internal static bool IsSameTopic(string tracker, string url, string otherTracker, string otherUrl) =>
            string.Equals(tracker, otherTracker, StringComparison.OrdinalIgnoreCase)
            && TopicId(tracker, url) is string id
            && id == TopicId(otherTracker, otherUrl);

        // Longer urls are not read: the `(?:[^#]*&)?` of the topic id patterns backtracks quadratically on a url
        // stuffed with `&`, and real topic urls are far shorter.
        internal const int MaxTopicUrlLength = 2048;

        /// <summary>The topic id in the url, or null on a tracker without one or on a url over <see cref="MaxTopicUrlLength"/>.</summary>
        internal static string TopicId(string tracker, string url)
        {
            if (string.IsNullOrEmpty(tracker) || string.IsNullOrEmpty(url) || url.Length > MaxTopicUrlLength
                || !TopicIdInUrl.TryGetValue(tracker, out var re))
                return null;
            var m = re.Match(url);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>The record fields of <paramref name="from"/>; seeders, voices, tracks and the date stay merged over all copies.</summary>
        static void TakeRecord(Result into, Result from)
        {
            into.Details = from.Details;
            into.Title = from.Title;
            into.Size = from.Size;
            into.UpdateTime = from.UpdateTime;
            into.Category = from.Category;
            into.CategoryDesc = from.CategoryDesc;
            if (from.info == null) return;

            var voices = into.info?.voices;
            into.info = from.info.Clone();
            if (voices == null) return;
            into.info.voices ??= new HashSet<string>();
            into.info.voices.UnionWith(voices);
        }

        static string InfoHashKey(Result item)
        {
            try
            {
                var magnet = item.MagnetUri;
                if (string.IsNullOrWhiteSpace(magnet)) return null;
                return MagnetLink.Parse(magnet).InfoHashes.V1OrV2.ToHex();
            }
            catch
            {
                return null;
            }
        }

        static string Md5(string input)
        {
            using var md5 = MD5.Create();
            var hash = md5.ComputeHash(Encoding.UTF8.GetBytes(input ?? ""));
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }
    }
}
