using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Http;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Indexers.Definitions;
using NzbDrone.Core.IndexerSearch.Definitions;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Core.ThingiProvider;

namespace NzbDrone.Core.Test.IndexerTests.MTeamTpTests
{
    [TestFixture]
    public class MTeamTpFixture : CoreTest<MTeamTp>
    {
        [SetUp]
        public void Setup()
        {
            Mocker.SetConstant<ICacheManager>(new CacheManager());

            Subject.Definition = new IndexerDefinition
            {
                Name = "M-Team - TP",
                Settings = new MTeamTpSettings
                {
                    ApiKey = "somekey",
                    BaseUrl = "https://kp.m-team.cc/"
                }
            };
        }

        [Test]
        public async Task should_parse_media_languages_and_audio_specs()
        {
            const string response = """
                                    {
                                      "message": "SUCCESS",
                                      "data": {
                                        "data": [
                                          {
                                            "id": "12345",
                                            "name": "Movie 2026 2160p BluRay REMUX HEVC",
                                            "smallDescr": "Test release",
                                            "category": "421",
                                            "numfiles": "1",
                                            "size": "123456789",
                                            "status": {
                                              "createdDate": "2026-07-03 12:30:00",
                                              "discount": "FREE",
                                              "timesCompleted": "9",
                                              "seeders": "7",
                                              "leechers": "2"
                                            },
                                            "mediaInfo": {
                                              "audio": [
                                                {
                                                  "language": "English",
                                                  "codec": "TrueHD",
                                                  "channels": "7.1"
                                                },
                                                {
                                                  "lang": "Chinese",
                                                  "format": "DDP",
                                                  "channel": "5.1"
                                                }
                                              ],
                                              "subtitles": [
                                                {
                                                  "language": "English"
                                                },
                                                {
                                                  "language": "Chinese"
                                                }
                                              ]
                                            }
                                          }
                                        ]
                                      }
                                    }
                                    """;

            Mocker.GetMock<IIndexerHttpClient>()
                .Setup(o => o.ExecuteProxiedAsync(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post), Subject.Definition))
                .Returns<HttpRequest, IndexerDefinition>((r, d) => Task.FromResult(new HttpResponse(r, new HttpHeader { { "Content-Type", "application/json" } }, new CookieCollection(), response)));

            var releases = (await Subject.Fetch(new MovieSearchCriteria { Categories = new[] { 2000 } })).Releases;

            releases.Should().HaveCount(1);
            releases[0].Should().BeOfType<TorrentInfo>();

            var torrentInfo = releases[0] as TorrentInfo;

            torrentInfo.Languages.Should().BeEquivalentTo("English", "Chinese");
            torrentInfo.Subs.Should().BeEquivalentTo("English", "Chinese");
            torrentInfo.AudioInfo.Should().BeEquivalentTo(new[]
            {
                new ReleaseAudioInfo { Language = "English", Specification = "TrueHD 7.1" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "DDP 5.1" }
            });
        }

        [Test]
        public async Task should_parse_mediainfo_track_sections()
        {
            const string response = """
                                    {
                                      "message": "SUCCESS",
                                      "data": {
                                        "data": [
                                          {
                                            "id": "12345",
                                            "name": "Movie 2026 2160p BluRay REMUX HEVC",
                                            "smallDescr": "Test release",
                                            "category": "421",
                                            "numfiles": "1",
                                            "size": "123456789",
                                            "status": {
                                              "createdDate": "2026-07-03 12:30:00",
                                              "discount": "FREE",
                                              "timesCompleted": "9",
                                              "seeders": "7",
                                              "leechers": "2"
                                            },
                                            "mediainfo": "General\r\n\r\nAudio #1\r\nFormat                                   : MLP FBA\r\nCommercial name                          : Dolby TrueHD\r\nChannel(s)                               : 8 channels\r\nLanguage                                 : English\r\n\r\nAudio #2\r\nFormat                                   : E-AC-3\r\nCommercial name                          : Dolby Digital Plus\r\nChannel(s)                               : 6 channels\r\nLanguage                                 : Chinese\r\n\r\nText #1\r\nFormat                                   : PGS\r\nLanguage                                 : English\r\n\r\nText #2\r\nFormat                                   : PGS\r\nLanguage                                 : Chinese\r\n"
                                          }
                                        ]
                                      }
                                    }
                                    """;

            Mocker.GetMock<IIndexerHttpClient>()
                .Setup(o => o.ExecuteProxiedAsync(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post), Subject.Definition))
                .Returns<HttpRequest, IndexerDefinition>((r, d) => Task.FromResult(new HttpResponse(r, new HttpHeader { { "Content-Type", "application/json" } }, new CookieCollection(), response)));

