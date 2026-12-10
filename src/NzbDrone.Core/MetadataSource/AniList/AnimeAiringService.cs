using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Tv;
using NzbDrone.Core.Tv.Events;

namespace NzbDrone.Core.MetadataSource.AniList
{
    public sealed record AnimeAiringCandidate(int SeriesTvdbId, int AniListId, int MalId, int Season, int Count, IReadOnlyDictionary<int, DateTime> Dates);

    public interface IAnimeAiringService
    {
        AnimeAiringCandidate FindCandidate(Series series);
    }

    // Stage 1: candidate cache only. This service cannot modify episodes,
    // monitoring, release decisions or trigger searches.
    public class AnimeAiringService : IAnimeAiringService, IHandleAsync<EpisodeInfoRefreshedEvent>
    {
        private readonly IConfigService _config;
        private readonly IAniListAiringClient _client;
        private readonly ICached<AnimeAiringCandidate> _cache;
        private readonly Logger _logger;

        public AnimeAiringService(IConfigService config, IAniListAiringClient client, ICacheManager cacheManager, Logger logger)
        {
            _config = config;
            _client = client;
            _cache = cacheManager.GetCache<AnimeAiringCandidate>(typeof(AnimeAiringService));
            _logger = logger;
        }

        public void HandleAsync(EpisodeInfoRefreshedEvent message)
        {
            var series = message.Series;
            var key = series.Id.ToString(CultureInfo.InvariantCulture);
            _cache.Remove(key);
            if (!_config.EnableAnimeAiringIntegration || !Eligible(series))
            {
                return;
            }

            var episodes = message.Added.Concat(message.Updated).Where(e => e.SeasonNumber > 0).ToArray();
            if (episodes.Length == 0 || episodes.Any(e => e.SeriesId != series.Id || e.TvdbId <= 0) ||
                episodes.Select(e => e.TvdbId).Distinct().Count() != episodes.Length ||
                episodes.Select(e => e.SeasonNumber).Distinct().Count() != 1 ||
                !episodes.Select(e => e.EpisodeNumber).OrderBy(n => n).SequenceEqual(Enumerable.Range(1, episodes.Length)))
            {
                return;
            }

            try
            {
                var schedule = _client.GetSchedule(series.AniListIds.Single());
                if (schedule.Id != series.AniListIds.Single() || schedule.MalId != series.MalIds.Single() ||
                    schedule.EpisodeCount != episodes.Length || schedule.Dates.Count != episodes.Length ||
                    episodes.Any(e => !schedule.Dates.ContainsKey(e.EpisodeNumber)))
                {
                    return;
                }

                var byTvdb = episodes.ToDictionary(e => e.TvdbId, e => schedule.Dates[e.EpisodeNumber]);
                var candidate = new AnimeAiringCandidate(series.TvdbId, schedule.Id, schedule.MalId.Value, episodes[0].SeasonNumber, episodes.Length, new ReadOnlyDictionary<int, DateTime>(byTvdb));
                _cache.Set(key, candidate, TimeSpan.FromHours(1));
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpException or System.Net.WebException or System.Net.Http.HttpRequestException or TimeoutException or OperationCanceledException)
            {
                _logger.Debug("AniList airing candidate unavailable for series {0}", series.TvdbId);
            }
        }

        public AnimeAiringCandidate FindCandidate(Series series)
        {
            if (!_config.EnableAnimeAiringIntegration || !Eligible(series))
            {
                return null;
            }

            var candidate = _cache.Find(series.Id.ToString(CultureInfo.InvariantCulture));
            return candidate != null && candidate.SeriesTvdbId == series.TvdbId &&
                candidate.AniListId == series.AniListIds.Single() && candidate.MalId == series.MalIds.Single()
                ? candidate : null;
        }

        private static bool Eligible(Series series) =>
            series.SeriesType == SeriesTypes.Anime && series.Monitored && series.Id > 0 && series.TvdbId > 0 &&
            series.AniListIds?.Count == 1 && series.AniListIds.Single() > 0 &&
            series.MalIds?.Count == 1 && series.MalIds.Single() > 0;
    }
}
