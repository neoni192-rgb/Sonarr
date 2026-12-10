using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Messaging.Commands;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Tv;
using NzbDrone.Core.Tv.Events;

namespace NzbDrone.Core.MetadataSource.AniList
{
    public sealed record ReviewedAiringMapping(int TvdbId, int Season, int First, int Last, int AniListId, int MalId)
    {
        public bool Includes(Series series, Episode episode) => TvdbId == series.TvdbId &&
            Season == episode.SeasonNumber && episode.EpisodeNumber >= First && episode.EpisodeNumber <= Last;
    }

    public readonly record struct EffectiveAnimeAiringDate(bool Managed, DateTime? Date)
    {
        public DateTime? OrNative(Episode episode) => Managed ? Date : episode.AirDateUtc;
    }

    public interface IAnimeAiringResolver
    {
        EffectiveAnimeAiringDate Resolve(Series series, Episode episode);
    }

    public class RefreshAnimeAiringCommand : Command
    {
    }

    public class ReviewedAnimeAiringService : IAnimeAiringResolver, IExecute<RefreshAnimeAiringCommand>,
        IHandle<SeriesAddedEvent>, IHandle<SeriesImportedEvent>, IHandle<SeriesDeletedEvent>,
        IHandle<SeriesEditedEvent>, IHandle<SeriesBulkEditedEvent>, IHandle<SeriesUpdatedEvent>, IHandle<EpisodeInfoRefreshedEvent>
    {
        private const int MaxMappings = 100;
        private static readonly object RefreshLock = new();
        private static readonly object SnapshotLock = new();
        private static long _metadataRevision;
        private readonly IConfigService _config;
        private readonly ISeriesService _series;
        private readonly IEpisodeService _episodes;
        private readonly IAniListAiringClient _client;
        private readonly ICached<Snapshot> _cache;
        private readonly Logger _logger;

        private sealed record Entry(int SeriesId, int EpisodeId, int EpisodeTvdbId, ReviewedAiringMapping Mapping, DateTime? Date, DateTime ExpiresUtc);
        private sealed record Snapshot(string Configuration, IReadOnlyDictionary<(int, int, int), Entry> Entries);

        public ReviewedAnimeAiringService(IConfigService config, ISeriesService series, IEpisodeService episodes, IAniListAiringClient client, ICacheManager cacheManager, Logger logger)
        {
            _config = config;
            _series = series;
            _episodes = episodes;
            _client = client;
            _cache = cacheManager.GetCache<Snapshot>(typeof(ReviewedAnimeAiringService));
            _logger = logger;
        }

        // Each row describes an operator-reviewed, complete AniList part, numbered
        // from one. The target range can start anywhere in a regular TVDB season.
        public static IReadOnlyList<ReviewedAiringMapping> Parse(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return Array.Empty<ReviewedAiringMapping>();
            }

            if (raw.Length > 16384)
            {
                throw new InvalidDataException("Airing mapping limit exceeded");
            }

            var rows = raw.Split(';');
            if (rows.Length > MaxMappings)
            {
                throw new InvalidDataException("Airing mapping count exceeded");
            }

            var result = new List<ReviewedAiringMapping>();
            foreach (var row in rows)
            {
                var parts = row.Split(':');
                var values = new int[6];
                if (parts.Length != values.Length)
                {
                    throw new InvalidDataException("Invalid airing mapping");
                }

                for (var i = 0; i < parts.Length; i++)
                {
                    if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out values[i]) || values[i] <= 0)
                    {
                        throw new InvalidDataException("Invalid airing mapping identifier");
                    }
                }

                var mapping = new ReviewedAiringMapping(values[0], values[1], values[2], values[3], values[4], values[5]);
                if (mapping.Last < mapping.First || mapping.Last > 10000 || mapping.Last - mapping.First >= 1500 ||
                    result.Any(r => r.AniListId == mapping.AniListId || r.MalId == mapping.MalId ||
                        (r.TvdbId == mapping.TvdbId && r.Season == mapping.Season && r.First <= mapping.Last && mapping.First <= r.Last)))
                {
                    throw new InvalidDataException("Conflicting airing mapping");
                }

