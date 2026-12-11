using System;
using System.Linq;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.MetadataSource.AniList;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Releases;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.DecisionEngine.Specifications
{
    public class AirDateSpecification : IDownloadDecisionEngineSpecification
    {
        private readonly Logger _logger;
        private readonly IReleaseProfileService _releaseProfileService;
        private readonly ITermMatcherService _termMatcherService;
        private readonly IAnimeAiringResolver _animeAiring;

        public AirDateSpecification(ITermMatcherService termMatcherService, IReleaseProfileService releaseProfileService, IAnimeAiringResolver animeAiring, Logger logger)
        {
            _logger = logger;
            _releaseProfileService = releaseProfileService;
            _termMatcherService = termMatcherService;
            _animeAiring = animeAiring;
        }

        public SpecificationPriority Priority => SpecificationPriority.Database;
        public RejectionType Type => RejectionType.Permanent;

        public virtual DownloadSpecDecision IsSatisfiedBy(RemoteEpisode subject, ReleaseDecisionInformation information)
        {
            _logger.Debug("Checking if release meets air date restrictions: {0}", subject);

            var releaseProfiles = _releaseProfileService.EnabledForTags(subject.Series.Tags, subject.Release.IndexerId);

            var resolved = subject.Episodes.Select(e => (Episode: e, Airing: _animeAiring.Resolve(subject.Series, e))).ToList();
            var managedGrace = releaseProfiles.Where(p => p.AirDateRestriction).Select(p => p.AirDateGracePeriod).DefaultIfEmpty(0).Max();
            var now = DateTime.UtcNow;
            var requiredDelay = TimeSpan.FromHours(Math.Max(0, managedGrace));
            foreach (var item in resolved.Where(r => r.Airing.Managed))
            {
                var date = item.Airing.Date;
                if (!date.HasValue || now - date.Value < requiredDelay ||
                    subject.Release.PublishDate - date.Value < requiredDelay ||
                    subject.Release.PublishDate > now)
                {
                    return DownloadSpecDecision.Reject(DownloadRejectionReason.BeforeAirDate, "Reviewed AniList airing date unavailable or release too early");
                }
            }

            // Regular anime without any confirmed UTC date must not bypass the gate
            // simply because no air-date release profile applies.
            if (subject.Series.SeriesType == SeriesTypes.Anime &&
                resolved.Any(r => !r.Airing.Managed && r.Episode.SeasonNumber > 0 && !r.Episode.AirDateUtc.HasValue))
            {
                return DownloadSpecDecision.Reject(DownloadRejectionReason.BeforeAirDate, "Anime episode has no confirmed air date");
            }

            if (releaseProfiles.Empty())
            {
                _logger.Debug("No Release Profile, accepting");
                return DownloadSpecDecision.Accept();
            }

            var bestProfile = releaseProfiles
                .OrderByDescending(p => p.AirDateRestriction ? 1 : 0)
                .ThenByDescending(p => p.AirDateGracePeriod)
                .First();

            if (!bestProfile.AirDateRestriction)
            {
                _logger.Debug("Release Profile does not prevent grabbing before release date, accepting");
                return DownloadSpecDecision.Accept();
            }

            var releaseDate = subject.Release.PublishDate;
            var gracePeriod = bestProfile.AirDateGracePeriod;

            foreach (var episode in resolved.Where(r => !r.Airing.Managed).Select(r => r.Episode))
            {
                var airDate = episode.AirDateUtc;

                if (!airDate.HasValue)
                {
                    _logger.Debug("No air date available, rejecting");
                    return DownloadSpecDecision.Reject(DownloadRejectionReason.BeforeAirDate, "No air date available");
                }

                var adjustedAirDate = airDate.Value.AddHours(gracePeriod);

                if (releaseDate < adjustedAirDate)
                {
                    return DownloadSpecDecision.Reject(DownloadRejectionReason.BeforeAirDate, "Release date {0} is before adjusted air date of {1} (Air Date: {2}. Grace period {3} hours)", releaseDate, adjustedAirDate, airDate, gracePeriod);
                }
            }

            _logger.Debug("All episodes within air date limitations, allowing");
            return DownloadSpecDecision.Accept();
        }
    }
}
