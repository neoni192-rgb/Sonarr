using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Moq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.MetadataSource.AniList;
using NzbDrone.Core.Tv;
using NzbDrone.Core.Tv.Events;

namespace NzbDrone.Core.Test.MetadataSource
{
    [TestFixture]
    public class NativeAniListAiringFixture
    {
        private Mock<IHttpClient> _http;
        private CacheManager _cache;
        private AniListAiringClient _client;

        [SetUp]
        public void Setup()
        {
            _http = new Mock<IHttpClient>();
            _cache = new CacheManager();
            _client = new AniListAiringClient(_http.Object, _cache);
        }

        private static string Page(string nodes, bool next = false, int id = 40, int mal = 30, int count = 2, string format = "TV")
        {
            using var document = JsonDocument.Parse(nodes);
            return JsonSerializer.Serialize(new
            {
                data = new
                {
                    Media = new
                    {
                        id,
                        idMal = mal,
                        type = "ANIME",
                        format,
                        status = "RELEASING",
                        episodes = count,
                        airingSchedule = new
                        {
                            pageInfo = new { hasNextPage = next },
                            nodes = document.RootElement
                        }
                    }
                }
            });
        }

        private static HttpResponse Response(string json, HttpStatusCode code = HttpStatusCode.OK, string retry = null)
        {
            var headers = new HttpHeader();
            headers.ContentType = "application/json";
            if (retry != null)
            {
                headers.Add("Retry-After", retry);
            }

            return new HttpResponse(new HttpRequest("https://graphql.anilist.co"), headers, json, code);
        }

        [Test]
        public void retrieves_all_pages_and_reuses_native_cache()
        {
            _http.SetupSequence(x => x.Post(It.IsAny<HttpRequest>()))
                .Returns(Response(Page("[{\"episode\":1,\"airingAt\":1796774400}]", true)))
                .Returns(Response(Page("[{\"episode\":2,\"airingAt\":1797379200}]")));
            var result = _client.GetSchedule(40);
            result.Dates.Count.Should().Be(2);
            result.Format.Should().Be("TV");
            result.Dates[1].Kind.Should().Be(DateTimeKind.Utc);
            _client.GetSchedule(40).Should().BeSameAs(result);
            _http.Verify(x => x.Post(It.Is<HttpRequest>(r => r.RateLimit == TimeSpan.FromSeconds(2.2))), Times.Exactly(2));
        }

        [Test]
        public void rate_limit_defers_other_ids_across_client_instances()
        {
            _http.Setup(x => x.Post(It.IsAny<HttpRequest>())).Returns(Response("{}", HttpStatusCode.TooManyRequests, "120"));
            Assert.Throws<InvalidDataException>(() => _client.GetSchedule(40));
            var other = new AniListAiringClient(_http.Object, _cache);
            Assert.Throws<InvalidDataException>(() => other.GetSchedule(41));
            _http.Verify(x => x.Post(It.IsAny<HttpRequest>()), Times.Once);
        }

        [Test]
        public void rejects_duplicate_episode_across_pages_without_caching()
        {
            var nodes = "[{\"episode\":1,\"airingAt\":1796774400}]";
            _http.SetupSequence(x => x.Post(It.IsAny<HttpRequest>()))
                .Returns(Response(Page(nodes, true)))
                .Returns(Response(Page(nodes)))
                .Returns(Response(Page(nodes)));
            Assert.Throws<InvalidDataException>(() => _client.GetSchedule(40));
            _client.GetSchedule(40).Dates.Count.Should().Be(1);
            _http.Verify(x => x.Post(It.IsAny<HttpRequest>()), Times.Exactly(3));
        }

        [Test]
        public void rejects_format_change_across_pages()
        {
            _http.SetupSequence(x => x.Post(It.IsAny<HttpRequest>()))
                .Returns(Response(Page("[{\"episode\":1,\"airingAt\":1796774400}]", true)))
                .Returns(Response(Page("[{\"episode\":2,\"airingAt\":1797379200}]", format: "ONA")));
            Assert.Throws<InvalidDataException>(() => _client.GetSchedule(40));
        }