                result.Add(mapping);
            }

            return result.AsReadOnly();
        }

        public void Execute(RefreshAnimeAiringCommand message)
        {
            lock (RefreshLock)
            {
                Refresh();
            }
        }

        public void Handle(SeriesAddedEvent message) => InvalidateFor(new[] { message.Series });
        public void Handle(SeriesImportedEvent message) => InvalidateFor(null);
        public void Handle(SeriesDeletedEvent message) => InvalidateFor(message.Series);
        public void Handle(SeriesEditedEvent message) => InvalidateFor(new[] { message.OldSeries, message.Series });
        public void Handle(SeriesBulkEditedEvent message) => InvalidateFor(message.Series);
        public void Handle(SeriesUpdatedEvent message) => InvalidateFor(new[] { message.Series });
        public void Handle(EpisodeInfoRefreshedEvent message) => InvalidateFor(new[] { message.Series });

        // Events are synchronous, but never wait for the network refresh lock.
        // Any affected identity can invalidate the whole ownership snapshot.
        private void InvalidateFor(IEnumerable<Series> changed)
        {
            lock (SnapshotLock)
            {
                var raw = _config.ReviewedAnimeAiringMappings ?? string.Empty;
                var snapshot = _cache.Find("snapshot");

                try
                {
                    var mappings = Parse(raw);
                    if (changed != null && snapshot?.Configuration == raw &&
                        !changed.Any(series => mappings.Any(mapping => Claims(series, mapping))))
                    {
                        return;
                    }

                    if (changed != null && snapshot == null && mappings.Count > 0 &&
                        !changed.Any(series => mappings.Any(mapping => Claims(series, mapping))))
                    {
                        return;
                    }
                }
                catch (InvalidDataException)
                {
                    // A previously valid snapshot must not survive invalid configuration.
                }

                _metadataRevision++;
                _cache.Remove("snapshot");
            }
        }

        private static bool Claims(Series series, ReviewedAiringMapping mapping) =>
            series != null && (series.TvdbId == mapping.TvdbId ||
            series.AniListIds?.Contains(mapping.AniListId) == true ||
            series.MalIds?.Contains(mapping.MalId) == true);

        private void Refresh()
        {
            long revision;
            lock (SnapshotLock)
            {
                revision = _metadataRevision;
            }

            var raw = _config.ReviewedAnimeAiringMappings ?? string.Empty;
            if (!_config.EnableAnimeAiringIntegration)
            {
                _cache.Remove("snapshot");
                return;
            }

            IReadOnlyList<ReviewedAiringMapping> mappings;
            try
            {
                mappings = Parse(raw);
            }
            catch (InvalidDataException)
            {
                _cache.Remove("snapshot");
                _logger.Warn("Invalid reviewed anime airing mappings");
                return;
            }

            var entries = new Dictionary<(int, int, int), Entry>();
            var inventory = mappings.Count == 0 ? new List<Series>() : _series.GetAllSeries();
            foreach (var mapping in mappings)
            {
                var owners = inventory.Where(s => Claims(s, mapping)).ToArray();
                if (owners.Length != 1)
                {
                    continue;
                }

                var owner = owners[0];
                if (owner.TvdbId != mapping.TvdbId || owner.SeriesType != SeriesTypes.Anime || !owner.Monitored ||
                    owner.AniListIds?.Contains(mapping.AniListId) != true || owner.MalIds?.Contains(mapping.MalId) != true)
                {
                    continue;
                }

                var episodes = _episodes.GetEpisodeBySeries(owner.Id).Where(e => mapping.Includes(owner, e)).ToArray();
                var count = mapping.Last - mapping.First + 1;
                if (episodes.Length != count || episodes.Any(e => e.SeriesId != owner.Id || e.Id <= 0 || e.TvdbId <= 0) ||
                    episodes.Select(e => e.Id).Distinct().Count() != count || episodes.Select(e => e.TvdbId).Distinct().Count() != count ||
                    !episodes.Select(e => e.EpisodeNumber).OrderBy(n => n).SequenceEqual(Enumerable.Range(mapping.First, count)))
                {
                    continue;
                }

                try
                {
                    var schedule = _client.GetSchedule(mapping.AniListId);
                    var expires = schedule.FetchedAtUtc.AddHours(2);
                    if (schedule.Id != mapping.AniListId || schedule.MalId != mapping.MalId || schedule.EpisodeCount != count ||
                        schedule.Status is not ("RELEASING" or "FINISHED") || expires <= DateTime.UtcNow || schedule.FetchedAtUtc > DateTime.UtcNow)
                    {
                        continue;
                    }

                    foreach (var episode in episodes)
                    {
                        DateTime? date = schedule.Dates.TryGetValue(episode.EpisodeNumber - mapping.First + 1, out var stamp) &&
                            stamp.Kind == DateTimeKind.Utc ? stamp : null;
                        entries.Add((mapping.TvdbId, mapping.Season, episode.EpisodeNumber), new Entry(owner.Id, episode.Id, episode.TvdbId, mapping, date, expires));
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or HttpException or System.Net.WebException or System.Net.Http.HttpRequestException or TimeoutException or OperationCanceledException)
                {
                    _logger.Debug("Reviewed AniList schedule unavailable for series {0}", mapping.TvdbId);
                }
            }

            // An event during retrieval must not resurrect invalidated evidence.
            lock (SnapshotLock)
            {
                if (revision == _metadataRevision && _config.EnableAnimeAiringIntegration &&
                    raw == (_config.ReviewedAnimeAiringMappings ?? string.Empty))
                {
                    _cache.Set("snapshot", new Snapshot(raw, entries));
                }
            }
        }

        public EffectiveAnimeAiringDate Resolve(Series series, Episode episode)
        {
            if (!_config.EnableAnimeAiringIntegration || series.SeriesType != SeriesTypes.Anime || episode.SeasonNumber <= 0)
            {
                return default;
            }

            var raw = _config.ReviewedAnimeAiringMappings ?? string.Empty;
            IReadOnlyList<ReviewedAiringMapping> mappings;
            try
            {
                mappings = Parse(raw);
            }
            catch (InvalidDataException)
            {
                return new EffectiveAnimeAiringDate(true, null);
            }

            var mapping = mappings.SingleOrDefault(r => r.Includes(series, episode));
            if (mapping == null)
            {
                return default;
            }

            var snapshot = _cache.Find("snapshot");
            if (snapshot == null || snapshot.Configuration != raw || !series.Monitored ||
                series.AniListIds?.Contains(mapping.AniListId) != true || series.MalIds?.Contains(mapping.MalId) != true ||
                !snapshot.Entries.TryGetValue((series.TvdbId, episode.SeasonNumber, episode.EpisodeNumber), out var entry) ||
                entry.SeriesId != series.Id || episode.SeriesId != series.Id || entry.EpisodeId != episode.Id ||
                entry.EpisodeTvdbId != episode.TvdbId || entry.Mapping != mapping || entry.ExpiresUtc <= DateTime.UtcNow)
            {
                return new EffectiveAnimeAiringDate(true, null);
            }

            return new EffectiveAnimeAiringDate(true, entry.Date);
        }
    }
}
