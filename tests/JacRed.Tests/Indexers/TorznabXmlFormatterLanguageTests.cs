using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using JacRed.Infrastructure.Indexers;
using JacRed.Models.Api;
using JacRed.Models.Details;
using JacRed.Models.Tracks;
using Xunit;

namespace JacRed.Tests.Indexers;

public class TorznabXmlFormatterLanguageTests
{
    static string Xml(string tracker, string title, params string[] languages) =>
        TorznabXmlFormatter.ItemsXml(new[]
        {
            new Result { Tracker = tracker, Title = title, languages = languages.Length > 0 ? new HashSet<string>(languages) : null }
        }, "5000", false, null);

    static string[] Languages(string xml) =>
        Regex.Matches(xml, "name=\"language\" value=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToArray();

    static string[] Subs(string xml) =>
        Regex.Matches(xml, "name=\"subs\" value=\"([^\"]*)\"").Select(m => m.Groups[1].Value).ToArray();

    static ffStream Track(string type, string language, string title = null) =>
        new ffStream { codec_type = type, tags = language == null && title == null ? null : new ffTags { language = language, title = title } };

    static string XmlWithTracks(params ffStream[] tracks) =>
        TorznabXmlFormatter.ItemsXml(new[]
        {
            new Result { Tracker = "rutracker", Title = "Дюна: Часть вторая / Dune: Part Two (2024)", languages = new HashSet<string> { "rus", "eng" }, ffprobe = tracks.ToList() }
        }, "2000", false, null);

    [Fact]
    public void ItemsXml_UkrainianTrackerOnly_UkrainianFirstWithoutRussian()
    {
        var xml = Xml("mazepa", "Гра Престолів (Сезон 1-8) / Game of Thrones 2xUkr/Eng", "ukr", "eng");

        Assert.Equal(new[] { "Ukrainian", "English" }, Languages(xml));
        Assert.Contains("name=\"lang\" value=\"ru\"", xml);
    }

    [Fact]
    public void ItemsXml_MergedWithRussianTracker_RussianFirst()
    {
        var xml = Xml("rutor, toloka", "Дюна / Dune (2021) | D, P | UKR", "ukr");

        Assert.Equal(new[] { "Russian", "Ukrainian" }, Languages(xml));
    }

    [Fact]
    public void ItemsXml_KnownLanguagesWithoutRussian_KeepRussianGuess()
    {
        Assert.Equal(new[] { "Russian", "Ukrainian" }, Languages(Xml("kinozal", "Интерстеллар / Interstellar (2014) ДБ", "ukr")));
        Assert.Equal(new[] { "Russian", "English" }, Languages(Xml("nnmclub", "Игра престолов / Game of Thrones (2012) LostFilm", "eng")));
    }

    [Fact]
    public void ItemsXml_LanguageCodes_NormalisedDeduplicatedJunkDropped()
    {
        var xml = Xml("rutracker", "Амели / Le Fabuleux destin d'Amélie Poulain", " RUS ", "fre", "fra", "en-US", "und", "mul", "zxx", "qaa", "kur");

        Assert.Equal(new[] { "Russian", "English", "French", "kur" }, Languages(xml));
    }

    [Theory]
    [InlineData("Игра престолов", "Russian", "ru")]
    [InlineData("Game of Thrones", "English", "en")]
    public void ItemsXml_NoLanguages_AlphabetGuess(string title, string language, string lang)
    {
        var xml = Xml("rutracker", title);

        Assert.Equal(new[] { language }, Languages(xml));
        Assert.Contains($"name=\"lang\" value=\"{lang}\"", xml);
    }

    [Fact]
    public void MapV1_AddsStoredFfprobeAudioLanguages()
    {
        var torrent = new TorrentDetails
        {
            trackerName = "nnmclub",
            title = "Игра престолов",
            languages = new HashSet<string> { "rus" },
            ffprobe = new List<ffStream>
            {
                new ffStream { codec_type = "audio", tags = new ffTags { language = "eng" } },
                new ffStream { codec_type = "subtitle", tags = new ffTags { language = "fre" } }
            }
        };

        var result = IndexerSearchEngine.MapV1(torrent, rqnum: false);

        Assert.Equal(new[] { "eng", "rus" }, result.languages.OrderBy(l => l));
    }

    [Fact]
    public void ItemsXml_SubtitleTracks_OneSubsPerLanguage()
    {
        var xml = XmlWithTracks(
            Track("subtitle", "rus", "Форсированные"),
            Track("subtitle", "rus", "Полные"),
            Track("subtitle", "eng", "Forced"),
            Track("subtitle", "eng", "SDH"));

        Assert.Equal(new[] { "English", "Russian" }, Subs(xml));
    }

    [Fact]
    public void ItemsXml_SubtitleCodes_NormalisedDeduplicatedJunkDropped()
    {
        var xml = XmlWithTracks(
            Track("subtitle", " RUS "), Track("subtitle", "ru"), Track("subtitle", "fre"), Track("subtitle", "fra"),
            Track("subtitle", "und"), Track("subtitle", "mul"), Track("subtitle", "zxx"), Track("subtitle", "qaa"),
            Track("subtitle", ""), Track("subtitle", null, "Полные"), Track("subtitle", null));

        Assert.Equal(new[] { "French", "Russian" }, Subs(xml));
    }

    [Fact]
    public void ItemsXml_AudioTracks_NotInSubsAndLanguageUnchanged()
    {
        var xml = XmlWithTracks(Track("audio", "ukr"), Track("video", "jpn"), Track("subtitle", "heb"));

        Assert.Equal(new[] { "Hebrew" }, Subs(xml));
        Assert.Equal(new[] { "Russian", "English" }, Languages(xml));
    }

    [Fact]
    public void ItemsXml_NoFfprobeOrNoKnownSubtitleLanguage_NoSubs()
    {
        Assert.Empty(Subs(Xml("rutracker", "Дюна", "rus")));
        Assert.Empty(Subs(XmlWithTracks()));
        Assert.Empty(Subs(XmlWithTracks(Track("audio", "rus"), Track("subtitle", "und"), Track("subtitle", null))));
    }

    [Fact]
    public void MapV1_TracksOff_SubsWithoutFfprobe()
    {
        // tracks: false (the default) drops ffprobe from v1 records, as in an imdbid search.
        var torrent = new TorrentDetails
        {
            trackerName = "rutracker",
            title = "Дюна: Часть вторая / Dune: Part Two (2024)",
            magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567",
            ffprobe = new List<ffStream> { Track("audio", "rus"), Track("subtitle", "eng"), Track("subtitle", "rus") }
        };

        var result = IndexerSearchEngine.MapV1(torrent, rqnum: false);

        Assert.Null(result.ffprobe);
        Assert.Equal(new[] { "English", "Russian" }, Subs(TorznabXmlFormatter.ItemsXml(new[] { result }, "2000", false, null)));
    }

    [Fact]
    public void MapV1_NoKnownSubtitleLanguage_SubsNull()
    {
        Assert.Null(IndexerSearchEngine.MapV1(new TorrentDetails { title = "Дюна" }, rqnum: false).subs);
        Assert.Null(IndexerSearchEngine.MapV1(new TorrentDetails { title = "Дюна", ffprobe = new List<ffStream> { Track("audio", "rus"), Track("subtitle", "und") } }, rqnum: false).subs);
    }

    [Fact]
    public void Result_SubsNotInJson()
    {
        // Same options as the MVC JSON output in Program.cs.
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNamingPolicy = null };

        var json = JsonSerializer.Serialize(new Result { Title = "Дюна", subs = new List<string> { "English" } }, options);

        Assert.DoesNotContain("subs", json);
    }