        [Test]
        public void rejects_wrong_media_id()
        {
            _http.Setup(x => x.Post(It.IsAny<HttpRequest>())).Returns(Response(Page("[]", id: 41)));
            Assert.Throws<InvalidDataException>(() => _client.GetSchedule(40));
        }

        [Test]
        public void rejects_graphql_partial_errors()
        {
            _http.Setup(x => x.Post(It.IsAny<HttpRequest>())).Returns(Response("{\"errors\":[{\"message\":\"failure\"}]}"));
            Assert.Throws<InvalidDataException>(() => _client.GetSchedule(40));
        }

        private static Series Series() => new()
        {
            Id = 10,
            TvdbId = 20,
            Monitored = true,
            SeriesType = SeriesTypes.Anime,
            AniListIds = new HashSet<int> { 40 },
            MalIds = new HashSet<int> { 30 }
        };

        private static List<Episode> Episodes() => new()
        {
            new() { SeriesId = 10, TvdbId = 101, SeasonNumber = 1, EpisodeNumber = 1 },
            new() { SeriesId = 10, TvdbId = 102, SeasonNumber = 1, EpisodeNumber = 2 }
        };

        private static EpisodeInfoRefreshedEvent Event(Series series, List<Episode> episodes) =>
            new(series, episodes, new List<Episode>(), new List<Episode>());

        [Test]
        public void native_refresh_caches_exact_candidate_without_mutating_episodes()
        {
            var config = new Mock<IConfigService>();
            config.SetupGet(x => x.EnableAnimeAiringIntegration).Returns(true);
            _http.Setup(x => x.Post(It.IsAny<HttpRequest>())).Returns(Response(Page("[{\"episode\":1,\"airingAt\":1796774400},{\"episode\":2,\"airingAt\":1797379200}]")));
            var service = new AnimeAiringService(config.Object, _client, _cache, LogManager.GetCurrentClassLogger());
            var series = Series();
            var episodes = Episodes();
            service.HandleAsync(Event(series, episodes));
            service.FindCandidate(series).Dates.Keys.Should().BeEquivalentTo(new[] { 101, 102 });
            episodes.Should().OnlyContain(x => x.AirDateUtc == null);
            _http.Verify(x => x.Post(It.IsAny<HttpRequest>()), Times.Once);
            series.AniListIds.Add(41);
            service.FindCandidate(series).Should().BeNull();
        }

        [TestCase(false, false)]
        [TestCase(true, true)]
        public void no_request_when_disabled_or_multiple_seasons(bool enabled, bool multipleSeasons)
        {
            var config = new Mock<IConfigService>();
            config.SetupGet(x => x.EnableAnimeAiringIntegration).Returns(enabled);
            var service = new AnimeAiringService(config.Object, _client, _cache, LogManager.GetCurrentClassLogger());
            var series = Series();
            var episodes = Episodes();
            if (multipleSeasons)
            {
                episodes[1].SeasonNumber = 2;
            }

            service.HandleAsync(Event(series, episodes));
            service.FindCandidate(series).Should().BeNull();
            _http.Verify(x => x.Post(It.IsAny<HttpRequest>()), Times.Never);
        }

        [Test]
        public void cross_reference_mismatch_does_not_create_candidate()
        {
            var config = new Mock<IConfigService>();
            config.SetupGet(x => x.EnableAnimeAiringIntegration).Returns(true);
            _http.Setup(x => x.Post(It.IsAny<HttpRequest>())).Returns(Response(Page("[{\"episode\":1,\"airingAt\":1796774400},{\"episode\":2,\"airingAt\":1797379200}]", mal: 99)));
            var service = new AnimeAiringService(config.Object, _client, _cache, LogManager.GetCurrentClassLogger());
            var series = Series();
            service.HandleAsync(Event(series, Episodes()));
            service.FindCandidate(series).Should().BeNull();
        }
    }
}
