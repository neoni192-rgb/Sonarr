using System;
using System.Collections.Generic;
using System.Linq;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.MetadataSource.AniList
{
    // A conservative structural match, not a title or release-group heuristic.
    internal static class ComplexAnimeAiringMapping
    {
        private const int MaxParts = 12;
        private const int MaxEpisodes = 1500;
        private static readonly TimeSpan HistoricalAge = TimeSpan.FromDays(14);

        internal static bool IsEligible(Series series)
        {
            return series.Id > 0 && series.TvdbId > 0 && series.Monitored &&
                series.SeriesType == SeriesTypes.Anime && series.Status != SeriesStatusType.Deleted &&
                series.AniListIds is { Count: >= 2 and <= MaxParts } &&
                series.MalIds?.Count == series.AniListIds.Count &&
                series.AniListIds.All(id => id > 0) && series.MalIds.All(id => id > 0) &&
                series.Seasons?.Any(s => s.SeasonNumber > 0) == true;
        }

        internal static string Identity(Series series)
        {
            if (!IsEligible(series))
            {
                return null;
            }

            return $"{string.Join(",", series.AniListIds.OrderBy(id => id))}:{string.Join(",", series.MalIds.OrderBy(id => id))}:{string.Join(",", series.Seasons.Where(s => s.SeasonNumber > 0).Select(s => s.SeasonNumber).OrderBy(n => n))}";
        }

        internal static IReadOnlyList<ReviewedAiringMapping> Match(Series series, IReadOnlyCollection<Episode> episodes, IReadOnlyCollection<AniListAiringSchedule> schedules, DateTime now)
        {
            var empty = Array.Empty<ReviewedAiringMapping>();
            if (!IsEligible(series) || schedules.Count != series.AniListIds.Count ||
                !series.AniListIds.SetEquals(schedules.Select(s => s.Id)) ||
                !series.MalIds.SetEquals(schedules.Select(s => s.MalId ?? 0)))
            {
                return empty;
            }

            var regular = episodes.Where(e => e.SeasonNumber > 0).ToArray();
            if (regular.Length == 0 || regular.Length > MaxEpisodes ||
                regular.Any(e => e.SeriesId != series.Id || e.Id <= 0 || e.TvdbId <= 0) ||
                regular.Select(e => e.Id).Distinct().Count() != regular.Length ||
                regular.Select(e => e.TvdbId).Distinct().Count() != regular.Length)
            {
                return empty;
            }

            var seasons = regular.GroupBy(e => e.SeasonNumber).ToDictionary(g => g.Key, g => g.OrderBy(e => e.EpisodeNumber).ToArray());
            if (!series.Seasons.Where(s => s.SeasonNumber > 0).Select(s => s.SeasonNumber).OrderBy(n => n).SequenceEqual(seasons.Keys.OrderBy(n => n)) ||
                seasons.Values.Any(es => !es.Select(e => e.EpisodeNumber).SequenceEqual(Enumerable.Range(1, es.Length))))
            {
                return empty;
            }

            if (schedules.Any(s => s.EpisodeCount is null or <= 0 or > MaxEpisodes ||
                    s.Format is not ("TV" or "TV_SHORT" or "MOVIE") || s.Status is not ("RELEASING" or "FINISHED") ||
                    s.FetchedAtUtc.Kind != DateTimeKind.Utc || s.FetchedAtUtc > now || s.FetchedAtUtc.AddHours(2) <= now ||
                    s.Dates == null || s.Dates.Any(d => d.Key <= 0 || d.Key > s.EpisodeCount.Value || d.Value.Kind != DateTimeKind.Utc)))
            {
                return empty;
            }

            // The native series crosswalk can include a confirmed theatrical movie.
            // Retain full source identity validation, but never map movies to TV episodes.
            var television = schedules.Where(s => s.Format is "TV" or "TV_SHORT").ToArray();
            if (television.Length == 0 || television.Sum(s => s.EpisodeCount.Value) > regular.Length)
            {
                return empty;
            }

            var result = new List<ReviewedAiringMapping>();
            var covered = new HashSet<int>();
            foreach (var schedule in television.OrderBy(s => s.Id))
            {
                var count = schedule.EpisodeCount.Value;
                var historical = schedule.Dates.Where(d => now - d.Value >= HistoricalAge).ToArray();
                if (historical.Select(d => d.Value.Date).Distinct().Count() < 2)
                {
                    return empty;
                }

                ReviewedAiringMapping match = null;
                Episode[] matchedEpisodes = null;
                foreach (var season in seasons)
                {
                    for (var offset = 0; offset <= season.Value.Length - count; offset++)
                    {
                        // Require two distinct historical UTC broadcast days and reject
                        // any known contradictory historical day within the candidate.
                        var anchors = historical.Where(d => season.Value[offset + d.Key - 1].AirDateUtc.HasValue).ToArray();
                        if (anchors.Select(d => d.Value.Date).Distinct().Count() < 2 ||
                            anchors.Any(d => season.Value[offset + d.Key - 1].AirDateUtc.Value.Kind != DateTimeKind.Utc ||
                                season.Value[offset + d.Key - 1].AirDateUtc.Value.Date != d.Value.Date))
                        {
                            continue;
                        }

                        if (match != null)
                        {
                            return empty;
                        }

                        match = new ReviewedAiringMapping(series.TvdbId, season.Key, offset + 1, offset + count, schedule.Id, schedule.MalId.Value);
                        matchedEpisodes = season.Value.Skip(offset).Take(count).ToArray();
                    }
                }

                if (match == null || matchedEpisodes.Any(e => !covered.Add(e.Id)))
                {
                    return empty;
                }

                result.Add(match);
            }

            if (covered.Count == regular.Length)
            {
                return result.AsReadOnly();
            }

            // TVDB can announce the next season with a single undated E01.
            // Only this narrow trailing placeholder is exempt from coverage.
            // It has no snapshot entry and remains managed/unavailable.
            var uncovered = regular.Where(e => !covered.Contains(e.Id)).ToArray();
            if (uncovered.Length == 1)
            {
                var placeholder = uncovered[0];
                if (placeholder.SeasonNumber == result.Max(m => m.Season) + 1 &&
                    seasons[placeholder.SeasonNumber].Length == 1 &&
                    placeholder.EpisodeNumber == 1 && !placeholder.AirDateUtc.HasValue &&
                    string.IsNullOrWhiteSpace(placeholder.AirDate))
                {
                    return result.AsReadOnly();
                }
            }

            return empty;
        }
    }
}