    [Fact]
    public void ItemsXml_TrackerStatesAudio_NoAlphabetGuess()
    {
        // animelayer "Язык: японский" under a Cyrillic title.
        var result = IndexerSearchEngine.MapV1(new TorrentDetails
        {
            trackerName = "animelayer",
            title = "Re:Zero kara Hajimeru Isekai Seikatsu 4th Season / Жизнь с нуля в альтернативном мире [ТВ-4] (1-7)",
            magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567",
            languages = new HashSet<string> { "jpn" },
            audioLanguages = new HashSet<string> { "jpn" }
        }, rqnum: false);

        var xml = TorznabXmlFormatter.ItemsXml(new[] { result }, "5070", false, null);

        Assert.Equal(new[] { "Japanese" }, Languages(xml));
        Assert.Contains("name=\"lang\" value=\"ru\"", xml);
    }

    [Fact]
    public void ItemsXml_TrackerStatesRussianAndJapaneseAudio_Both()
    {
        var result = new Result { Tracker = "animelayer", Title = "Атака титанов", MagnetUri = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567", languages = new HashSet<string> { "rus", "jpn" }, audioLanguages = new HashSet<string> { "rus", "jpn" } };

        Assert.Equal(new[] { "Japanese", "Russian" }, Languages(TorznabXmlFormatter.ItemsXml(new[] { result }, "5070", false, null)));
    }

    [Fact]
    public void MapV1_TrackerSubtitles_UnitedWithFfprobe()
    {
        var torrent = new TorrentDetails
        {
            trackerName = "animelayer",
            title = "Атака титанов",
            magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567",
            subtitleLanguages = new HashSet<string> { "rus", "eng" },
            ffprobe = new List<ffStream> { Track("subtitle", "fre"), Track("subtitle", "rus") }
        };

        var result = IndexerSearchEngine.MapV1(torrent, rqnum: false);

        Assert.Equal(new[] { "English", "French", "Russian" }, Subs(TorznabXmlFormatter.ItemsXml(new[] { result }, "5070", false, null)));
    }

    [Fact]
    public void ItemsXml_TrackerSubsAndFfprobeOfAnotherBatch_United()
    {
        // tracks: true - a Jackett copy brings ffprobe, the v1 copy only the subtitles its tracker states.
        var jackett = new Result { Tracker = "animelayer", MagnetUri = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567", ffprobe = new List<ffStream> { Track("subtitle", "eng"), Track("subtitle", "rus") } };
        var v1 = new Result { Tracker = "animelayer", MagnetUri = jackett.MagnetUri, subs = new List<string> { "Russian", "French" } };

        var merged = IndexerResultMerger.MergeAndSort(new[] { jackett }, new[] { v1 });

        Assert.Equal(new[] { "English", "French", "Russian" }, Subs(TorznabXmlFormatter.ItemsXml(merged, "5070", false, null)));
    }

    [Fact]
    public void Result_AudioLanguagesNotInJson()
    {
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, PropertyNamingPolicy = null };

        var json = JsonSerializer.Serialize(new Result { Title = "Дюна", audioLanguages = new HashSet<string> { "jpn" } }, options);

        Assert.DoesNotContain("audioLanguages", json);
    }
}
