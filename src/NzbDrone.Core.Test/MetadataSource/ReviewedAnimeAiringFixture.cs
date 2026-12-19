using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Moq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Configuration.Events;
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
            }) { Format = "TV" });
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

        [TestCase("TV", true)]
        [TestCase("TV_SHORT", true)]
        [TestCase("MOVIE", false)]
        [TestCase(null, false)]
        [TestCase("", false)]
        [TestCase("ONA", false)]
        public void reviewed_single_episode_range_requires_supported_tv_format(string format, bool available)
        {
            _config.SetupGet(x => x.ReviewedAnimeAiringMappings).Returns("20:2:13:13:40:30");
            var date = DateTime.UtcNow.AddDays(-1);
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, 1, "FINISHED", new Dictionary<int, DateTime>
            {
                [1] = date
            }) { Format = "TV" });
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().Be(date);

            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, 1, "FINISHED", new Dictionary<int, DateTime>
            {
                [1] = date
            }) { Format = format });
            _service.Execute(new RefreshAnimeAiringCommand());

            var result = _service.Resolve(_owner, _episode);
            result.Managed.Should().BeTrue();
            result.Date.Should().Be(available ? date : (DateTime?)null);

            var gate = new AirDateSpecification(Mock.Of<ITermMatcherService>(), Profiles(), _service, LogManager.GetCurrentClassLogger());
            gate.IsSatisfiedBy(Candidate(DateTime.UtcNow.AddHours(-2)), new()).Accepted.Should().Be(available);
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
        public void failed_source_refresh_removes_previous_evidence_and_recovers()
        {
            GivenAutomaticSeries();
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
            _client.Setup(x => x.GetSchedule(40)).Throws(new InvalidDataException("Source unavailable"));
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Managed.Should().BeTrue();
            _service.Resolve(_owner, _episode).Date.Should().BeNull();

            GivenAutomaticSeries();
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
        }

        [Test]
        public void fresh_process_cache_requires_new_source_evidence()
        {
            GivenAutomaticSeries();
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
            var restarted = new ReviewedAnimeAiringService(_config.Object, _series.Object, _episodes.Object, _client.Object, new CacheManager(), LogManager.GetCurrentClassLogger());
            restarted.Resolve(_owner, _episode).Managed.Should().BeTrue();
            restarted.Resolve(_owner, _episode).Date.Should().BeNull();
            restarted.Execute(new RefreshAnimeAiringCommand());
            restarted.Resolve(_owner, _episode).Date.Should().NotBeNull();
        }

        [Test]
        public void rejects_expired_cached_schedule()
        {
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, 2, "RELEASING", new Dictionary<int, DateTime> { [1] = DateTime.UtcNow.AddDays(-1) })
            {
                Format = "TV",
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
                return new AniListAiringSchedule(40, 30, 2, "RELEASING", new Dictionary<int, DateTime> { [1] = DateTime.UtcNow.AddDays(-1) }) { Format = "TV" };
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

        private void GivenAutomaticSeries()
        {
            _config.SetupGet(x => x.ReviewedAnimeAiringMappings).Returns(string.Empty);
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns("20");
            _owner.AniListIds = new HashSet<int> { 40 };
            _owner.MalIds = new HashSet<int> { 30 };
            _owner.Seasons = new List<Season> { new() { SeasonNumber = 0 }, new() { SeasonNumber = 1 } };
            _episode.SeasonNumber = 1;
            _episode.EpisodeNumber = 1;
            _episodes.Setup(x => x.GetEpisodeBySeries(10)).Returns(new List<Episode>
            {
                _episode,
                new() { Id = 101, SeriesId = 10, TvdbId = 202, SeasonNumber = 1, EpisodeNumber = 2 }
            });
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, 2, "RELEASING", new Dictionary<int, DateTime>
            {
                [1] = DateTime.UtcNow.AddDays(-1)
            }) { Format = "TV" });
        }

        [Test]
        public void automatic_single_season_uses_source_without_manual_range()
        {
            GivenAutomaticSeries();
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _service.Execute(new RefreshAnimeAiringCommand());
            var result = _service.Resolve(_owner, _episode);
            result.Managed.Should().BeTrue();
            result.Date.Should().BeBefore(DateTime.UtcNow);
            _episode.AirDateUtc.Should().BeAfter(DateTime.UtcNow);
        }

        [TestCase("ONA", 2, 30)]
        [TestCase("TV", 3, 30)]
        [TestCase("TV", 2, 99)]
        public void automatic_rejects_source_format_count_or_identity_mismatch(string format, int count, int mal)
        {
            GivenAutomaticSeries();
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, mal, count, "RELEASING", new Dictionary<int, DateTime>
            {
                [1] = DateTime.UtcNow.AddDays(-1)
            }) { Format = format });
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Managed.Should().BeTrue();
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
        }

        [Test]
        public void automatic_unknown_count_accepts_corroborated_partial_schedule_without_inventing_dates()
        {
            var episodes = GivenUnknownCountSeries(out var dates);
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, null, "RELEASING", dates) { Format = "TV" });

            _service.Execute(new RefreshAnimeAiringCommand());

            _service.Resolve(_owner, episodes[0]).Date.Should().Be(dates[1]);
            var confirmed = _service.Resolve(_owner, episodes[2]);
            confirmed.Managed.Should().BeTrue();
            confirmed.Date.Should().Be(dates[3]);
            episodes[2].AirDateUtc.Should().BeNull();
            var unknown = _service.Resolve(_owner, episodes[3]);
            unknown.Managed.Should().BeTrue();
            unknown.Date.Should().BeNull();
            episodes[3].AirDateUtc.Should().BeNull();
        }

        [TestCase("one_anchor")]
        [TestCase("contradiction")]
        [TestCase("same_day_anchors")]
        [TestCase("non_utc")]
        [TestCase("out_of_range")]
        [TestCase("gap")]
        [TestCase("finished")]
        [TestCase("reviewed")]
        public void unknown_count_rejects_insufficient_or_incompatible_evidence(string scenario)
        {
            var episodes = GivenUnknownCountSeries(out var dates);
            var status = "RELEASING";
            switch (scenario)
            {
                case "one_anchor":
                    episodes[1].AirDateUtc = null;
                    break;
                case "contradiction":
                    episodes[1].AirDateUtc = dates[2].AddDays(1);
                    break;
                case "same_day_anchors":
                    dates[2] = dates[1].AddMinutes(30);
                    episodes[1].AirDateUtc = dates[2];
                    break;
                case "non_utc":
                    dates[3] = DateTime.SpecifyKind(dates[3], DateTimeKind.Unspecified);
                    break;
                case "out_of_range":
                    dates[4] = dates[3].AddDays(7);
                    dates[5] = dates[4].AddDays(7);
                    break;
                case "gap":
                    dates.Remove(2);
                    break;
                case "finished":
                    status = "FINISHED";
                    break;
                case "reviewed":
                    _config.SetupGet(x => x.ReviewedAnimeAiringMappings).Returns("20:1:1:4:40:30");
                    break;
            }

            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, null, status, dates) { Format = "TV" });

            _service.Execute(new RefreshAnimeAiringCommand());

            foreach (var episode in episodes)
            {
                var result = _service.Resolve(_owner, episode);
                result.Managed.Should().BeTrue();
                result.Date.Should().BeNull();
            }
        }

        private List<Episode> GivenUnknownCountSeries(out Dictionary<int, DateTime> dates)
        {
            GivenAutomaticSeries();
            var now = DateTime.UtcNow.Date.AddHours(14);
            dates = new Dictionary<int, DateTime>
            {
                [1] = now.AddDays(-35),
                [2] = now.AddDays(-28),
                [3] = now.AddDays(7)
            };

            _episode.AirDateUtc = dates[1].AddMinutes(5);
            var episodes = new List<Episode>
            {
                _episode,
                new() { Id = 101, SeriesId = 10, TvdbId = 202, SeasonNumber = 1, EpisodeNumber = 2, AirDateUtc = dates[2] },
                new() { Id = 102, SeriesId = 10, TvdbId = 203, SeasonNumber = 1, EpisodeNumber = 3 },
                new() { Id = 103, SeriesId = 10, TvdbId = 204, SeasonNumber = 1, EpisodeNumber = 4 }
            };
            _episodes.Setup(x => x.GetEpisodeBySeries(10)).Returns(episodes);
            return episodes;
        }

        [Test]
        public void automatic_multiple_seasons_and_id_conflicts_never_guess()
        {
            GivenAutomaticSeries();
            _owner.Seasons.Add(new Season { SeasonNumber = 2 });
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _owner.Seasons.RemoveAt(2);
            _series.Setup(x => x.GetAllSeries()).Returns(new List<Series>
            {
                _owner,
                new() { Id = 11, TvdbId = 21, AniListIds = new HashSet<int> { 40 } }
            });
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _client.Verify(x => x.GetSchedule(It.IsAny<int>()), Times.Never);
        }

        [Test]
        public void complex_scope_publishes_all_parts_and_rechecks_source_set()
        {
            var now = DateTime.UtcNow;
            _config.SetupGet(x => x.ReviewedAnimeAiringMappings).Returns(string.Empty);
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns("20");
            _owner.Seasons = new List<Season> { new() { SeasonNumber = 1 } };
            var episodes = new List<Episode>();
            for (var i = 1; i <= 4; i++)
            {
                episodes.Add(new Episode { Id = 100 + i, TvdbId = 200 + i, SeriesId = 10, SeasonNumber = 1, EpisodeNumber = i, AirDateUtc = now.AddDays(-70 + (7 * i)) });
            }

            _episodes.Setup(x => x.GetEpisodeBySeries(10)).Returns(episodes);
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, 2, "FINISHED", new Dictionary<int, DateTime>
            {
                [1] = episodes[0].AirDateUtc.Value,
                [2] = episodes[1].AirDateUtc.Value
            }) { Format = "TV" });
            _client.Setup(x => x.GetSchedule(41)).Returns(new AniListAiringSchedule(41, 31, 2, "FINISHED", new Dictionary<int, DateTime>
            {
                [1] = episodes[2].AirDateUtc.Value,
                [2] = episodes[3].AirDateUtc.Value
            }) { Format = "TV" });

            _service.Execute(new RefreshAnimeAiringCommand());
            foreach (var episode in episodes)
            {
                _service.Resolve(_owner, episode).Date.Should().Be(episode.AirDateUtc);
            }

            _owner.AniListIds.Add(43);
            _owner.MalIds.Add(33);
            _client.Setup(x => x.GetSchedule(43)).Returns(new AniListAiringSchedule(43, 33, 1, "FINISHED", new Dictionary<int, DateTime>
            {
                [1] = now.AddDays(-40)
            }) { Format = "MOVIE" });
            _service.Handle(new ConfigSavedEvent());
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, episodes[0]).Date.Should().NotBeNull();

            var movieClaim = new Series { Id = 12, TvdbId = 22, MalIds = new HashSet<int> { 33 } };
            _series.Setup(x => x.GetAllSeries()).Returns(new List<Series> { _owner, movieClaim });
            _service.Handle(new SeriesAddedEvent(movieClaim));
            _service.Resolve(_owner, episodes[0]).Date.Should().BeNull();
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, episodes[0]).Date.Should().BeNull();
            _series.Setup(x => x.GetAllSeries()).Returns(new List<Series> { _owner });
            _service.Handle(new SeriesDeletedEvent(new List<Series> { movieClaim }, false, false));

            _owner.Seasons.Add(new Season { SeasonNumber = 2 });
            var placeholder = new Episode { Id = 110, TvdbId = 210, SeriesId = 10, SeasonNumber = 2, EpisodeNumber = 1 };
            episodes.Add(placeholder);
            _service.Handle(new ConfigSavedEvent());
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, episodes[0]).Date.Should().NotBeNull();
            _service.Resolve(_owner, placeholder).Managed.Should().BeTrue();
            _service.Resolve(_owner, placeholder).Date.Should().BeNull();

            _owner.AniListIds.Add(42);
            _service.Resolve(_owner, episodes[0]).Date.Should().BeNull();
            _owner.AniListIds.Remove(42);
            _service.Handle(new SeriesAddedEvent(new Series { Id = 11, TvdbId = 21, AniListIds = new HashSet<int> { 41 } }));
            _service.Resolve(_owner, episodes[0]).Date.Should().BeNull();
        }

        [Test]
        public void automatic_scope_changes_and_conflicting_addition_invalidate_evidence()
        {
            GivenAutomaticSeries();
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
            _service.Handle(new SeriesAddedEvent(new Series { Id = 11, TvdbId = 21, MalIds = new HashSet<int> { 30 } }));
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns(string.Empty);
            _service.Resolve(_owner, _episode).Managed.Should().BeFalse();
        }

        [Test]
        public void settings_save_does_not_resurrect_evidence_after_disable_and_reenable()
        {
            GivenAutomaticSeries();
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
            _config.SetupGet(x => x.EnableAnimeAiringIntegration).Returns(false);
            _service.Handle(new ConfigSavedEvent());
            _config.SetupGet(x => x.EnableAnimeAiringIntegration).Returns(true);
            _service.Handle(new ConfigSavedEvent());
            _service.Resolve(_owner, _episode).Managed.Should().BeTrue();
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
        }

        [Test]
        public void reviewed_ranges_take_precedence_over_automatic_scope()
        {
            GivenAutomaticSeries();
            _config.SetupGet(x => x.ReviewedAnimeAiringMappings).Returns("20:2:1:2:40:30");
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Managed.Should().BeFalse();
            _client.Verify(x => x.GetSchedule(It.IsAny<int>()), Times.Never);
        }

        [Test]
        public void library_wide_discovery_admits_relevant_anime_and_preserves_native_unqualified_series()
        {
            GivenAutomaticSeries();
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns("*");
            _episode.Monitored = true;
            var other = new Series { Id = 11, TvdbId = 21, Monitored = true, SeriesType = SeriesTypes.Anime };
            var native = new Episode { Id = 201, SeriesId = 11, TvdbId = 301, SeasonNumber = 1, EpisodeNumber = 1, AirDateUtc = DateTime.UtcNow };
            _series.Setup(x => x.GetAllSeries()).Returns(new List<Series> { _owner, other });

            _service.Resolve(_owner, _episode).Managed.Should().BeFalse();
            _service.Execute(new RefreshAnimeAiringCommand());

            _service.GetAutomaticAdmittedTvdbIds().Should().BeEquivalentTo(new[] { 20 });
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
            _service.Resolve(other, native).Managed.Should().BeFalse();
            _service.Resolve(other, native).OrNative(native).Should().Be(native.AirDateUtc);
            _episodes.Verify(x => x.GetEpisodeBySeries(11), Times.Never);
        }

        [Test]
        public void library_wide_discovery_accepts_confirmed_unknown_count_and_keeps_unscheduled_episode_tba()
        {
            var episodes = GivenUnknownCountSeries(out var dates);
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns("*");
            episodes[2].Monitored = true;
            episodes[3].Monitored = true;
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, null, "RELEASING", dates) { Format = "TV" });

            _service.Execute(new RefreshAnimeAiringCommand());

            _service.GetAutomaticAdmittedTvdbIds().Should().Contain(20);
            _service.Resolve(_owner, episodes[2]).Date.Should().Be(dates[3]);
            _service.Resolve(_owner, episodes[3]).Managed.Should().BeTrue();
            _service.Resolve(_owner, episodes[3]).Date.Should().BeNull();
            episodes[2].AirDateUtc.Should().BeNull();
            episodes[3].AirDateUtc.Should().BeNull();
        }

        [Test]
        public void library_wide_discovery_skips_complete_or_old_missing_titles()
        {
            GivenAutomaticSeries();
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns("*");
            _episode.Monitored = true;
            _episode.EpisodeFileId = 1;
            _service.Execute(new RefreshAnimeAiringCommand());
            _episode.EpisodeFileId = 0;
            _episode.AirDateUtc = DateTime.UtcNow.AddDays(-30);
            _service.Execute(new RefreshAnimeAiringCommand());

            _service.GetAutomaticAdmittedTvdbIds().Should().BeEmpty();
            _service.Resolve(_owner, _episode).Managed.Should().BeFalse();
            _client.Verify(x => x.GetSchedule(It.IsAny<int>()), Times.Never);
        }

        [Test]
        public void library_wide_admission_survives_failed_refresh_and_identity_invalidation()
        {
            GivenAutomaticSeries();
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns("*");
            _episode.Monitored = true;
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();

            _client.Setup(x => x.GetSchedule(40)).Throws(new InvalidDataException("Unavailable"));
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.GetAutomaticAdmittedTvdbIds().Should().Contain(20);
            _service.Resolve(_owner, _episode).Managed.Should().BeTrue();
            _service.Resolve(_owner, _episode).Date.Should().BeNull();

            GivenAutomaticSeries();
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns("*");
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.Resolve(_owner, _episode).Date.Should().NotBeNull();
            _service.Handle(new SeriesAddedEvent(new Series { Id = 11, TvdbId = 21, MalIds = new HashSet<int> { 30 } }));
            _service.Resolve(_owner, _episode).Managed.Should().BeTrue();
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns(string.Empty);
            _service.Resolve(_owner, _episode).Managed.Should().BeFalse();
        }

        [Test]
        public void library_wide_invalidation_preserves_unrelated_admitted_dates()
        {
            GivenAutomaticSeries();
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns("*");
            _episode.Monitored = true;
            var other = new Series
            {
                Id = 11, TvdbId = 21, Monitored = true, SeriesType = SeriesTypes.Anime,
                AniListIds = new HashSet<int> { 50 }, MalIds = new HashSet<int> { 60 },
                Seasons = new List<Season> { new() { SeasonNumber = 1 } }
            };
            var otherEpisode = new Episode
            {
                Id = 110, SeriesId = 11, TvdbId = 211, SeasonNumber = 1, EpisodeNumber = 1, Monitored = true
            };
            _series.Setup(x => x.GetAllSeries()).Returns(new List<Series> { _owner, other });
            _episodes.Setup(x => x.GetEpisodeBySeries(11)).Returns(new List<Episode> { otherEpisode });
            _client.Setup(x => x.GetSchedule(50)).Returns(new AniListAiringSchedule(50, 60, 1, "RELEASING",
                new Dictionary<int, DateTime> { [1] = DateTime.UtcNow.AddDays(-1) }) { Format = "TV" });
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.GetAutomaticAdmittedTvdbIds().Should().BeEquivalentTo(new[] { 20, 21 });

            _service.Handle(new SeriesUpdatedEvent(_owner));

            _service.Resolve(_owner, _episode).Managed.Should().BeTrue();
            _service.Resolve(_owner, _episode).Date.Should().BeNull();
            _service.Resolve(other, otherEpisode).Date.Should().NotBeNull();
        }

        [Test]
        public void library_wide_discovery_does_not_admit_empty_schedule()
        {
            GivenAutomaticSeries();
            _config.SetupGet(x => x.AutomaticAnimeAiringTvdbIds).Returns("*");
            _episode.Monitored = true;
            _client.Setup(x => x.GetSchedule(40)).Returns(new AniListAiringSchedule(40, 30, 2, "RELEASING", new Dictionary<int, DateTime>()) { Format = "TV" });
            _service.Execute(new RefreshAnimeAiringCommand());
            _service.GetAutomaticAdmittedTvdbIds().Should().BeEmpty();
            _service.Resolve(_owner, _episode).Managed.Should().BeFalse();
        }

        [TestCase("20;20")]
        [TestCase("*;20")]
        [TestCase("20;*")]
        [TestCase("0")]
        [TestCase("20;")]
        public void invalid_automatic_scope_is_not_guessed(string raw)
        {
            Assert.Throws<InvalidDataException>(() => ReviewedAnimeAiringService.ParseAutomaticScope(raw));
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
