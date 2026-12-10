using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Moq;
using NLog;
using NUnit.Framework;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Releases;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Test.DecisionEngineTests
{
    [TestFixture]
    [NonParallelizable]
    public class AnimeAiringOverlayFixture
    {
        private string _directory;
        private string _path;
        private string _oldPath;
        private string _oldScope;
        private DateTimeOffset _now;

        [SetUp]
        public void Setup()
        {
            _directory = Path.Combine(Path.GetTempPath(), "sonarr-airing-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_directory);
            _path = Path.Combine(_directory, "schedule.json");
            _oldPath = Environment.GetEnvironmentVariable("SONARR_ANILIST_AIRING_FILE");
            _oldScope = Environment.GetEnvironmentVariable("SONARR_ANILIST_MANAGED_SEASONS");
            Environment.SetEnvironmentVariable("SONARR_ANILIST_AIRING_FILE", _path);
            Environment.SetEnvironmentVariable("SONARR_ANILIST_MANAGED_SEASONS", "101:2");
            _now = DateTimeOffset.UtcNow;
        }

        [TearDown]
        public void Teardown()
        {
            Environment.SetEnvironmentVariable("SONARR_ANILIST_AIRING_FILE", _oldPath);
            Environment.SetEnvironmentVariable("SONARR_ANILIST_MANAGED_SEASONS", _oldScope);
            Directory.Delete(_directory, true);
        }

        private object Entry(int id, int number, DateTimeOffset date) => new
        {
            seriesTvdbId = 101,
            episodeTvdbId = id,
            season = 2,
            episode = number,
            airingAtUtc = date
        };

        private void Snapshot(DateTimeOffset generated, DateTimeOffset expires, params object[] rows)
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(new
            {
                version = 1,
                generatedAtUtc = generated,
                expiresAtUtc = expires,
                episodes = rows
            }));
        }

        private void Current(params object[] rows) => Snapshot(_now.AddMinutes(-5), _now.AddHours(1), rows);

        private RemoteEpisode Candidate(SeriesTypes type = SeriesTypes.Anime, int tvdb = 101)
        {
            return new RemoteEpisode
            {
                Series = new Series { SeriesType = type, TvdbId = tvdb, Tags = new HashSet<int>() },
                Episodes = new List<Episode>
                {
                    new() { TvdbId = 201, SeasonNumber = 2, EpisodeNumber = 11, AirDateUtc = _now.UtcDateTime.AddDays(7) }
                },
                Release = new ReleaseInfo { PublishDate = _now.UtcDateTime.AddMinutes(-10) }
            };
        }

        private AirDateSpecification Specification(int grace = 0, bool restriction = true)
        {
            var profiles = new Mock<IReleaseProfileService>();
            profiles.Setup(s => s.EnabledForTags(It.IsAny<HashSet<int>>(), It.IsAny<int>()))
                .Returns(new List<ReleaseProfile>
                {
                    new() { AirDateRestriction = restriction, AirDateGracePeriod = grace }
                });
            return new AirDateSpecification(Mock.Of<ITermMatcherService>(), profiles.Object, LogManager.GetCurrentClassLogger());
        }

        [Test]
        public void accepts_after_anilist_even_when_tvdb_is_next_week()
        {
            Current(Entry(201, 11, _now.AddHours(-2)));
            Specification().IsSatisfiedBy(Candidate(), new()).Accepted.Should().BeTrue();
        }

        [Test]
        public void rejects_before_anilist_even_with_negative_grace()
        {
            Current(Entry(201, 11, _now.AddHours(2)));
            Specification(-168).IsSatisfiedBy(Candidate(), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void rejects_old_publication_even_after_airing()
        {
            Current(Entry(201, 11, _now.AddMinutes(-1)));
            Specification().IsSatisfiedBy(Candidate(), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void rejects_future_publication_timestamp()
        {
            Current(Entry(201, 11, _now.AddDays(-1)));
            var candidate = Candidate();
            candidate.Release.PublishDate = _now.UtcDateTime.AddHours(1);
            Specification().IsSatisfiedBy(candidate, new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void rejects_missing_episode_identity()
        {
            Current(Entry(202, 11, _now.AddDays(-1)));
            Specification().IsSatisfiedBy(Candidate(), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void rejects_expired_snapshot()
        {
            Snapshot(_now.AddHours(-3), _now.AddHours(-1), Entry(201, 11, _now.AddDays(-1)));
            Specification().IsSatisfiedBy(Candidate(), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void rejects_duplicate_ordinal()
        {
            Current(Entry(201, 11, _now.AddDays(-1)), Entry(202, 11, _now.AddDays(-1)));
            Specification().IsSatisfiedBy(Candidate(), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void rejects_missing_snapshot_when_managed_even_without_native_restriction()
        {
            Specification(restriction: false).IsSatisfiedBy(Candidate(), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void standard_series_keeps_native_date()
        {
            Current(Entry(201, 11, _now.AddDays(-1)));
            Specification().IsSatisfiedBy(Candidate(SeriesTypes.Standard), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void unmanaged_anime_keeps_native_date()
        {
            Current(Entry(201, 11, _now.AddDays(-1)));
            Specification().IsSatisfiedBy(Candidate(tvdb: 102), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void rejects_multi_episode_release_if_any_episode_has_not_aired()
        {
            Current(Entry(201, 11, _now.AddDays(-1)), Entry(202, 12, _now.AddDays(1)));
            var candidate = Candidate();
            candidate.Episodes.Add(new Episode { TvdbId = 202, SeasonNumber = 2, EpisodeNumber = 12 });
            Specification().IsSatisfiedBy(candidate, new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void honors_positive_native_grace()
        {
            Current(Entry(201, 11, _now.AddMinutes(-30)));
            Specification(1).IsSatisfiedBy(Candidate(), new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void other_season_in_managed_series_keeps_native_date()
        {
            Current(Entry(201, 11, _now.AddDays(-1)));
            var candidate = Candidate();
            candidate.Episodes.First().SeasonNumber = 1;
            candidate.Episodes.First().AirDateUtc = _now.UtcDateTime.AddDays(-2);
            Specification().IsSatisfiedBy(candidate, new()).Accepted.Should().BeTrue();
        }

        [Test]
        public void mixed_release_preserves_native_gate_for_unmanaged_episode()
        {
            Current(Entry(201, 11, _now.AddDays(-1)));
            var candidate = Candidate();
            candidate.Episodes.Add(new Episode
            {
                TvdbId = 301,
                SeasonNumber = 3,
                EpisodeNumber = 1,
                AirDateUtc = _now.UtcDateTime.AddDays(1)
            });
            Specification().IsSatisfiedBy(candidate, new()).Accepted.Should().BeFalse();
        }

        private FullSeasonSpecification FullSeasonGate()
        {
            var profiles = new Mock<IReleaseProfileService>();
            profiles.Setup(s => s.EnabledForTags(It.IsAny<HashSet<int>>(), It.IsAny<int>()))
                .Returns(new List<ReleaseProfile>());
            return new FullSeasonSpecification(profiles.Object, LogManager.GetCurrentClassLogger());
        }

        [Test]
        public void full_season_after_anilist_ignores_later_tvdb_date()
        {
            Current(Entry(201, 11, _now.AddDays(-1)));
            var candidate = Candidate();
            candidate.ParsedEpisodeInfo = new ParsedEpisodeInfo { FullSeason = true };
            FullSeasonGate().IsSatisfiedBy(candidate, new()).Accepted.Should().BeTrue();
        }

        [Test]
        public void full_season_rejects_if_anilist_episode_is_future()
        {
            Current(Entry(201, 11, _now.AddDays(1)));
            var candidate = Candidate();
            candidate.ParsedEpisodeInfo = new ParsedEpisodeInfo { FullSeason = true };
            FullSeasonGate().IsSatisfiedBy(candidate, new()).Accepted.Should().BeFalse();
        }

        [Test]
        public void disabled_overlay_keeps_native_date()
        {
            Environment.SetEnvironmentVariable("SONARR_ANILIST_AIRING_FILE", null);
            Environment.SetEnvironmentVariable("SONARR_ANILIST_MANAGED_SEASONS", null);
            Current(Entry(201, 11, _now.AddDays(-1)));
            Specification().IsSatisfiedBy(Candidate(), new()).Accepted.Should().BeFalse();
        }
    }
}
