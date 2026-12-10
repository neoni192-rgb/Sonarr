using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Moq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.MetadataSource.AniList;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Releases;
using NzbDrone.Core.Tv;
using NzbDrone.Core.Tv.Events;

namespace NzbDrone.Core.Test.MetadataSource
{
    [TestFixture]
    public class ReviewedAnimeAiringFixture
    {
        private Mock<IConfigService> _config;
        private Mock<ISeriesService> _series;
        private Mock<IEpisodeService> _episodes;
        private Mock<IAniListAiringClient> _client;
        private ReviewedAnimeAiringService _service;
        private Series _owner;
        private Episode _episode;

        [SetUp]
        public void Setup()
        {
            _config = new Mock<IConfigService>();
            _config.SetupGet(x => x.EnableAnimeAiringIntegration).Returns(true);
            _config.SetupGet(x => x.ReviewedAnimeAiringMappings).Returns("20:2:13:14:40:30;20:2:1:12:41:31");
            _owner = new Series
            {
                Id = 10,
                TvdbId = 20,
                Monitored = true,
                SeriesType = SeriesTypes.Anime,
                AniListIds = new HashSet<int> { 40, 41 },
                MalIds = new HashSet<int> { 30, 31 }
            };
            _episode = new Episode { Id = 100, SeriesId = 10, TvdbId = 201, SeasonNumber = 2, EpisodeNumber = 13, AirDateUtc = DateTime.UtcNow.AddDays(7) };
            _series = new Mock<ISeriesService>();
            _series.Setup(x => x.GetAllSeries()).Returns(new List<Series> { _owner });
            _episodes = new Mock<IEpisodeService>();
            _episodes.Setup(x => x.GetEpisodeBySeries(10)).Returns(new List<Episode>
            {
                _episode,
                new() { Id = 101, SeriesId = 10, TvdbId = 202, SeasonNumber = 2, EpisodeNumber = 14 }
            });
            _client = new Mock<IAniListAiringClient>();
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, 2, "RELEASING", new Dictionary<int, DateTime>
            {
                [1] = DateTime.UtcNow.AddDays(-1)
            }));
            _service = new ReviewedAnimeAiringService(_config.Object, _series.Object, _episodes.Object, _client.Object, new CacheManager(), LogManager.GetCurrentClassLogger());
        }

        [Test]
        public void reviewed_split_part_maps_ordinal_without_changing_tvdb()
        {
            var original = _episode.AirDateUtc;
            _service.Execute(new RefreshAnimeAiringCommand());
            var result = _service.Resolve(_owner, _episode);
            result.Managed.Should().BeTrue();
            result.Date.Should().BeBefore(DateTime.UtcNow);
            _episode.AirDateUtc.Should().Be(original);
            _client.Verify(x => x.GetSchedule(40), Times.Once);
        }

        [Test]
        public void missing_schedule_is_not_native_fallback_inside_scope()
        {
            _service.Resolve(_owner, _episode).Managed.Should().BeTrue();
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _service.Execute(new RefreshAnimeAiringCommand());
            _episode.EpisodeNumber = 14;
            _episode.Id = 101;
            _episode.TvdbId = 202;
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
        }

        [Test]
        public void native_date_is_retained_outside_scope()
        {
            _episode.SeasonNumber = 3;
            var result = _service.Resolve(_owner, _episode);
            result.Managed.Should().BeFalse();
            result.OrNative(_episode).Should().Be(_episode.AirDateUtc);
        }

        [Test]
        public void disabled_integration_never_requests_anilist()
        {
            _config.SetupGet(x => x.EnableAnimeAiringIntegration).Returns(false);
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Managed.Should().BeFalse();
            _client.Verify(x => x.GetSchedule(It.IsAny<int>()), Times.Never);
        }

        [Test]
        public void rejects_other_series_claiming_source_id()
        {
            _series.Setup(x => x.GetAllSeries()).Returns(new List<Series>
            {
                _owner,
                new() { Id = 11, TvdbId = 21, AniListIds = new HashSet<int> { 40 } }
            });
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _client.Verify(x => x.GetSchedule(40), Times.Never);
        }

        [Test]
        public void changed_episode_identity_and_configuration_invalidate_evidence()
        {
            _service.Execute(new RefreshAnimeAiringCommand());
            _episode.TvdbId++;
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _episode.TvdbId--;
            _config.SetupGet(x => x.ReviewedAnimeAiringMappings).Returns("20:2:13:14:40:30");
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
        }

        [Test]
        public void rejects_expired_cached_schedule()
        {
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, 2, "RELEASING", new Dictionary<int, DateTime> { [1] = DateTime.UtcNow.AddDays(-1) })
            {
                FetchedAtUtc = DateTime.UtcNow.AddHours(-3)
            });
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
        }

        [Test]
        public void new_cross_series_claim_invalidates_previous_evidence_until_revalidated()
        {
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
            var other = new Series { Id = 11, TvdbId = 21, AniListIds = new HashSet<int> { 40 } };
            _series.Setup(x => x.GetAllSeries()).Returns(new List<Series> { _owner, other });
            _service.Handle(new SeriesAddedEvent(other));
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().BeNull();

            _series.Setup(x => x.GetAllSeries()).Returns(new List<Series> { _owner });
            _service.Handle(new SeriesDeletedEvent(new List<Series> { other }, false, false));
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
        }

        [Test]
        public void metadata_event_during_refresh_prevents_publication_of_old_inventory()
        {
            var other = new Series { Id = 11, TvdbId = 21, MalIds = new HashSet<int> { 30 } };
            _client.Setup(x => x.GetSchedule(40)).Returns(() =>
            {
                _series.Setup(x => x.GetAllSeries()).Returns(new List<Series> { _owner, other });
                _service.Handle(new SeriesUpdatedEvent(other));
                return new AniListAiringSchedule(40, 30, 2, "RELEASING",
                    new Dictionary<int, DateTime> { [1] = DateTime.UtcNow.AddDays(-1) });
            });
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
        }

        [Test]
        public void unrelated_series_update_preserves_evidence()
        {
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Handle(new SeriesUpdatedEvent(new Series { Id = 11, TvdbId = 21 }));
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
        }

        [Test]
        public void episode_refresh_and_bulk_import_invalidate_evidence()
        {
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Handle(new EpisodeInfoRefreshedEvent(_owner, new List<Episode>(), new List<Episode> { _episode }, new List<Episode>()));
            _service.Resolve(_owner, _episode).Date.Should().BeNull();

            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
            _service.Handle(new SeriesImportedEvent(new List<int> { 11 }));
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
        }

        private RemoteEpisode Candidate(DateTime published)
        {
            return new RemoteEpisode
            {
                Series = _owner,
                Episodes = new List<Episode> { _episode },
                Release = new ReleaseInfo { PublishDate = published },
                ParsedEpisodeInfo = new ParsedEpisodeInfo { FullSeason = true }
            };
        }

        private static IReleaseProfileService Profiles(bool restrict = false, int grace = 0, bool allowPack = false)
        {
            var service = new Mock<IReleaseProfileService>();
            service.Setup(x => x.EnabledForTags(It.IsAny<HashSet<int>>(), It.IsAny<int>())).Returns(new List<ReleaseProfile>
            {
                new() { AirDateRestriction = restrict, AirDateGracePeriod = grace, AllowSeasonPackWithoutAllEpisodesAired = allowPack }
            });
            return service.Object;
        }

        [Test]
        public void native_decision_allows_reviewed_earlier_date_even_with_tvdb_profile()
        {
            _service.Execute(new RefreshAnimeAiringCommand());
            var gate = new AirDateSpecification(Mock.Of<ITermMatcherService>(), Profiles(true), _service, LogManager.GetCurrentClassLogger());
            gate.IsSatisfiedBy(Candidate(DateTime.UtcNow.AddHours(-2)), new()).Accepted.Should().BeTrue();
        }

        [Test]
        public void native_decision_rejects_early_release_without_release_profile_restriction()
        {
            _service.Execute(new RefreshAnimeAiringCommand());
            var gate = new AirDateSpecification(Mock.Of<ITermMatcherService>(), Profiles(), _service, LogManager.GetCurrentClassLogger());
            gate.IsSatisfiedBy(Candidate(DateTime.UtcNow.AddDays(-2)), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void native_decision_rejects_missing_evidence_and_future_publication()
        {
            var gate = new AirDateSpecification(Mock.Of<ITermMatcherService>(), Profiles(), _service, LogManager.GetCurrentClassLogger());
            gate.IsSatisfiedBy(Candidate(DateTime.UtcNow.AddHours(-2)), new()).Accepted.Should().BeFalse();
            _service.Execute(new RefreshAnimeAiringCommand());
            gate.IsSatisfiedBy(Candidate(DateTime.UtcNow.AddHours(2)), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void negative_grace_does_not_allow_early_reviewed_release()
        {
            _service.Execute(new RefreshAnimeAiringCommand());
            var gate = new AirDateSpecification(Mock.Of<ITermMatcherService>(), Profiles(true, -168), _service, LogManager.GetCurrentClassLogger());
            gate.IsSatisfiedBy(Candidate(DateTime.UtcNow.AddDays(-2)), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void full_season_gate_uses_reviewed_date_even_with_later_tvdb()
        {
            _service.Execute(new RefreshAnimeAiringCommand());
            var gate = new FullSeasonSpecification(Profiles(), _service, LogManager.GetCurrentClassLogger());
            gate.IsSatisfiedBy(Candidate(DateTime.UtcNow.AddHours(-2)), new()).Accepted.Should().BeTrue();
        }

        [Test]
        public void full_season_gate_does_not_bypass_missing_evidence_when_early_packs_allowed()
        {
            var gate = new FullSeasonSpecification(Profiles(allowPack: true), _service, LogManager.GetCurrentClassLogger());
            gate.IsSatisfiedBy(Candidate(DateTime.UtcNow.AddHours(-2)), new()).Accepted.Should().BeFalse();
        }

        [TestCase("20:2:13:14:40:30;20:2:14:15:41:31")]
        [TestCase("20:2:13:14:40:30;21:2:1:2:40:31")]
        [TestCase("20:2:13:14:40:30;21:2:1:2:41:30")]
        [TestCase("20:2:14:13:40:30")]
        public void invalid_or_conflicting_mapping_is_not_guessed(string raw)
        {
            Assert.Throws<InvalidDataException>(() => ReviewedAnimeAiringService.Parse(raw));
        }
    }
}
