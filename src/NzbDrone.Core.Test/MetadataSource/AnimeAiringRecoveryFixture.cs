using System;
using System.Collections.Generic;
using System.Linq;
using Moq;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.MetadataSource.AniList;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Queue;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Test.MetadataSource
{
    [TestFixture]
    public class AnimeAiringRecoveryFixture
    {
        private Mock<IConfigService> _config;
        private Mock<IAnimeAiringQueries> _queries;
        private Mock<IAnimeAiringResolver> _resolver;
        private Mock<ISeriesService> _series;
        private Mock<IEpisodeService> _episodes;
        private Mock<IQueueService> _queue;
        private Mock<IPendingReleaseService> _pending;
        private Mock<IManageCommandQueue> _commands;
        private Mock<ISearchForReleases> _search;
        private Mock<IProcessDownloadDecisions> _downloads;
        private AnimeAiringRecoveryService _subject;
        private Series _owner;
        private Episode _episode;
        private List<DownloadDecision> _decisions;
        private DateTime _now;

        [SetUp]
        public void Setup()
        {
            _now = DateTime.UtcNow;
            _owner = new Series { Id = 10, TvdbId = 20, SeriesType = SeriesTypes.Anime, Monitored = true, Runtime = 24 };
            _episode = new Episode { Id = 101, SeriesId = 10, SeasonNumber = 1, EpisodeNumber = 1, Monitored = true, AirDateUtc = _now.AddDays(7) };
            _decisions = new List<DownloadDecision>
            {
                new(new RemoteEpisode { Series = _owner, Episodes = new List<Episode> { _episode } })
            };
            _config = new Mock<IConfigService>();
            _config.SetupGet(c => c.EnableAnimeAiringIntegration).Returns(true);
            _config.SetupGet(c => c.EnableAnimeAiringRecoverySearch).Returns(true);
            _queries = new Mock<IAnimeAiringQueries>();
            _queries.Setup(q => q.RecoveryCandidates(It.IsAny<DateTime>())).Returns(new List<Episode> { _episode });
            _resolver = new Mock<IAnimeAiringResolver>();
            _resolver.Setup(r => r.Resolve(_owner, It.IsAny<Episode>())).Returns(new EffectiveAnimeAiringDate(true, _now.AddHours(-1)));
            _series = new Mock<ISeriesService>();
            _series.Setup(s => s.GetSeries(10)).Returns(_owner);
            _episodes = new Mock<IEpisodeService>();
            _episodes.Setup(e => e.GetEpisode(101)).Returns(_episode);
            _queue = new Mock<IQueueService>();
            _queue.Setup(q => q.GetQueue()).Returns(new List<NzbDrone.Core.Queue.Queue>());
            _pending = new Mock<IPendingReleaseService>();
            _pending.Setup(p => p.GetPendingRemoteEpisodes(10)).Returns(new List<RemoteEpisode>());
            _commands = new Mock<IManageCommandQueue>();
            _commands.Setup(c => c.All()).Returns(new List<CommandModel>());
            _search = new Mock<ISearchForReleases>();
            _search.Setup(s => s.EpisodeSearch(It.IsAny<Episode>(), false, false)).ReturnsAsync(_decisions);
            _downloads = new Mock<IProcessDownloadDecisions>();
            _downloads.Setup(d => d.ProcessDecisions(It.IsAny<List<DownloadDecision>>())).ReturnsAsync((ProcessedDecisions)null);
            _subject = new AnimeAiringRecoveryService(
                _config.Object,
                _queries.Object,
                _resolver.Object,
                _series.Object,
                _episodes.Object,
                _queue.Object,
                _pending.Object,
                _commands.Object,
                _search.Object,
                _downloads.Object,
                new CacheManager(),
                LogManager.GetCurrentClassLogger());
        }

        private void Execute() => _subject.Execute(new AnimeAiringRecoveryCommand());

        private void VerifyNoSearch()
        {
            _search.Verify(s => s.EpisodeSearch(It.IsAny<Episode>(), It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
            _downloads.Verify(d => d.ProcessDecisions(It.IsAny<List<DownloadDecision>>()), Times.Never);
        }

        [Test]
        public void uses_native_automatic_search_and_limits_retries_even_without_native_timestamp()
        {
            Execute();
            Execute();
            _search.Verify(s => s.EpisodeSearch(_episode, false, false), Times.Once);
            _downloads.Verify(d => d.ProcessDecisions(It.Is<List<DownloadDecision>>(v => v.SequenceEqual(_decisions))), Times.Once);
        }

        [TestCase(false, true)]
        [TestCase(true, false)]
        public void disabled_features_do_not_query_candidates(bool integration, bool recovery)
        {
            _config.SetupGet(c => c.EnableAnimeAiringIntegration).Returns(integration);
            _config.SetupGet(c => c.EnableAnimeAiringRecoverySearch).Returns(recovery);
            Execute();
            _queries.Verify(q => q.RecoveryCandidates(It.IsAny<DateTime>()), Times.Never);
            VerifyNoSearch();
        }

        [TestCase(1)]
        [TestCase(-5)]
        [TestCase(-49 * 60)]
        public void skips_future_currently_airing_and_old_episodes(int minutes)
        {
            _resolver.Setup(r => r.Resolve(_owner, _episode)).Returns(new EffectiveAnimeAiringDate(true, _now.AddMinutes(minutes)));
            Execute();
            VerifyNoSearch();
        }

        [TestCase(false)]
        [TestCase(true)]
        public void skips_unavailable_or_unmanaged_evidence(bool managed)
        {
            _resolver.Setup(r => r.Resolve(_owner, _episode)).Returns(new EffectiveAnimeAiringDate(managed, null));
            Execute();
            VerifyNoSearch();
        }

        [Test]
        public void skips_episode_already_eligible_by_tvdb()
        {
            _episode.AirDateUtc = _now.AddDays(-1);
            Execute();
            VerifyNoSearch();
        }

        [Test]
        public void skips_recent_native_search()
        {
            _episode.LastSearchTime = _now.AddMinutes(-30);
            Execute();
            VerifyNoSearch();
        }

        [Test]
        public void skips_download_queue_and_pending_release()
        {
            _queue.Setup(q => q.GetQueue()).Returns(new List<NzbDrone.Core.Queue.Queue> { new() { Episodes = new List<Episode> { _episode } } });
            Execute();
            VerifyNoSearch();
            _queue.Setup(q => q.GetQueue()).Returns(new List<NzbDrone.Core.Queue.Queue>());
            _pending.Setup(p => p.GetPendingRemoteEpisodes(10)).Returns(new List<RemoteEpisode> { new() { Episodes = new List<Episode> { _episode } } });
            Execute();
            VerifyNoSearch();
        }

        [Test]
        public void skips_active_native_search_commands()
        {
            _commands.Setup(c => c.All()).Returns(new List<CommandModel> { new() { Status = CommandStatus.Started, Body = new EpisodeSearchCommand(new List<int> { 101 }) } });
            Execute();
            VerifyNoSearch();
        }

        [Test]
        public void discards_decisions_if_configuration_changes_during_search()
        {
            _search.Setup(s => s.EpisodeSearch(_episode, false, false)).ReturnsAsync(() =>
            {
                _config.SetupGet(c => c.EnableAnimeAiringRecoverySearch).Returns(false);
                return _decisions;
            });
            Execute();
            _search.Verify(s => s.EpisodeSearch(_episode, false, false), Times.Once);
            _downloads.Verify(d => d.ProcessDecisions(It.IsAny<List<DownloadDecision>>()), Times.Never);
        }

        [Test]
        public void discards_decisions_if_episode_has_file_after_search()
        {
            _search.Setup(s => s.EpisodeSearch(_episode, false, false)).ReturnsAsync(() =>
            {
                _episode.EpisodeFileId = 22;
                return _decisions;
            });
            Execute();
            _downloads.Verify(d => d.ProcessDecisions(It.IsAny<List<DownloadDecision>>()), Times.Never);
        }

        [Test]
        public void uses_native_exclusive_command_queue()
        {
            Assert.That(new AnimeAiringRecoveryCommand().IsExclusive, Is.True);
        }

        [TestCase(CommandStatus.Queued)]
        [TestCase(CommandStatus.Started)]
        public void yields_to_rss_commands(CommandStatus status)
        {
            _commands.Setup(c => c.All()).Returns(new List<CommandModel> { new() { Status = status, Body = new RssSyncCommand() } });

            Execute();

            VerifyNoSearch();
        }

        [Test]
        public void discards_still_eligible_decisions_when_airing_date_changes()
        {
            _search.Setup(s => s.EpisodeSearch(_episode, false, false)).ReturnsAsync(() =>
            {
                _resolver.Setup(r => r.Resolve(_owner, _episode)).Returns(new EffectiveAnimeAiringDate(true, _now.AddHours(-2)));
                return _decisions;
            });

            Execute();

            _downloads.Verify(d => d.ProcessDecisions(It.IsAny<List<DownloadDecision>>()), Times.Never);
        }

        [Test]
        public void discards_decisions_when_episode_identity_changes()
        {
            _search.Setup(s => s.EpisodeSearch(_episode, false, false)).ReturnsAsync(() =>
            {
                _episode.EpisodeNumber = 2;
                return _decisions;
            });

            Execute();

            _downloads.Verify(d => d.ProcessDecisions(It.IsAny<List<DownloadDecision>>()), Times.Never);
        }

        [Test]
        public void discards_decisions_when_mapping_configuration_changes()
        {
            _search.Setup(s => s.EpisodeSearch(_episode, false, false)).ReturnsAsync(() =>
            {
                _config.SetupGet(c => c.AutomaticAnimeAiringTvdbIds).Returns("20");
                return _decisions;
            });

            Execute();

            _downloads.Verify(d => d.ProcessDecisions(It.IsAny<List<DownloadDecision>>()), Times.Never);
        }

        [Test]
        public void processes_only_the_target_episode_and_not_incidental_packs()
        {
            var unrelated = new Episode { Id = 102, SeriesId = 10, SeasonNumber = 1, EpisodeNumber = 2 };
            var target = _decisions.Single();
            _decisions.Add(new DownloadDecision(new RemoteEpisode { Series = _owner, Episodes = new List<Episode> { unrelated } }));
            _decisions.Add(new DownloadDecision(new RemoteEpisode { Series = _owner, Episodes = new List<Episode> { _episode, unrelated } }));

            Execute();

            _downloads.Verify(d => d.ProcessDecisions(It.Is<List<DownloadDecision>>(v => v.Count == 1 && v[0] == target)), Times.Once);
        }

        [Test]
        public void caps_searches_per_run()
        {
            var candidates = Enumerable.Range(101, 8).Select(id => new Episode
            {
                Id = id,
                SeriesId = 10,
                SeasonNumber = 1,
                EpisodeNumber = id - 100,
                Monitored = true,
                AirDateUtc = _now.AddDays(7)
            }).ToList();
            _queries.Setup(q => q.RecoveryCandidates(It.IsAny<DateTime>())).Returns(candidates);
            _episodes.Setup(e => e.GetEpisode(It.IsAny<int>())).Returns((int id) => candidates.Single(e => e.Id == id));
            Execute();
            _search.Verify(s => s.EpisodeSearch(It.IsAny<Episode>(), false, false), Times.Exactly(5));
        }
    }
}
