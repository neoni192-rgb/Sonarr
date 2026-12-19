using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.MetadataSource.AniList;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Test.MetadataSource
{
    [TestFixture]
    public class AnimeAiringQueriesFixture
    {
        private Mock<IConfigService> _config;
        private Mock<ISeriesService> _series;
        private Mock<IEpisodeService> _episodes;
        private Mock<IAnimeAiringResolver> _resolver;
        private AnimeAiringQueries _subject;
        private Series _owner;
        private Episode _early;
        private Episode _future;
        private Episode _native;
        private DateTime _now;

        [SetUp]
        public void Setup()
        {
            _now = DateTime.UtcNow;
            _config = new Mock<IConfigService>();
            _config.SetupGet(c => c.EnableAnimeAiringIntegration).Returns(true);
            _config.SetupGet(c => c.ReviewedAnimeAiringMappings).Returns("20:2:1:2:40:30");
            _owner = new Series { Id = 10, TvdbId = 20, SeriesType = SeriesTypes.Anime, Monitored = true, QualityProfileId = 4, Runtime = 24 };
            _owner.Tags.Add(8);
            _early = new Episode { Id = 101, SeriesId = 10, SeasonNumber = 2, EpisodeNumber = 1, Monitored = true, AirDateUtc = _now.AddDays(7) };
            _future = new Episode { Id = 102, SeriesId = 10, SeasonNumber = 2, EpisodeNumber = 2, Monitored = true, AirDateUtc = _now.AddDays(-1) };
            _native = new Episode { Id = 103, SeriesId = 11, Monitored = true, AirDateUtc = _now };
            _series = new Mock<ISeriesService>();
            _series.Setup(s => s.GetAllSeries()).Returns(new List<Series> { _owner });
            _episodes = new Mock<IEpisodeService>();
            _episodes.Setup(s => s.GetEpisodeBySeries(10)).Returns(new List<Episode> { _early, _future });
            _episodes.Setup(s => s.EpisodesBetweenDates(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<bool>(), It.IsAny<bool>()))
                .Returns(new List<Episode> { _native, _future });
            _resolver = new Mock<IAnimeAiringResolver>();
            _resolver.Setup(r => r.Resolve(_owner, _early)).Returns(new EffectiveAnimeAiringDate(true, _now.AddDays(-1)));
            _resolver.Setup(r => r.Resolve(_owner, _future)).Returns(new EffectiveAnimeAiringDate(true, _now.AddDays(7)));
            _subject = new AnimeAiringQueries(_config.Object, _series.Object, _episodes.Object, _resolver.Object);
        }

        [Test]
        public void calendar_adds_earlier_date_outside_native_window_and_removes_shifted_date()
        {
            var result = _subject.Calendar(_now.AddDays(-2), _now.AddDays(1), false, false);
            result.Select(e => e.Id).Should().Equal(101, 103);
            result[0].AirDateUtc.Should().Be(_now.AddDays(-1));
            _early.AirDateUtc.Should().Be(_now.AddDays(7));
            result[0].Should().NotBeSameAs(_early);
        }

        [Test]
        public void calendar_does_not_fall_back_to_native_date_when_managed_evidence_is_missing()
        {
            _resolver.Setup(r => r.Resolve(_owner, _early)).Returns(new EffectiveAnimeAiringDate(true, null));
            _subject.Calendar(_now.AddDays(-2), _now.AddDays(1), false, true).Select(e => e.Id).Should().Equal(103);
        }

        [Test]
        public void disabled_integration_retains_native_results_and_does_not_scan_library()
        {
            _config.SetupGet(c => c.EnableAnimeAiringIntegration).Returns(false);
            _subject.Calendar(_now.AddDays(-2), _now.AddDays(1), false, true).Select(e => e.Id).Should().Equal(103, 102);
            _series.Verify(s => s.GetAllSeries(), Times.Never);
        }

        [Test]
        public void missing_search_uses_effective_date_in_both_directions()
        {
            var result = _subject.AdjustMissing(new List<Episode> { _future, _native }, new MissingEpisodeSearchCommand());
            result.Select(e => e.Id).Should().Equal(101, 103);
            _early.AirDateUtc.Should().Be(_now.AddDays(7));
        }

        [Test]
        public void global_missing_search_preserves_filters_and_runtime()
        {
            var command = new MissingEpisodeSearchCommand
            {
                SeriesIds = new List<int> { 10 },
                QualityProfileIds = new List<int> { 4 },
                SeriesType = new List<SeriesTypes> { SeriesTypes.Anime },
                SeriesTags = new HashSet<int> { 8 }
            };
            _subject.AdjustMissing(new List<Episode>(), command).Select(e => e.Id).Should().Equal(101);
            command.SeriesTags = new HashSet<int> { 9 };
            _subject.AdjustMissing(new List<Episode>(), command).Should().BeEmpty();
            command.SeriesTags = new HashSet<int> { 8 };
            _resolver.Setup(r => r.Resolve(_owner, _early)).Returns(new EffectiveAnimeAiringDate(true, _now.AddMinutes(-1)));
            _subject.AdjustMissing(new List<Episode>(), command).Should().BeEmpty();
        }

        [Test]
        public void wanted_passes_managed_dates_including_unavailable_to_native_paging()
        {
            var paging = new PagingSpec<Episode>();
            var tags = new HashSet<int> { 8 };
            _resolver.Setup(r => r.Resolve(_owner, _future)).Returns(new EffectiveAnimeAiringDate(true, null));
            _subject.Wanted(paging, false, tags);
            _episodes.Verify(e => e.EpisodesWithoutFilesUsingAiringDates(
                paging,
                false,
                tags,
                It.Is<IReadOnlyDictionary<int, DateTime?>>(dates => dates.Count == 2 && dates[101] == _now.AddDays(-1) && dates[102] == null)),
                Times.Once);
        }

        [Test]
        public void automatic_scope_participates_in_calendar_and_wanted_without_manual_ranges()
        {
            _config.SetupGet(c => c.ReviewedAnimeAiringMappings).Returns(string.Empty);
            _config.SetupGet(c => c.AutomaticAnimeAiringTvdbIds).Returns("20");
            _subject.Calendar(_now.AddDays(-2), _now.AddDays(1), false, false).Select(e => e.Id).Should().Equal(101, 103);
            var paging = new PagingSpec<Episode>();
            _subject.Wanted(paging, false);
            _episodes.Verify(e => e.EpisodesWithoutFilesUsingAiringDates(paging, false, null, It.IsAny<IReadOnlyDictionary<int, DateTime?>>()), Times.Once);
        }

        [Test]
        public void library_wide_scope_projects_only_admitted_series()
        {
            _config.SetupGet(c => c.ReviewedAnimeAiringMappings).Returns(string.Empty);
            _config.SetupGet(c => c.AutomaticAnimeAiringTvdbIds).Returns("*");
            _resolver.Setup(r => r.GetAutomaticAdmittedTvdbIds()).Returns(new HashSet<int>());
            _subject.Calendar(_now.AddDays(-2), _now.AddDays(1), false, false).Select(e => e.Id).Should().Equal(103, 102);
            _series.Verify(s => s.GetAllSeries(), Times.Never);

            _resolver.Setup(r => r.GetAutomaticAdmittedTvdbIds()).Returns(new HashSet<int> { 20 });
            _subject.Calendar(_now.AddDays(-2), _now.AddDays(1), false, false).Select(e => e.Id).Should().Equal(101, 103);
            var paging = new PagingSpec<Episode>();
            _subject.Wanted(paging, false);
            _episodes.Verify(e => e.EpisodesWithoutFilesUsingAiringDates(paging, false, null, It.IsAny<IReadOnlyDictionary<int, DateTime?>>()), Times.Once);
        }

        [Test]
        public void recovery_candidates_use_only_scoped_eligible_episodes()
        {
            _config.SetupGet(c => c.EnableAnimeAiringRecoverySearch).Returns(true);
            _subject.RecoveryCandidates(_now).Select(e => e.Id).Should().Equal(101);
            _early.LastSearchTime = _now.AddMinutes(-20);
            _subject.RecoveryCandidates(_now).Should().BeEmpty();
        }

        [Test]
        public void disabled_recovery_never_scans_inventory()
        {
            _subject.RecoveryCandidates(_now).Should().BeEmpty();
            _series.Verify(s => s.GetAllSeries(), Times.Never);
        }

        [Test]
        public void disabled_wanted_uses_native_paging_without_scanning()
        {
            var paging = new PagingSpec<Episode>();
            _config.SetupGet(c => c.EnableAnimeAiringIntegration).Returns(false);
            _subject.Wanted(paging, true);
            _episodes.Verify(e => e.EpisodesWithoutFiles(paging, true, null), Times.Once);
            _series.Verify(s => s.GetAllSeries(), Times.Never);
        }

        [Test]
        public void missing_search_respects_file_and_monitoring_state()
        {
            _early.EpisodeFileId = 1;
            _subject.AdjustMissing(new List<Episode>(), new MissingEpisodeSearchCommand(10)).Should().BeEmpty();
            _early.EpisodeFileId = 0;
            _early.Monitored = false;
            _subject.AdjustMissing(new List<Episode>(), new MissingEpisodeSearchCommand(10)).Should().BeEmpty();
        }
    }
}
