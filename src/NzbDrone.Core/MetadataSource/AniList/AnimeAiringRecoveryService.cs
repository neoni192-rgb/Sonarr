using System;
using System.Globalization;
using System.Linq;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.Pending;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Queue;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.MetadataSource.AniList
{
    public class AnimeAiringRecoveryCommand : Command
    {
    }

    // Runs through the native scheduled command queue, indexers and download decisions.
    public class AnimeAiringRecoveryService : IExecute<AnimeAiringRecoveryCommand>
    {
        private const int MaxSearches = 5;
        private static readonly TimeSpan RetryInterval = TimeSpan.FromHours(2);
        private static readonly object SearchLock = new();
        private readonly IConfigService _config;
        private readonly IAnimeAiringQueries _queries;
        private readonly IAnimeAiringResolver _resolver;
        private readonly ISeriesService _series;
        private readonly IEpisodeService _episodes;
        private readonly IQueueService _queue;
        private readonly IPendingReleaseService _pending;
        private readonly IManageCommandQueue _commands;
        private readonly ISearchForReleases _search;
        private readonly IProcessDownloadDecisions _downloads;
        private readonly ICached<bool> _attempts;
        private readonly Logger _logger;

        public AnimeAiringRecoveryService(IConfigService config,
                                          IAnimeAiringQueries queries,
                                          IAnimeAiringResolver resolver,
                                          ISeriesService series,
                                          IEpisodeService episodes,
                                          IQueueService queue,
                                          IPendingReleaseService pending,
                                          IManageCommandQueue commands,
                                          ISearchForReleases search,
                                          IProcessDownloadDecisions downloads,
                                          ICacheManager cacheManager,
                                          Logger logger)
        {
            _config = config;
            _queries = queries;
            _resolver = resolver;
            _series = series;
            _episodes = episodes;
            _queue = queue;
            _pending = pending;
            _commands = commands;
            _search = search;
            _downloads = downloads;
            _attempts = cacheManager.GetCache<bool>(typeof(AnimeAiringRecoveryService));
            _logger = logger;
        }

        internal static bool IsEligible(Series series, Episode episode, EffectiveAnimeAiringDate airing, DateTime now)
        {
            if (series == null || episode == null || !series.Monitored || series.SeriesType != SeriesTypes.Anime ||
                !episode.Monitored || episode.HasFile || episode.Id <= 0 || episode.SeriesId != series.Id ||
                episode.SeasonNumber <= 0 || !airing.Managed || airing.Date is not DateTime date || date.Kind != DateTimeKind.Utc)
            {
                return false;
            }

            var elapsed = now - date;
            var runtime = TimeSpan.FromMinutes(Math.Max(0, series.Runtime));
            return elapsed >= runtime && elapsed <= TimeSpan.FromHours(48) &&
                (!episode.AirDateUtc.HasValue || now - episode.AirDateUtc.Value < runtime);
        }

        private bool Enabled => _config.EnableAnimeAiringIntegration && _config.EnableAnimeAiringRecoverySearch;

        private bool OtherSearchActive() => _commands.All().Any(c =>
            (c.Status is CommandStatus.Queued or CommandStatus.Started) &&
            c.Body is EpisodeSearchCommand or MissingEpisodeSearchCommand or CutoffUnmetEpisodeSearchCommand or SeriesSearchCommand or SeasonSearchCommand);

        private bool AlreadyPending(Episode episode) =>
            _queue.GetQueue().Any(q => q.Episodes?.Any(e => e.Id == episode.Id) == true) ||
            _pending.GetPendingRemoteEpisodes(episode.SeriesId).Any(r => r.Episodes?.Any(e => e.Id == episode.Id) == true);

        private bool CanSearch(Series series, Episode episode, DateTime now) =>
            Enabled && IsEligible(series, episode, _resolver.Resolve(series, episode), now) && !AlreadyPending(episode);

        public void Execute(AnimeAiringRecoveryCommand message)
        {
            lock (SearchLock)
            {
                if (!Enabled || OtherSearchActive())
                {
                    return;
                }

                var searches = 0;
                foreach (var candidate in _queries.RecoveryCandidates(DateTime.UtcNow))
                {
                    if (searches >= MaxSearches || !Enabled || OtherSearchActive())
                    {
                        break;
                    }

                    var key = candidate.Id.ToString(CultureInfo.InvariantCulture);
                    if (_attempts.Find(key))
                    {
                        continue;
                    }

                    try
                    {
                        var episode = _episodes.GetEpisode(candidate.Id);
                        var series = _series.GetSeries(episode.SeriesId);
                        var now = DateTime.UtcNow;
                        if (!CanSearch(series, episode, now) ||
                            (episode.LastSearchTime.HasValue && now - episode.LastSearchTime.Value < RetryInterval))
                        {
                            continue;
                        }

                        // Limit failed/no-indexer attempts as well; native LastSearchTime
                        // remains authoritative across restarts when an indexer was searched.
                        _attempts.Set(key, true, RetryInterval);
                        searches++;
                        var decisions = _search.EpisodeSearch(episode, false, false).GetAwaiter().GetResult();

                        // A search may take time: do not hand stale decisions to the downloader.
                        episode = _episodes.GetEpisode(candidate.Id);
                        series = _series.GetSeries(episode.SeriesId);
                        if (!CanSearch(series, episode, DateTime.UtcNow) || OtherSearchActive())
                        {
                            continue;
                        }

                        _downloads.ProcessDecisions(decisions).GetAwaiter().GetResult();
                    }
                    catch (ModelNotFoundException)
                    {
                        // The series or episode was removed while this command was running.
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, "AniList recovery search failed for episode {0}", candidate.Id);
                    }
                }
            }
        }
    }
}
