using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.IndexerSearch;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.MetadataSource.AniList
{
    public interface IAnimeAiringQueries
    {
        List<Episode> Calendar(DateTime start, DateTime end, bool includeUnmonitored, bool includeSpecials);
        List<Episode> AdjustMissing(List<Episode> native, MissingEpisodeSearchCommand command);
        List<Episode> RecoveryCandidates(DateTime now);
        PagingSpec<Episode> Wanted(PagingSpec<Episode> pagingSpec, bool includeSpecials, HashSet<int> seriesTags = null);
    }

    // Read projections only: never write the effective date into the TVDB record.
    public class AnimeAiringQueries : IAnimeAiringQueries
    {
        private readonly IConfigService _config;
        private readonly ISeriesService _series;
        private readonly IEpisodeService _episodes;
        private readonly IAnimeAiringResolver _resolver;

        public AnimeAiringQueries(IConfigService config, ISeriesService series, IEpisodeService episodes, IAnimeAiringResolver resolver)
        {
            _config = config;
            _series = series;
            _episodes = episodes;
            _resolver = resolver;
        }

        public List<Episode> Calendar(DateTime start, DateTime end, bool includeUnmonitored, bool includeSpecials)
        {
            var native = _episodes.EpisodesBetweenDates(start, end, includeUnmonitored, includeSpecials);
            var scope = GetScope();
            if (scope.Count == 0)
            {
                return native;
            }

            var startUtc = start.ToUniversalTime();
            var endUtc = end.ToUniversalTime();
            var result = Unmanaged(native, scope);
            foreach (var series in scope.Values)
            {
                if (!includeUnmonitored && !series.Monitored)
                {
                    continue;
                }

                foreach (var episode in _episodes.GetEpisodeBySeries(series.Id))
                {
                    if ((!includeSpecials && episode.SeasonNumber == 0) || (!includeUnmonitored && !episode.Monitored))
                    {
                        continue;
                    }

                    var airing = _resolver.Resolve(series, episode);
                    if (airing.Managed && airing.Date is DateTime date && date >= startUtc && date <= endUtc)
                    {
                        result[episode.Id] = episode.WithCalendarAirDate(date);
                    }
                }
            }

            return result.Values.OrderBy(e => e.AirDateUtc).ThenBy(e => e.Id).ToList();
        }

        public List<Episode> AdjustMissing(List<Episode> native, MissingEpisodeSearchCommand command)
        {
            var scope = GetScope();
            if (scope.Count == 0)
            {
                return native;
            }

            var result = Unmanaged(native, scope);
            var now = DateTime.UtcNow;
            foreach (var series in scope.Values)
            {
                if (command.SeriesId.HasValue)
                {
                    if (series.Id != command.SeriesId.Value)
                    {
                        continue;
                    }
                }
                else if ((command.SeriesIds?.Any() == true && !command.SeriesIds.Contains(series.Id)) ||
                    (command.QualityProfileIds?.Any() == true && !command.QualityProfileIds.Contains(series.QualityProfileId)) ||
                    (command.SeriesType?.Any() == true && !command.SeriesType.Contains(series.SeriesType)) ||
                    (command.SeriesTags?.Count > 0 && !series.Tags.Overlaps(command.SeriesTags)))
                {
                    continue;
                }

                foreach (var episode in _episodes.GetEpisodeBySeries(series.Id))
                {
                    var monitored = command.SeriesId.HasValue ? episode.Monitored : episode.Monitored && series.Monitored;
                    if (episode.HasFile || monitored != command.Monitored)
                    {
                        continue;
                    }

                    var airing = _resolver.Resolve(series, episode);
                    if (!airing.Managed || airing.Date is not DateTime date)
                    {
                        continue;
                    }

                    // Match native per-series cutoff and native global missing-list
                    // runtime allowance, without modifying search or import records.
                    var elapsed = now - date;
                    if (command.SeriesId.HasValue ? elapsed > TimeSpan.Zero :
                        elapsed >= TimeSpan.FromMinutes(Math.Max(0, series.Runtime)))
                    {
                        result[episode.Id] = episode;
                    }
                }
            }

            return result.Values.OrderBy(e => e.Id).ToList();
        }

        public List<Episode> RecoveryCandidates(DateTime now)
        {
            if (!_config.EnableAnimeAiringIntegration || !_config.EnableAnimeAiringRecoverySearch)
            {
                return new List<Episode>();
            }

            return GetScope().Values.Where(series => series.Monitored)
                .SelectMany(series => _episodes.GetEpisodeBySeries(series.Id)
                    .Where(episode => AnimeAiringRecoveryService.IsEligible(series, episode, _resolver.Resolve(series, episode), now) &&
                        (!episode.LastSearchTime.HasValue || now - episode.LastSearchTime.Value >= TimeSpan.FromHours(2))))
                .OrderBy(episode => episode.LastSearchTime ?? DateTime.MinValue)
                .ThenBy(episode => episode.Id)
                .ToList();
        }

        public PagingSpec<Episode> Wanted(PagingSpec<Episode> pagingSpec, bool includeSpecials, HashSet<int> seriesTags = null)
        {
            var dates = new Dictionary<int, DateTime?>();
            foreach (var series in GetScope().Values)
            {
                foreach (var episode in _episodes.GetEpisodeBySeries(series.Id))
                {
                    var airing = _resolver.Resolve(series, episode);
                    if (airing.Managed)
                    {
                        dates.Add(episode.Id, airing.Date);
                    }
                }
            }

            return dates.Count == 0
                ? _episodes.EpisodesWithoutFiles(pagingSpec, includeSpecials, seriesTags)
                : _episodes.EpisodesWithoutFilesUsingAiringDates(pagingSpec, includeSpecials, seriesTags, dates);
        }

        private Dictionary<int, Episode> Unmanaged(List<Episode> native, Dictionary<int, Series> scope)
        {
            return native.Where(e => !scope.TryGetValue(e.SeriesId, out var series) ||
                !_resolver.Resolve(series, e).Managed).ToDictionary(e => e.Id);
        }

        private Dictionary<int, Series> GetScope()
        {
            if (!_config.EnableAnimeAiringIntegration)
            {
                return new Dictionary<int, Series>();
            }

            IReadOnlyList<ReviewedAiringMapping> mappings;
            IReadOnlySet<int> automatic;
            try
            {
                mappings = ReviewedAnimeAiringService.Parse(_config.ReviewedAnimeAiringMappings);
                automatic = ReviewedAnimeAiringService.ParseAutomaticScope(_config.AutomaticAnimeAiringTvdbIds);
            }
            catch (InvalidDataException)
            {
                // Invalid config is fail-closed in the resolver. Do not retain
                // misleading native dates for the affected regular anime.
                return _series.GetAllSeries().Where(s => s.SeriesType == SeriesTypes.Anime).ToDictionary(s => s.Id);
            }

            if (mappings.Count == 0 && automatic.Count == 0)
            {
                return new Dictionary<int, Series>();
            }

            var tvdbIds = mappings.Select(m => m.TvdbId).Concat(automatic).ToHashSet();
            if (tvdbIds.Remove(ReviewedAnimeAiringService.AllAutomaticSeries))
            {
                tvdbIds.UnionWith(_resolver.GetAutomaticAdmittedTvdbIds());
            }

            if (tvdbIds.Count == 0)
            {
                return new Dictionary<int, Series>();
            }

            return _series.GetAllSeries().Where(s => s.SeriesType == SeriesTypes.Anime &&
                tvdbIds.Contains(s.TvdbId)).ToDictionary(s => s.Id);
        }
    }
}
