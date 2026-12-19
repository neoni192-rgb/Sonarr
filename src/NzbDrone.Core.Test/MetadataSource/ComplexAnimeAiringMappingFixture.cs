using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.MetadataSource.AniList;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Test.MetadataSource
{
    [TestFixture]
    public class ComplexAnimeAiringMappingFixture
    {
        private DateTime _now;
        private Series _series;
        private List<Episode> _episodes;
        private List<AniListAiringSchedule> _schedules;

        [SetUp]
        public void Setup()
        {
            _now = DateTime.UtcNow.Date.AddHours(12);
            _series = new Series
            {
                Id = 10,
                TvdbId = 20,
                Monitored = true,
                SeriesType = SeriesTypes.Anime,
                AniListIds = new HashSet<int> { 41, 40 },
                MalIds = new HashSet<int> { 31, 30 },
                Seasons = new List<Season> { new() { SeasonNumber = 1 } }
            };
            _schedules = new List<AniListAiringSchedule>
            {
                Schedule(41, 31, -30, -23, -1),
                Schedule(40, 30, -100, -93, -86)
            };
            _episodes = Enumerable.Range(1, 6).Select(n => new Episode
            {
                Id = n + 100,
                TvdbId = n + 200,
                SeriesId = 10,
                SeasonNumber = 1,
                EpisodeNumber = n,
                AirDateUtc = n <= 3 ? _schedules[1].Dates[n] : _schedules[0].Dates[n - 3]
            }).ToList();
            _episodes[5].AirDateUtc = _now.AddDays(6);
        }

        private AniListAiringSchedule Schedule(int id, int mal, int first, int second, int third)
        {
            return new AniListAiringSchedule(id, mal, 3, "RELEASING", new Dictionary<int, DateTime>
            {
                [1] = _now.AddDays(first),
                [2] = _now.AddDays(second),
                [3] = _now.AddDays(third)
            }) { Format = "TV", FetchedAtUtc = _now.AddMinutes(-5) };
        }

        private IReadOnlyList<ReviewedAiringMapping> Match() => ComplexAnimeAiringMapping.Match(_series, _episodes, _schedules, _now);

        private IReadOnlyList<ReviewedAiringMapping> Match(out string rejection) => ComplexAnimeAiringMapping.Match(_series, _episodes, _schedules, _now, out rejection);

        [Test]
        public void uniquely_maps_split_cour_even_when_current_episode_is_shifted()
        {
            Match().Should().Equal(
                new ReviewedAiringMapping(20, 1, 1, 3, 40, 30),
                new ReviewedAiringMapping(20, 1, 4, 6, 41, 31));
            _episodes[5].AirDateUtc.Should().Be(_now.AddDays(6));
        }

        [Test]
        public void uniquely_maps_distinct_tvdb_seasons()
        {
            _series.Seasons.Add(new Season { SeasonNumber = 2 });
            foreach (var episode in _episodes.Skip(3))
            {
                episode.SeasonNumber = 2;
                episode.EpisodeNumber -= 3;
            }

            Match().Should().Equal(
                new ReviewedAiringMapping(20, 1, 1, 3, 40, 30),
                new ReviewedAiringMapping(20, 2, 1, 3, 41, 31));
        }

        [Test]
        public void refuses_ambiguous_historical_matches()
        {
            _episodes[3].AirDateUtc = _episodes[0].AirDateUtc;
            _episodes[4].AirDateUtc = _episodes[1].AirDateUtc;
            _episodes[5].AirDateUtc = _episodes[2].AirDateUtc;
            Match().Should().BeEmpty();
        }

        [Test]
        public void refuses_missing_historical_anchor()
        {
            _episodes[4].AirDateUtc = null;
            Match(out var rejection).Should().BeEmpty();
            new[] { "HISTORICAL_DATE_CONFLICT", "INSUFFICIENT_TVDB_HISTORY" }.Should().Contain(rejection.Split(' ')[0]);
        }

        [Test]
        public void refuses_conflicting_historical_day()
        {
            _episodes[2].AirDateUtc = _episodes[2].AirDateUtc.Value.AddDays(7);
            Match(out var rejection).Should().BeEmpty();
            rejection.Should().StartWith("HISTORICAL_DATE_CONFLICT AniList=40");
            rejection.Should().Contain("agreeingDays=2").And.Contain("first=S1E3");
        }

        [Test]
        public void refuses_missing_source_or_uncovered_episode()
        {
            var schedule = _schedules[0];
            _schedules.RemoveAt(0);
            Match().Should().BeEmpty();
            _schedules.Add(schedule);
            _episodes.RemoveAt(5);
            Match().Should().BeEmpty();
        }

        [Test]
        public void refuses_stale_or_non_tv_source()
        {
            var source = _schedules[0];
            _schedules[0] = source with { FetchedAtUtc = _now.AddHours(-3) };
            Match().Should().BeEmpty();
            _schedules[0] = source with { Format = "OVA" };
            Match().Should().BeEmpty();
        }

        [Test]
        public void refuses_duplicate_episode_identity()
        {
            _episodes[5].TvdbId = _episodes[4].TvdbId;
            Match().Should().BeEmpty();
        }

        [Test]
        public void ignores_confirmed_movie_without_losing_television_identity()
        {
            _series.AniListIds.Add(42);
            _series.MalIds.Add(32);
            _schedules.Add(new AniListAiringSchedule(42, 32, 1, "FINISHED", new Dictionary<int, DateTime>
            {
                [1] = _now.AddDays(-50)
            }) { Format = "MOVIE", FetchedAtUtc = _now.AddMinutes(-5) });

            Match().Should().Equal(
                new ReviewedAiringMapping(20, 1, 1, 3, 40, 30),
                new ReviewedAiringMapping(20, 1, 4, 6, 41, 31));

            _schedules[2] = _schedules[2] with { MalId = 999 };
            Match().Should().BeEmpty();
        }

        private Episode AddTrailingPlaceholder()
        {
            _series.Seasons.Add(new Season { SeasonNumber = 2 });
            var placeholder = new Episode { Id = 107, TvdbId = 207, SeriesId = 10, SeasonNumber = 2, EpisodeNumber = 1 };
            _episodes.Add(placeholder);
            return placeholder;
        }

        [Test]
        public void permits_only_a_single_undated_next_season_placeholder()
        {
            AddTrailingPlaceholder();
            Match().Should().Equal(
                new ReviewedAiringMapping(20, 1, 1, 3, 40, 30),
                new ReviewedAiringMapping(20, 1, 4, 6, 41, 31));
        }

        [Test]
        public void refuses_next_season_with_known_date_or_text_date()
        {
            var placeholder = AddTrailingPlaceholder();
            placeholder.AirDateUtc = _now.AddMonths(3);
            Match().Should().BeEmpty();
            placeholder.AirDateUtc = null;
            placeholder.AirDate = "2027-01-01";
            Match(out var rejection).Should().BeEmpty();
            rejection.Should().StartWith("UNCOVERED_EPISODES count=1").And.Contain("textDatePresent=True");
        }

        [Test]
        public void refuses_uncovered_episode_inside_existing_season()
        {
            var placeholder = AddTrailingPlaceholder();
            _series.Seasons.RemoveAt(1);
            placeholder.SeasonNumber = 1;
            placeholder.EpisodeNumber = 7;
            Match().Should().BeEmpty();
        }

        [Test]
        public void refuses_multiple_uncovered_episodes()
        {
            AddTrailingPlaceholder();
            _episodes.Add(new Episode { Id = 108, TvdbId = 208, SeriesId = 10, SeasonNumber = 2, EpisodeNumber = 2 });
            Match().Should().BeEmpty();
        }

        [Test]
        public void maps_two_full_tv_seasons_with_movie_and_undated_next_season()
        {
            var firstDates = Enumerable.Range(1, 24).ToDictionary(n => n, n => _now.AddDays(-600 + (7 * n)));
            var secondDates = Enumerable.Range(1, 14).ToDictionary(n => n, n => _now.AddDays(-300 + (7 * n)));
            _series.Seasons = new List<Season> { new() { SeasonNumber = 1 }, new() { SeasonNumber = 2 }, new() { SeasonNumber = 3 } };
            _series.AniListIds.Add(42);
            _series.MalIds.Add(32);
            _schedules = new List<AniListAiringSchedule>
            {
                new(40, 30, 24, "FINISHED", firstDates) { Format = "TV", FetchedAtUtc = _now },
                new(41, 31, 14, "FINISHED", secondDates) { Format = "TV", FetchedAtUtc = _now },
                new(42, 32, 1, "FINISHED", new Dictionary<int, DateTime> { [1] = _now.AddDays(-400) }) { Format = "MOVIE", FetchedAtUtc = _now }
            };
            _episodes = firstDates.Select(d => new Episode
            {
                Id = d.Key + 100, TvdbId = d.Key + 200, SeriesId = 10,
                SeasonNumber = 1, EpisodeNumber = d.Key, AirDateUtc = d.Value
            }).Concat(secondDates.Select(d => new Episode
            {
                Id = d.Key + 124, TvdbId = d.Key + 224, SeriesId = 10,
                SeasonNumber = 2, EpisodeNumber = d.Key, AirDateUtc = d.Value.AddMinutes(-6)
            })).ToList();
            _episodes.Add(new Episode { Id = 139, TvdbId = 239, SeriesId = 10, SeasonNumber = 3, EpisodeNumber = 1 });

            Match(out var rejection).Should().Equal(
                new ReviewedAiringMapping(20, 1, 1, 24, 40, 30),
                new ReviewedAiringMapping(20, 2, 1, 14, 41, 31));
            rejection.Should().BeNull();
            _episodes.Last().AirDateUtc.Should().BeNull();

            // A genuine historical day disagreement must still fail closed,
            // even when all other episodes and source identities agree.
            _episodes[23].AirDateUtc = firstDates[24].AddDays(1);
            Match(out rejection).Should().BeEmpty();
            rejection.Should().StartWith("HISTORICAL_DATE_CONFLICT AniList=40");
            rejection.Should().Contain("agreeingDays=23").And.Contain("first=S1E24");
        }

        [Test]
        public void identity_is_order_independent_but_changes_with_source_set()
        {
            var identity = ComplexAnimeAiringMapping.Identity(_series);
            _series.AniListIds = new HashSet<int> { 40, 41 };
            ComplexAnimeAiringMapping.Identity(_series).Should().Be(identity);
            _series.AniListIds = new HashSet<int> { 40, 42 };
            ComplexAnimeAiringMapping.Identity(_series).Should().NotBe(identity);
        }
    }
}
