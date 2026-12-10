using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace NzbDrone.Core.DecisionEngine.Specifications
{
    // Experimental, opt-in. The producer must supply reviewed episode identities.
    internal sealed class AnimeAiringOverlay
    {
        internal readonly record struct EpisodeKey(int SeriesTvdbId, int EpisodeTvdbId, int Season, int Number);

        private const int MaxBytes = 2 * 1024 * 1024;
        private const int MaxRows = 15000;

        private readonly string _path;
        private readonly HashSet<(int Series, int Season)> _managed = new();
        private readonly bool _invalid;
        private readonly bool _enabled;
        private readonly object _lock = new();
        private Dictionary<EpisodeKey, DateTimeOffset> _dates;
        private DateTimeOffset _generated;
        private DateTimeOffset _expires;
        private DateTimeOffset _nextRead = DateTimeOffset.MinValue;

        internal AnimeAiringOverlay(string path, string scope)
        {
            _path = path;
            _enabled = !string.IsNullOrWhiteSpace(path) || !string.IsNullOrWhiteSpace(scope);
            if (!_enabled)
            {
                return;
            }

            _invalid = string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                       string.IsNullOrWhiteSpace(scope);
            if (_invalid)
            {
                return;
            }

            foreach (var value in scope.Split(','))
            {
                var pair = value.Split(':');
                if (pair.Length != 2 ||
                    !int.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                    !int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var season) ||
                    id <= 0 || season <= 0 || !_managed.Add((id, season)))
                {
                    _invalid = true;
                    return;
                }
            }
        }

        internal static AnimeAiringOverlay FromEnvironment() => new(
            Environment.GetEnvironmentVariable("SONARR_ANILIST_AIRING_FILE"),
            Environment.GetEnvironmentVariable("SONARR_ANILIST_MANAGED_SEASONS"));

        internal bool AppliesTo(int seriesTvdbId, int season) => _enabled && (_invalid || _managed.Contains((seriesTvdbId, season)));

        // null means no objection from this gate, not permission to bypass other specifications.
        internal string RejectReason(
            IEnumerable<EpisodeKey> episodes,
            DateTimeOffset now,
            DateTimeOffset published,
            int graceHours)
        {
            lock (_lock)
            {
                if (_invalid)
                {
                    return "AniList airing overlay configuration is invalid";
                }

                if (now >= _nextRead || now < _generated)
                {
                    _nextRead = now.AddSeconds(5);
                    Reload(now);
                }

                if (_dates == null || now < _generated || now >= _expires)
                {
                    return "AniList airing evidence unavailable or expired";
                }

                var keys = episodes.ToArray();
                if (keys.Length == 0 || keys.Distinct().Count() != keys.Length)
                {
                    return "AniList airing episode identity missing or duplicated";
                }

                if (published > now)
                {
                    return "Release publication timestamp is in the future";
                }

                foreach (var key in keys)
                {
                    if (!_managed.Contains((key.SeriesTvdbId, key.Season)) || !_dates.TryGetValue(key, out var airDate))
                    {
                        return "AniList airing episode identity is not verified";
                    }

                    DateTimeOffset adjusted;
                    try
                    {
                        // Never permit a release before the verified schedule in managed scope.
                        adjusted = airDate.AddHours(Math.Max(0, graceHours));
                    }
                    catch (ArgumentOutOfRangeException)
                    {
                        return "AniList airing grace period is invalid";
                    }

                    if (now < adjusted || published < adjusted)
                    {
                        return "Release precedes the verified AniList schedule";
                    }
                }

                return null;
            }
        }

        private static DateTimeOffset ReadUtc(JsonElement value)
        {
            var raw = value.GetString();
            if (raw == null || !(raw.EndsWith("Z", StringComparison.Ordinal) ||
                                 raw.EndsWith("+00:00", StringComparison.Ordinal)))
            {
                throw new FormatException("UTC timestamp required");
            }

            return value.GetDateTimeOffset();
        }

        private static int Positive(JsonElement obj, string name)
        {
            var value = obj.GetProperty(name).GetInt32();
            if (value <= 0)
            {
                throw new FormatException("Positive identity required");
            }

            return value;
        }

        private void Reload(DateTimeOffset now)
        {
            _dates = null;
            try
            {
                using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (stream.Length <= 0 || stream.Length > MaxBytes)
                {
                    return;
                }

                var bytes = new byte[(int)stream.Length];
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1)
                {
                    return;
                }

                using var document = JsonDocument.Parse(bytes);
                var root = document.RootElement;
                if (root.GetProperty("version").GetInt32() != 1)
                {
                    return;
                }

                var generated = ReadUtc(root.GetProperty("generatedAtUtc"));
                var expires = ReadUtc(root.GetProperty("expiresAtUtc"));
                if (generated > now || expires <= now || expires <= generated ||
                    expires - generated > TimeSpan.FromHours(6))
                {
                    return;
                }

                var rows = root.GetProperty("episodes");
                if (rows.GetArrayLength() <= 0 || rows.GetArrayLength() > MaxRows)
                {
                    return;
                }

                var dates = new Dictionary<EpisodeKey, DateTimeOffset>();
                var episodeIds = new HashSet<int>();
                var ordinalIds = new HashSet<(int, int, int)>();
                foreach (var row in rows.EnumerateArray())
                {
                    var key = new EpisodeKey(
                        Positive(row, "seriesTvdbId"),
                        Positive(row, "episodeTvdbId"),
                        Positive(row, "season"),
                        Positive(row, "episode"));
                    if (!_managed.Contains((key.SeriesTvdbId, key.Season)) || !episodeIds.Add(key.EpisodeTvdbId) ||
                        !ordinalIds.Add((key.SeriesTvdbId, key.Season, key.Number)) ||
                        !dates.TryAdd(key, ReadUtc(row.GetProperty("airingAtUtc"))))
                    {
                        return;
                    }
                }

                _generated = generated;
                _expires = expires;
                _dates = dates;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                       FormatException or InvalidOperationException or KeyNotFoundException or
                                       ArgumentException or NotSupportedException)
            {
                // Invalid/unavailable evidence never falls back to TVDB for a managed anime.
            }
        }
    }
}
