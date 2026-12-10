using System;
using System.Linq;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.MetadataSource.AniList;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Releases;

namespace NzbDrone.Core.DecisionEngine.Specifications
{
    public class FullSeasonSpecification : IDownloadDecisionEngineSpecification
    {
        private readonly IReleaseProfileService _releaseProfileService;
        private readonly Logger _logger;
        private readonly IAnimeAiringResolver _animeAiring;

        public FullSeasonSpecification(IReleaseProfileService releaseProfileService, IAnimeAiringResolver animeAiring, Logger logger)
        {
            _releaseProfileService = releaseProfileService;
            _animeAiring = animeAiring;
            _logger = logger;
        }

        public SpecificationPriority Priority => SpecificationPriority.Default;
        public RejectionType Type => RejectionType.Permanent;

        public virtual DownloadSpecDecision IsSatisfiedBy(RemoteEpisode subject, ReleaseDecisionInformation information)
        {
            if (!subject.ParsedEpisodeInfo.FullSeason)
            {
                return DownloadSpecDecision.Accept();
            }

            var now = DateTime.UtcNow;
            var resolved = subject.Episodes.Select(e => (Episode: e, Airing: _animeAiring.Resolve(subject.Series, e))).ToList();
            if (resolved.Any(r => r.Airing.Managed && (!r.Airing.Date.HasValue || r.Airing.Date.Value > now)))
            {
                return DownloadSpecDecision.Reject(DownloadRejectionReason.FullSeasonNotAired, "Reviewed AniList airing date unavailable or season incomplete");
            }

            if (!AllowedWithoutAllEpisodesAired(subject))
            {
                _logger.Debug("Checking if all episodes in full season release have aired. {0}", subject.Release.Title);

                if (resolved.Any(r => !r.Airing.Managed && (!r.Episode.AirDateUtc.HasValue || r.Episode.AirDateUtc.Value.After(now.AddHours(24)))))
                {
                    _logger.Debug("Full season release {0} rejected. All episodes haven't aired yet.", subject.Release.Title);
                    return DownloadSpecDecision.Reject(DownloadRejectionReason.FullSeasonNotAired, "Full season release rejected. All episodes haven't aired yet.");
                }
            }

            return DownloadSpecDecision.Accept();
        }

        private bool AllowedWithoutAllEpisodesAired(RemoteEpisode subject)
        {
            var releaseProfiles = _releaseProfileService.EnabledForTags(subject.Series.Tags, subject.Release.IndexerId);

            if (releaseProfiles.Empty())
            {
                return false;
            }

            // If multiple Release Profiles apply, the most restrictive one (i.e. the one that still
            // requires all episodes to have aired) wins.
            var bestProfile = releaseProfiles.OrderBy(p => p.AllowSeasonPackWithoutAllEpisodesAired).First();

            return bestProfile.AllowSeasonPackWithoutAllEpisodesAired;
        }
    }
}
