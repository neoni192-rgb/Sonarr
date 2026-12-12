using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using NzbDrone.Common.Cache;
using NzbDrone.Common.Http;
using NzbDrone.Core.ImportLists.AniList;

namespace NzbDrone.Core.MetadataSource.AniList
{
    public sealed record AniListAiringSchedule(int Id, int? MalId, int? EpisodeCount, string Status, IReadOnlyDictionary<int, DateTime> Dates)
    {
        public DateTime FetchedAtUtc { get; init; } = DateTime.UtcNow;
        public string Format { get; init; }
    }

    public interface IAniListAiringClient
    {
        AniListAiringSchedule GetSchedule(int id);
    }

    public class AniListAiringClient : IAniListAiringClient
    {
        private const int MaxPages = 30;
        private const int PageSize = 50;
        private const int MaxResponseBytes = 1024 * 1024;
        private static readonly object RequestLock = new();
        private readonly IHttpClient _http;
        private readonly ICached<AniListAiringSchedule> _cache;
        private readonly ICached<DateTimeOffset> _cooldown;

        public AniListAiringClient(IHttpClient http, ICacheManager cacheManager)
        {
            _http = http;
            _cache = cacheManager.GetCache<AniListAiringSchedule>(typeof(AniListAiringClient));
            _cooldown = cacheManager.GetCache<DateTimeOffset>(typeof(AniListAiringClient), "cooldown");
        }

        public AniListAiringSchedule GetSchedule(int id)
        {
            if (id <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(id));
            }

            var key = id.ToString(CultureInfo.InvariantCulture);
            lock (RequestLock)
            {
                return _cache.Get(key, () => Fetch(id), TimeSpan.FromHours(2));
            }
        }

        private AniListAiringSchedule Fetch(int id)
        {
            var fetchedAt = DateTime.UtcNow;
            var dates = new Dictionary<int, DateTime>();
            (int? Mal, int? Count, string Status, string Format)? identity = null;
            for (var page = 1; page <= MaxPages; page++)
            {
                if (_cooldown.Find("retry") > DateTimeOffset.UtcNow)
                {
                    throw new InvalidDataException("AniList request deferred by rate limit");
                }

                var request = new HttpRequest("https://graphql.anilist.co", HttpAccept.Json)
                {
                    Method = HttpMethod.Post,
                    RateLimit = TimeSpan.FromSeconds(2.2),
                    RequestTimeout = TimeSpan.FromSeconds(15),
                    SuppressHttpError = true,
                    AllowAutoRedirect = false,
                    LogHttpError = false
                };
                request.Headers.ContentType = "application/json";
                request.SetContent(AniListAPI.BuildQuery(AniListQuery.QueryAiringSchedule, new { id, page }));
                var response = _http.Post(request);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var retry = DateTimeOffset.UtcNow.AddMinutes(1);
                    var raw = response.Headers["Retry-After"];
                    if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
                    {
                        var now = DateTimeOffset.UtcNow;
                        retry = seconds > (DateTimeOffset.MaxValue - now).TotalSeconds
                            ? DateTimeOffset.MaxValue
                            : now.AddSeconds(seconds);
                    }
                    else if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) && date > retry)
                    {
                        retry = date;
                    }

                    _cooldown.Set("retry", retry);
                    throw new InvalidDataException("AniList request rate limited");
                }

                if (response.StatusCode != HttpStatusCode.OK || response.ResponseData.Length > MaxResponseBytes)
                {
                    throw new InvalidDataException("AniList schedule unavailable");
                }

                try
                {
                    using var document = JsonDocument.Parse(response.ResponseData);
                    var root = document.RootElement;
                    if (root.TryGetProperty("errors", out var errors) && errors.ValueKind != JsonValueKind.Null &&
                        (errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() > 0))
                    {
                        throw new InvalidDataException("AniList GraphQL errors");
                    }

                    var media = root.GetProperty("data").GetProperty("Media");
                    if (media.GetProperty("id").GetInt32() != id || media.GetProperty("type").GetString() != "ANIME")
                    {
                        throw new InvalidDataException("AniList media identity mismatch");
                    }

                    var current = (Mal: ReadNullablePositive(media.GetProperty("idMal")),
                        Count: ReadNullablePositive(media.GetProperty("episodes")),
                        Status: media.GetProperty("status").GetString(),
                        Format: media.TryGetProperty("format", out var format) ? format.GetString() : null);
                    if (current.Status is not ("RELEASING" or "FINISHED") || (identity.HasValue && identity.Value != current))
                    {
                        throw new InvalidDataException("AniList media status or page identity changed");
                    }

                    identity = current;
                    var schedule = media.GetProperty("airingSchedule");
                    var hasNext = schedule.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean();
                    var nodes = schedule.GetProperty("nodes");
                    if (nodes.GetArrayLength() > PageSize || (hasNext && nodes.GetArrayLength() == 0))
                    {
                        throw new InvalidDataException("Invalid AniList page");
                    }

                    foreach (var node in nodes.EnumerateArray())
                    {
                        var episode = node.GetProperty("episode").GetInt32();
                        var stamp = node.GetProperty("airingAt").GetInt64();
                        if (episode <= 0 || stamp <= 0 || (current.Count.HasValue && episode > current.Count.Value) ||
                            !dates.TryAdd(episode, DateTimeOffset.FromUnixTimeSeconds(stamp).UtcDateTime))
                        {
                            throw new InvalidDataException("Invalid or duplicate AniList airing entry");
                        }
                    }

                    if (!hasNext)
                    {
                        return new AniListAiringSchedule(id, current.Mal, current.Count, current.Status, new ReadOnlyDictionary<int, DateTime>(dates)) { FetchedAtUtc = fetchedAt, Format = current.Format };
                    }
                }
                catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentOutOfRangeException)
                {
                    throw new InvalidDataException("Malformed AniList schedule", ex);
                }
            }

            throw new InvalidDataException("AniList schedule pagination exceeded bound");
        }

        private static int? ReadNullablePositive(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            var result = value.GetInt32();
            return result > 0 ? result : throw new InvalidDataException("Invalid AniList identity/count");
        }
    }
}