            var releases = (await Subject.Fetch(new MovieSearchCriteria { Categories = new[] { 2000 } })).Releases;

            releases.Should().HaveCount(1);
            releases[0].Should().BeOfType<TorrentInfo>();

            var torrentInfo = releases[0] as TorrentInfo;

            torrentInfo.Languages.Should().BeEquivalentTo("English", "Chinese");
            torrentInfo.Subs.Should().BeEquivalentTo("English", "Chinese");
            torrentInfo.AudioInfo.Should().BeEquivalentTo(new[]
            {
                new ReleaseAudioInfo { Language = "English", Specification = "TrueHD 7.1" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "DDP 5.1" }
            });
        }

        [Test]
        public async Task should_include_atmos_in_mediainfo_audio_specifications()
        {
            const string response = """
                                    {
                                      "message": "SUCCESS",
                                      "data": {
                                        "data": [
                                          {
                                            "id": "12345",
                                            "name": "Movie 2026 2160p BluRay REMUX HEVC",
                                            "smallDescr": "Test release",
                                            "category": "421",
                                            "numfiles": "1",
                                            "size": "123456789",
                                            "status": {
                                              "createdDate": "2026-07-03 12:30:00",
                                              "discount": "FREE",
                                              "timesCompleted": "9",
                                              "seeders": "7",
                                              "leechers": "2"
                                            },
                                            "mediainfo": "General\r\n\r\nAudio #1\r\nFormat                                   : MLP FBA\r\nCommercial name                          : Dolby TrueHD with Dolby Atmos\r\nFormat profile                           : TrueHD+Atmos / TrueHD\r\nChannel(s)                               : 8 channels\r\nLanguage                                 : English\r\n\r\nAudio #2\r\nFormat                                   : E-AC-3 JOC\r\nCommercial name                          : Dolby Digital Plus with Dolby Atmos\r\nFormat profile                           : JOC\r\nChannel(s)                               : 6 channels\r\nLanguage                                 : Chinese\r\n"
                                          }
                                        ]
                                      }
                                    }
                                    """;

            Mocker.GetMock<IIndexerHttpClient>()
                .Setup(o => o.ExecuteProxiedAsync(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post), Subject.Definition))
                .Returns<HttpRequest, IndexerDefinition>((r, d) => Task.FromResult(new HttpResponse(r, new HttpHeader { { "Content-Type", "application/json" } }, new CookieCollection(), response)));

            var releases = (await Subject.Fetch(new MovieSearchCriteria { Categories = new[] { 2000 } })).Releases;

            releases.Should().HaveCount(1);
            releases[0].Should().BeOfType<TorrentInfo>();

            var torrentInfo = releases[0] as TorrentInfo;

            torrentInfo.AudioInfo.Should().BeEquivalentTo(new[]
            {
                new ReleaseAudioInfo { Language = "English", Specification = "TrueHD Atmos 7.1" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "DDP Atmos 5.1" }
            });
        }

        [Test]
        public async Task should_preserve_dts_uhd_audio_vivid_and_height_channel_layouts()
        {
            const string response = """
                                    {
                                      "message": "SUCCESS",
                                      "data": {
                                        "data": [
                                          {
                                            "id": "12345",
                                            "name": "Youth 2017 2160p HQ WEB-DL H.265 10bit HDR10 DTS-X5.1.4 5Audios-QHstudIo",
                                            "smallDescr": "Test release",
                                            "category": "421",
                                            "numfiles": "1",
                                            "size": "123456789",
                                            "status": {
                                              "createdDate": "2026-07-03 12:30:00",
                                              "discount": "FREE",
                                              "timesCompleted": "9",
                                              "seeders": "7",
                                              "leechers": "2"
                                            },
                                            "mediainfo": "General\r\n\r\nAudio #1\r\nFormat                                   : DTS-UHD\r\nCommercial name                          : DTS:X P2\r\nFormat profile                           : 2\r\nFormat settings                          : Channel Mask Based Representation\r\nCodec ID                                 : dtsx\r\nChannel(s)                               : 10 channels\r\nChannel layout                           : 5.1.4\r\nTitle                                    : DTS-X 5.1.4, Mandarin\r\nLanguage                                 : Chinese\r\n\r\nAudio #2\r\nFormat                                   : AV3A LC NN\r\nFormat/Info                              : Audio Vivid\r\nCommercial name                          : Audio Vivid\r\nFormat profile                           : Base\r\nFormat settings                          : Channel-based\r\nCodec ID                                 : av3a-AV3A\r\nChannel(s)                               : 10 channels\r\nChannel layout                           : 5.1.4\r\nTitle                                    : Audio Vivid, AV3A5.1.4, Mandarin\r\nLanguage                                 : Chinese\r\n\r\nAudio #3\r\nFormat                                   : E-AC-3 JOC\r\nFormat/Info                              : Enhanced AC-3 with Joint Object Coding\r\nCommercial name                          : Dolby Digital Plus with Dolby Atmos\r\nChannel(s)                               : 6 channels\r\nChannel layout                           : L R C LFE Ls Rs\r\nTitle                                    : DDP5.1.Atmos, Mandarin\r\nLanguage                                 : Chinese\r\n\r\nAudio #4\r\nFormat                                   : DTS\r\nFormat/Info                              : Digital Theater Systems\r\nChannel(s)                               : 6 channels\r\nChannel layout                           : C L R Ls Rs LFE\r\nTitle                                    : DTS5.1, Mandarin\r\nLanguage                                 : Chinese\r\n\r\nAudio #5\r\nFormat                                   : AAC LC\r\nFormat/Info                              : Advanced Audio Codec Low Complexity\r\nChannel(s)                               : 2 channels\r\nChannel layout                           : L R\r\nTitle                                    : AAC2.0, Mandarin\r\nLanguage                                 : Chinese\r\n"
                                          }
                                        ]
                                      }
                                    }
                                    """;

            Mocker.GetMock<IIndexerHttpClient>()
                .Setup(o => o.ExecuteProxiedAsync(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post), Subject.Definition))
                .Returns<HttpRequest, IndexerDefinition>((r, d) => Task.FromResult(new HttpResponse(r, new HttpHeader { { "Content-Type", "application/json" } }, new CookieCollection(), response)));

            var releases = (await Subject.Fetch(new MovieSearchCriteria { Categories = new[] { 2000 } })).Releases;

            releases.Should().HaveCount(1);
            releases[0].Should().BeOfType<TorrentInfo>();

            var torrentInfo = releases[0] as TorrentInfo;

            torrentInfo.AudioInfo.Should().BeEquivalentTo(new[]
            {
                new ReleaseAudioInfo { Language = "Chinese", Specification = "DTS-UHD / DTS:X P2 5.1.4" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "Audio Vivid / AV3A LC NN 5.1.4" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "DDP Atmos 5.1" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "DTS 5.1" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "AAC LC 2.0" }
            });
        }

        [Test]
        public async Task should_parse_bdinfo_audio_and_subtitle_tables()
        {
            const string response = """
                                    {
                                      "message": "SUCCESS",
                                      "data": {
                                        "data": [
                                          {
                                            "id": "12345",
                                            "name": "Movie 2026 2160p BluRay REMUX HEVC",
                                            "smallDescr": "Test release",
                                            "category": "421",
                                            "numfiles": "1",
                                            "size": "123456789",
                                            "status": {
                                              "createdDate": "2026-07-03 12:30:00",
                                              "discount": "FREE",
                                              "timesCompleted": "9",
                                              "seeders": "7",
                                              "leechers": "2"
                                            },
                                            "mediainfo": "DISC INFO:\r\n\r\nAUDIO:\r\n\r\nCodec                           Language        Bitrate         Description     \r\n-----                           --------        -------         -----------     \r\nDTS-HD Master Audio             English         3686 kbps       5.1 / 48 kHz / 3686 kbps / 24-bit\r\nDolby Digital Audio             Chinese         640 kbps        5.1 / 48 kHz / 640 kbps\r\n\r\nSUBTITLES:\r\n\r\nCodec                           Language        Bitrate         Description     \r\n-----                           --------        -------         -----------     \r\nPresentation Graphics           English         31.226 kbps\r\nPresentation Graphics           Chinese         20.985 kbps      Simplified Chinese\r\n"
                                          }
                                        ]
                                      }
                                    }
                                    """;

            Mocker.GetMock<IIndexerHttpClient>()
                .Setup(o => o.ExecuteProxiedAsync(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post), Subject.Definition))
                .Returns<HttpRequest, IndexerDefinition>((r, d) => Task.FromResult(new HttpResponse(r, new HttpHeader { { "Content-Type", "application/json" } }, new CookieCollection(), response)));

            var releases = (await Subject.Fetch(new MovieSearchCriteria { Categories = new[] { 2000 } })).Releases;

            releases.Should().HaveCount(1);
            releases[0].Should().BeOfType<TorrentInfo>();

            var torrentInfo = releases[0] as TorrentInfo;

            torrentInfo.Languages.Should().BeEquivalentTo("English", "Chinese");
            torrentInfo.Subs.Should().BeEquivalentTo("English", "Chinese");
            torrentInfo.AudioInfo.Should().BeEquivalentTo(new[]
            {
                new ReleaseAudioInfo { Language = "English", Specification = "DTS-HD MA 5.1" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "DD 5.1" }
            });
        }

        [Test]
        public async Task should_mark_media_info_pending_when_search_response_has_no_track_metadata()
        {
            const string response = """
                                    {
                                      "message": "SUCCESS",
                                      "data": {
                                        "data": [
                                          {
                                            "id": "12345",
                                            "name": "Movie 2026 2160p BluRay REMUX HEVC",
                                            "smallDescr": "Test release",
                                            "category": "421",
                                            "numfiles": "1",
                                            "size": "123456789",
                                            "status": {
                                              "createdDate": "2026-07-03 12:30:00",
                                              "discount": "FREE",
                                              "timesCompleted": "9",
                                              "seeders": "7",
                                              "leechers": "2"
                                            },
                                            "audioCodec": "11",
                                            "hasChineseSubtitle": true
                                          }
                                        ]
                                      }
                                    }
                                    """;

            const string mediaInfoResponse = """
                                             {
                                               "message": "SUCCESS",
                                               "data": "General\r\n\r\nAudio #1\r\nFormat                                   : MLP FBA\r\nCommercial name                          : Dolby TrueHD\r\nChannel(s)                               : 8 channels\r\nLanguage                                 : English\r\n\r\nAudio #2\r\nFormat                                   : E-AC-3\r\nCommercial name                          : Dolby Digital Plus\r\nChannel(s)                               : 6 channels\r\nLanguage                                 : Chinese\r\n\r\nText #1\r\nFormat                                   : PGS\r\nLanguage                                 : English\r\n\r\nText #2\r\nFormat                                   : PGS\r\nLanguage                                 : Chinese\r\n"
                                             }
                                             """;

            Mocker.GetMock<IIndexerHttpClient>()
                .Setup(o => o.ExecuteProxiedAsync(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post && v.Url.FullUri.Contains("/api/torrent/search")), Subject.Definition))
                .Returns<HttpRequest, ProviderDefinition>((r, d) => Task.FromResult(new HttpResponse(r, new HttpHeader { { "Content-Type", "application/json" } }, new CookieCollection(), response)));

            Mocker.GetMock<IIndexerHttpClient>()
                .Setup(o => o.ExecuteProxied(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post && v.Url.FullUri.Contains("/api/torrent/mediaInfo") && v.Url.FullUri.Contains("id=12345")), Subject.Definition))
                .Returns<HttpRequest, ProviderDefinition>((r, d) => new HttpResponse(r, new HttpHeader { { "Content-Type", "application/json" } }, new CookieCollection(), mediaInfoResponse));

            var releases = (await Subject.Fetch(new MovieSearchCriteria { Categories = new[] { 2000 } })).Releases;

            releases.Should().HaveCount(1);
            releases[0].Should().BeOfType<TorrentInfo>();

            var torrentInfo = releases[0] as TorrentInfo;

            torrentInfo.MediaInfoId.Should().Be("12345");
            torrentInfo.MediaInfoStatus.Should().Be("pending");
            torrentInfo.Languages.Should().BeEmpty();
            torrentInfo.Subs.Should().BeEmpty();
            torrentInfo.AudioInfo.Should().BeEmpty();

            Mocker.GetMock<IIndexerHttpClient>()
                .Verify(o => o.ExecuteProxied(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post && v.Url.FullUri.Contains("/api/torrent/mediaInfo") && v.Url.FullUri.Contains("id=12345")), Subject.Definition), Times.Never);

            Subject.EnrichReleaseMediaInfo(torrentInfo);

            torrentInfo.Languages.Should().BeEquivalentTo("English", "Chinese");
            torrentInfo.Subs.Should().BeEquivalentTo("English", "Chinese");
            torrentInfo.AudioInfo.Should().BeEquivalentTo(new[]
            {
                new ReleaseAudioInfo { Language = "English", Specification = "TrueHD 7.1" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "DDP 5.1" }
            });
            torrentInfo.MediaInfoStatus.Should().Be("available");

            var cachedTorrentInfo = new TorrentInfo { MediaInfoId = "12345" };

            Subject.EnrichReleaseMediaInfo(cachedTorrentInfo);

            cachedTorrentInfo.AudioInfo.Should().BeEquivalentTo(new[]
            {
                new ReleaseAudioInfo { Language = "English", Specification = "TrueHD 7.1" },
                new ReleaseAudioInfo { Language = "Chinese", Specification = "DDP 5.1" }
            });

            Mocker.GetMock<IIndexerHttpClient>()
                .Verify(o => o.ExecuteProxied(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post && v.Url.FullUri.Contains("/api/torrent/mediaInfo") && v.Url.FullUri.Contains("id=12345")), Subject.Definition), Times.Once);
        }

        [Test]
        public async Task should_limit_pending_media_info_rows()
        {
            ((MTeamTpSettings)Subject.Definition.Settings).MediaInfoEnrichmentLimit = 20;

            var torrents = string.Join(",", Enumerable.Range(1, 25).Select(i => $$"""
                                                                                  {
                                                                                    "id": "{{i}}",
                                                                                    "name": "Movie {{i}} 2026 2160p BluRay REMUX HEVC",
                                                                                    "smallDescr": "Test release",
                                                                                    "category": "421",
                                                                                    "numfiles": "1",
                                                                                    "size": "123456789",
                                                                                    "status": {
                                                                                      "createdDate": "2026-07-03 12:30:00",
                                                                                      "discount": "FREE",
                                                                                      "timesCompleted": "9",
                                                                                      "seeders": "7",
                                                                                      "leechers": "2"
                                                                                    }
                                                                                  }
                                                                                  """));

            var response = $$"""
                             {
                               "message": "SUCCESS",
                               "data": {
                                 "data": [
                                   {{torrents}}
                                 ]
                               }
                             }
                             """;

            const string mediaInfoResponse = """
                                             {
                                               "message": "SUCCESS",
                                               "data": "General\r\n\r\nAudio #1\r\nFormat                                   : MLP FBA\r\nCommercial name                          : Dolby TrueHD\r\nChannel(s)                               : 8 channels\r\nLanguage                                 : English\r\n\r\nText #1\r\nFormat                                   : PGS\r\nLanguage                                 : English\r\n"
                                             }
                                             """;

            Mocker.GetMock<IIndexerHttpClient>()
                .Setup(o => o.ExecuteProxiedAsync(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post && v.Url.FullUri.Contains("/api/torrent/search")), Subject.Definition))
                .Returns<HttpRequest, ProviderDefinition>((r, d) => Task.FromResult(new HttpResponse(r, new HttpHeader { { "Content-Type", "application/json" } }, new CookieCollection(), response)));

            Mocker.GetMock<IIndexerHttpClient>()
                .Setup(o => o.ExecuteProxied(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post && v.Url.FullUri.Contains("/api/torrent/mediaInfo")), Subject.Definition))
                .Returns<HttpRequest, ProviderDefinition>((r, d) => new HttpResponse(r, new HttpHeader { { "Content-Type", "application/json" } }, new CookieCollection(), mediaInfoResponse));

            var releases = (await Subject.Fetch(new MovieSearchCriteria { Categories = new[] { 2000 } })).Releases;

            releases.Should().HaveCount(25);
            releases.Cast<TorrentInfo>().Count(x => x.MediaInfoStatus == "pending").Should().Be(20);
            releases.Cast<TorrentInfo>().Should().OnlyContain(x => !x.AudioInfo.Any());

            Mocker.GetMock<IIndexerHttpClient>()
                .Verify(o => o.ExecuteProxied(It.Is<HttpRequest>(v => v.Method == HttpMethod.Post && v.Url.FullUri.Contains("/api/torrent/mediaInfo")), Subject.Definition), Times.Never);
        }
    }
}
