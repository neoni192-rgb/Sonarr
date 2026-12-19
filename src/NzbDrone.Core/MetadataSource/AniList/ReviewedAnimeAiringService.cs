using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Configuration.Events;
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
        IReadOnlySet<int> GetAutomaticAdmittedTvdbIds();
    }

    public class RefreshAnimeAiringCommand : Command
    {
    }

    public class ReviewedAnimeAiringService : IAnimeAiringResolver, IExecute<RefreshAnimeAiringCommand>,
        IHandle<SeriesAddedEvent>, IHandle<SeriesImportedEvent>, IHandle<SeriesDeletedEvent>,
        IHandle<SeriesEditedEvent>, IHandle<SeriesBulkEditedEvent>, IHandle<SeriesUpdatedEvent>, IHandle<EpisodeInfoRefreshedEvent>,
        IHandle<ConfigSavedEvent>
    {
        private const int MaxMappings = 100;

        // Zero is an internal marker only; it cannot be entered as a TVDB ID.
        internal const int AllAutomaticSeries = 0;
        private static readonly object RefreshLock = new();
        private static readonly object SnapshotLock = new();
        private static long _metadataRevision;
        private readonly IConfigService _config;
        private readonly ISeriesService _series;
        private readonly IEpisodeService _episodes;
        private readonly IAniListAiringClient _client;
        private readonly ICached<Snapshot> _cache;
        private readonly Logger _logger;

        private sealed record Entry(int SeriesId, int EpisodeId, int EpisodeTvdbId, ReviewedAiringMapping Mapping, DateTime? Date, DateTime ExpiresUtc, string ComplexIdentity = null);
        private sealed record Snapshot(string Configuration, string AutomaticScope, IReadOnlyDictionary<(int, int, int), Entry> Entries, IReadOnlySet<int> AutomaticAniListIds, IReadOnlySet<int> AutomaticMalIds, IReadOnlySet<int> AutomaticAdmittedTvdbIds);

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

        // A standalone "*" opts into library-wide automatic discovery.
        // Explicit IDs retain the original strict pilot semantics.
        public static IReadOnlySet<int> ParseAutomaticScope(string raw)
        {
            var ids = new HashSet<int>();
            if (string.IsNullOrWhiteSpace(raw))
            {
                return ids;
            }

            if (raw == "*")
            {
                ids.Add(AllAutomaticSeries);
                return ids;
            }

            var parts = raw.Split(';');
            if (raw.Length > 1200 || parts.Length > MaxMappings)
            {
                throw new InvalidDataException("Automatic anime airing scope limit exceeded");
            }

            foreach (var part in parts)
            {
                if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 || !ids.Add(id))
                {
                    throw new InvalidDataException("Invalid automatic anime airing series ID");
                }
            }

            return ids;
        }

        private static bool HasSingleSeasonIdentity(Series series) =>
            series.Id > 0 && series.TvdbId > 0 && series.SeriesType == SeriesTypes.Anime && series.Monitored &&
            series.Status != SeriesStatusType.Deleted &&
            series.AniListIds?.Count == 1 && series.AniListIds.Single() > 0 &&
            series.MalIds?.Count == 1 && series.MalIds.Single() > 0 &&
            series.Seasons?.Where(s => s.SeasonNumber > 0).Select(s => s.SeasonNumber).SequenceEqual(new[] { 1 }) == true;

        private static ReviewedAiringMapping TryAutomaticMapping(Series series, IReadOnlyCollection<Episode> episodes)
        {
            if (!HasSingleSeasonIdentity(series))
            {
                return null;
            }

            var regular = episodes.Where(e => e.SeasonNumber > 0).ToArray();
            if (regular.Length == 0 || regular.Length > 1500 || regular.Any(e => e.SeasonNumber != 1 || e.SeriesId != series.Id ||
                    e.Id <= 0 || e.TvdbId <= 0) ||
                regular.Select(e => e.Id).Distinct().Count() != regular.Length ||
                regular.Select(e => e.TvdbId).Distinct().Count() != regular.Length ||
                !regular.Select(e => e.EpisodeNumber).OrderBy(n => n).SequenceEqual(Enumerable.Range(1, regular.Length)))
            {
                return null;
            }

            return new ReviewedAiringMapping(series.TvdbId, 1, 1, regular.Length, series.AniListIds.Single(), series.MalIds.Single());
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
        public void Handle(ConfigSavedEvent message) => InvalidateFor(null);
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
                    var autoRaw = _config.AutomaticAnimeAiringTvdbIds ?? string.Empty;
                    var automatic = ParseAutomaticScope(autoRaw);
                    var knownMappings = mappings.Concat(snapshot?.Entries.Values.Select(e => e.Mapping) ?? Enumerable.Empty<ReviewedAiringMapping>()).Distinct().ToArray();
                    var allAutomatic = automatic.Contains(AllAutomaticSeries);
                    var affected = changed == null || changed.Any(series => series != null &&
                        (automatic.Contains(series.TvdbId) ||
                            (allAutomatic && snapshot?.AutomaticAdmittedTvdbIds.Contains(series.TvdbId) == true) ||
                            knownMappings.Any(mapping => Claims(series, mapping)) ||
                            (snapshot != null && (series.AniListIds?.Overlaps(snapshot.AutomaticAniListIds) == true ||
                                series.MalIds?.Overlaps(snapshot.AutomaticMalIds) == true))));

                    if (!affected && ((snapshot?.Configuration == raw && snapshot.AutomaticScope == autoRaw) ||
                        (snapshot == null && (mappings.Count > 0 || automatic.Count > 0))))
                    {
                        // An in-flight automatic mapping may not be in the old snapshot yet.
                        if (automatic.Count > 0)
                        {
                            _metadataRevision++;
                        }

                        return;
                    }

                    // Do not silently fall back to stale native dates for an already
                    // admitted library-wide series when its evidence is invalidated.
                    if (_config.EnableAnimeAiringIntegration && allAutomatic &&
                        snapshot?.Configuration == raw && snapshot.AutomaticScope == autoRaw)
                    {
                        _metadataRevision++;
                        var changedSeries = changed?.Where(series => series != null).ToArray();
                        var unrepresentedClaim = changedSeries?.Any(series =>
                            series.AniListIds?.Any(id => snapshot.AutomaticAniListIds.Contains(id) &&
                                !knownMappings.Any(m => m.AniListId == id)) == true ||
                            series.MalIds?.Any(id => snapshot.AutomaticMalIds.Contains(id) &&
                                !knownMappings.Any(m => m.MalId == id)) == true) == true;
                        var surviving = new Dictionary<(int, int, int), Entry>();
                        if (changedSeries != null && !unrepresentedClaim)
                        {
                            // A normal series refresh need not invalidate unrelated
                            // admitted series. Unrepresented movie claims and bulk
                            // changes remain conservatively global.
                            var affectedIds = knownMappings.Where(m => changedSeries.Any(series => Claims(series, m)))
                                .Select(m => m.TvdbId).Concat(changedSeries.Select(series => series.TvdbId)).ToHashSet();
                            surviving = snapshot.Entries.Where(pair => !affectedIds.Contains(pair.Value.Mapping.TvdbId))
                                .ToDictionary(pair => pair.Key, pair => pair.Value);
                        }

                        _cache.Set("snapshot", snapshot with { Entries = surviving });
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
            Snapshot previousSnapshot;
            lock (SnapshotLock)
            {
                revision = _metadataRevision;
                previousSnapshot = _cache.Find("snapshot");
            }

            var raw = _config.ReviewedAnimeAiringMappings ?? string.Empty;
            if (!_config.EnableAnimeAiringIntegration)
            {
                _cache.Remove("snapshot");
                return;
            }

            var autoRaw = _config.AutomaticAnimeAiringTvdbIds ?? string.Empty;
            IReadOnlyList<ReviewedAiringMapping> mappings;
            IReadOnlySet<int> automatic;
            try
            {
                mappings = Parse(raw);
                automatic = ParseAutomaticScope(autoRaw);
            }
            catch (InvalidDataException)
            {
                _cache.Remove("snapshot");
                _logger.Warn("Invalid reviewed anime airing mappings");
                return;
            }

            var entries = new Dictionary<(int, int, int), Entry>();
            var inventory = mappings.Count == 0 && automatic.Count == 0 ? new List<Series>() : _series.GetAllSeries();

            var allAutomatic = automatic.Contains(AllAutomaticSeries);
            var priorAdmitted = allAutomatic && previousSnapshot?.Configuration == raw && previousSnapshot.AutomaticScope == autoRaw
                ? previousSnapshot.AutomaticAdmittedTvdbIds : new HashSet<int>();
            var nowUtc = DateTime.UtcNow;
            var loadedEpisodes = new Dictionary<int, List<Episode>>();
            List<Episode> GetEpisodes(int seriesId)
            {
                if (!loadedEpisodes.TryGetValue(seriesId, out var result))
                {
                    result = _episodes.GetEpisodeBySeries(seriesId);
                    loadedEpisodes.Add(seriesId, result);
                }

                return result;
            }

            // Discover from the entire library, but only request schedules for
            // monitored anime with outstanding recent, future or undated episodes.
            // Explicit pilot IDs retain their original scope.
            var automaticOwners = inventory.Where(s => !mappings.Any(m => m.TvdbId == s.TvdbId) &&
                (automatic.Contains(s.TvdbId) || (allAutomatic && s.Id > 0 && s.TvdbId > 0 &&
                    s.SeriesType == SeriesTypes.Anime && s.Monitored && s.Status != SeriesStatusType.Deleted &&
                    (priorAdmitted.Contains(s.TvdbId) || HasSingleSeasonIdentity(s) || ComplexAnimeAiringMapping.IsEligible(s)) &&
                    GetEpisodes(s.Id).Any(e => e.SeasonNumber > 0 && e.Monitored && !e.HasFile &&
                        (!e.AirDateUtc.HasValue || e.AirDateUtc.Value >= nowUtc.AddDays(-14)))))).ToArray();
            var candidates = mappings.Select(mapping => (Mapping: mapping, Automatic: false)).ToList();
            foreach (var owner in automaticOwners.Where(HasSingleSeasonIdentity))
            {
                var proposed = TryAutomaticMapping(owner, GetEpisodes(owner.Id));
                if (proposed != null && !mappings.Any(m => m.AniListId == proposed.AniListId || m.MalId == proposed.MalId))
                {
                    candidates.Add((proposed, true));
                }
            }

            foreach (var owner in automaticOwners.Where(ComplexAnimeAiringMapping.IsEligible))
            {
                // Both complete source ID sets must be exclusive across the library.
                if (inventory.Count(s => s.TvdbId == owner.TvdbId ||
                        s.AniListIds?.Overlaps(owner.AniListIds) == true ||
                        s.MalIds?.Overlaps(owner.MalIds) == true) != 1 ||
                    mappings.Any(m => owner.AniListIds.Contains(m.AniListId) || owner.MalIds.Contains(m.MalId)))
                {
                    _logger.Debug("Complex AniList mapping rejected for TVDB {0}: SOURCE_OWNERSHIP_CONFLICT", owner.TvdbId);
                    continue;
                }

                AddComplexEntries(owner, entries);
            }

            foreach (var candidate in candidates)
            {
                var mapping = candidate.Mapping;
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

                var allEpisodes = _episodes.GetEpisodeBySeries(owner.Id);
                if (candidate.Automatic && TryAutomaticMapping(owner, allEpisodes) != mapping)
                {
                    continue;
                }

                var episodes = allEpisodes.Where(e => mapping.Includes(owner, e)).ToArray();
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
                    var now = DateTime.UtcNow;
                    var expires = schedule.FetchedAtUtc.AddHours(2);
                    if (schedule.Id != mapping.AniListId || schedule.MalId != mapping.MalId ||
                        schedule.Status is not ("RELEASING" or "FINISHED") || expires <= now || schedule.FetchedAtUtc > now ||
                        schedule.Format is not ("TV" or "TV_SHORT") ||
                        (schedule.EpisodeCount != count &&
                            !(candidate.Automatic && AcceptUnknownEpisodeCount(schedule, episodes, now))))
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
                    raw == (_config.ReviewedAnimeAiringMappings ?? string.Empty) &&
                    autoRaw == (_config.AutomaticAnimeAiringTvdbIds ?? string.Empty))
                {
                    var admitted = priorAdmitted.Intersect(automaticOwners.Select(s => s.TvdbId)).ToHashSet();

                    if (allAutomatic)
                    {
                        // Admission requires at least one confirmed date. Once
                        // admitted, missing evidence remains fail-closed.
                        var automaticIds = automaticOwners.Select(s => s.TvdbId).ToHashSet();
                        admitted.UnionWith(entries.Values.Where(e => e.Date.HasValue && automaticIds.Contains(e.Mapping.TvdbId))
                            .Select(e => e.Mapping.TvdbId));
                        foreach (var key in entries.Keys.Where(k => automaticIds.Contains(k.Item1) && !admitted.Contains(k.Item1)).ToArray())
                        {
                            entries.Remove(key);
                        }
                    }

                    // Include complete crosswalks for managed owners, including
                    // movie identities that never produce episode entries.
                    var managedOwners = allAutomatic
                        ? automaticOwners.Where(s => admitted.Contains(s.TvdbId))
                        : automaticOwners;
                    var automaticAniListIds = managedOwners.SelectMany(s => s.AniListIds ?? new HashSet<int>()).ToHashSet();
                    var automaticMalIds = managedOwners.SelectMany(s => s.MalIds ?? new HashSet<int>()).ToHashSet();
                    _cache.Set("snapshot", new Snapshot(raw, autoRaw, entries, automaticAniListIds, automaticMalIds, admitted));
                }
            }
        }

        // AniList may not declare a final episode count for an ongoing season.
        // The supplied schedule is evidence for existing episodes, not a final count.
        private static bool AcceptUnknownEpisodeCount(AniListAiringSchedule schedule, Episode[] episodes, DateTime now)
        {
            if (schedule.EpisodeCount.HasValue || schedule.Status != "RELEASING" ||
                schedule.FetchedAtUtc.Kind != DateTimeKind.Utc || schedule.Dates == null ||
                schedule.Dates.Count > episodes.Length ||
                schedule.Dates.Any(d => d.Value.Kind != DateTimeKind.Utc) ||
                !schedule.Dates.Keys.OrderBy(n => n).SequenceEqual(Enumerable.Range(1, schedule.Dates.Count)))
            {
                return false;
            }

            // Automatic single-season structural and ownership checks have already
            // established a unique 1:1 episode numbering. Corroborate it with
            // two distinct historical UTC days and reject any conflicting anchor.
            var localDates = episodes.ToDictionary(e => e.EpisodeNumber, e => e.AirDateUtc);
            var historical = schedule.Dates.Where(d => now - d.Value >= TimeSpan.FromDays(14) &&
                localDates[d.Key].HasValue).ToArray();
            return historical.Select(d => d.Value.Date).Distinct().Count() >= 2 &&
                historical.All(d => localDates[d.Key].Value.Kind == DateTimeKind.Utc &&
                    localDates[d.Key].Value.Date == d.Value.Date);
        }

        private void AddComplexEntries(Series owner, Dictionary<(int TvdbId, int Season, int EpisodeNumber), Entry> entries)
        {
            try
            {
                var identity = ComplexAnimeAiringMapping.Identity(owner);
                var episodes = _episodes.GetEpisodeBySeries(owner.Id);
                var schedules = owner.AniListIds.OrderBy(id => id).Select(id => _client.GetSchedule(id)).ToArray();
                var mappings = ComplexAnimeAiringMapping.Match(owner, episodes, schedules, DateTime.UtcNow, out var rejection);
                if (mappings.Count == 0)
                {
                    _logger.Debug("Complex AniList mapping rejected for TVDB {0}: {1}", owner.TvdbId, rejection);
                    return;
                }

                if (identity != ComplexAnimeAiringMapping.Identity(owner))
                {
                    _logger.Debug("Complex AniList mapping rejected for TVDB {0}: IDENTITY_CHANGED", owner.TvdbId);
                    return;
                }

                // All parts share the earliest expiry; never publish only a subset
                // of a complex automatic partition.
                var expires = schedules.Min(s => s.FetchedAtUtc).AddHours(2);
                var staged = new Dictionary<(int, int, int), Entry>();
                foreach (var mapping in mappings)
                {
                    var schedule = schedules.Single(s => s.Id == mapping.AniListId);
                    foreach (var episode in episodes.Where(e => mapping.Includes(owner, e)))
                    {
                        DateTime? date = schedule.Dates.TryGetValue(episode.EpisodeNumber - mapping.First + 1, out var stamp) ? stamp : null;
                        staged.Add((mapping.TvdbId, mapping.Season, episode.EpisodeNumber), new Entry(owner.Id, episode.Id, episode.TvdbId, mapping, date, expires, identity));
                    }
                }

                if (staged.Keys.Any(entries.ContainsKey))
                {
                    return;
                }

                foreach (var pair in staged)
                {
                    entries.Add(pair.Key, pair.Value);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpException or System.Net.WebException or System.Net.Http.HttpRequestException or TimeoutException or OperationCanceledException)
            {
                _logger.Debug("Complex AniList mapping unavailable for series {0}", owner.TvdbId);
            }
        }

        public IReadOnlySet<int> GetAutomaticAdmittedTvdbIds()
        {
            var snapshot = _cache.Find("snapshot");
            return _config.EnableAnimeAiringIntegration && snapshot != null &&
                snapshot.Configuration == (_config.ReviewedAnimeAiringMappings ?? string.Empty) &&
                snapshot.AutomaticScope == "*" && _config.AutomaticAnimeAiringTvdbIds == "*"
                ? snapshot.AutomaticAdmittedTvdbIds : new HashSet<int>();
        }

        public EffectiveAnimeAiringDate Resolve(Series series, Episode episode)
        {
            if (!_config.EnableAnimeAiringIntegration || series.SeriesType != SeriesTypes.Anime || episode.SeasonNumber <= 0)
            {
                return default;
            }

            var raw = _config.ReviewedAnimeAiringMappings ?? string.Empty;
            var autoRaw = _config.AutomaticAnimeAiringTvdbIds ?? string.Empty;
            IReadOnlyList<ReviewedAiringMapping> mappings;
            IReadOnlySet<int> automatic;
            try
            {
                mappings = Parse(raw);
                automatic = ParseAutomaticScope(autoRaw);
            }
            catch (InvalidDataException)
            {
                return new EffectiveAnimeAiringDate(true, null);
            }

            var mapping = mappings.SingleOrDefault(r => r.Includes(series, episode));
            var snapshot = _cache.Find("snapshot");
            if (mapping == null)
            {
                // Reviewed ranges always override automatic selection for the entire series.
                var automaticallyAdmitted = automatic.Contains(AllAutomaticSeries) &&
                    snapshot?.Configuration == raw && snapshot.AutomaticScope == autoRaw &&
                    snapshot.AutomaticAdmittedTvdbIds.Contains(series.TvdbId);
                if ((!automatic.Contains(series.TvdbId) && !automaticallyAdmitted) ||
                    mappings.Any(r => r.TvdbId == series.TvdbId))
                {
                    return default;
                }

                if (snapshot == null || snapshot.Configuration != raw || snapshot.AutomaticScope != autoRaw ||
                    !snapshot.Entries.TryGetValue((series.TvdbId, episode.SeasonNumber, episode.EpisodeNumber), out var automaticEntry))
                {
                    return new EffectiveAnimeAiringDate(true, null);
                }

                var identityMatches = automaticEntry.ComplexIdentity == null
                    ? HasSingleSeasonIdentity(series) && episode.SeasonNumber == 1
                    : automaticEntry.ComplexIdentity == ComplexAnimeAiringMapping.Identity(series);
                if (!identityMatches)
                {
                    return new EffectiveAnimeAiringDate(true, null);
                }

                mapping = automaticEntry.Mapping;
            }

            if (snapshot == null || snapshot.Configuration != raw || snapshot.AutomaticScope != autoRaw || !series.Monitored ||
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
