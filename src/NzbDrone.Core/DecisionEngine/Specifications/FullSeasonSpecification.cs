using System;
using System.Linq;
using NLog;
using NzbDrone.Common.Extensions;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Profiles.Releases;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.DecisionEngine.Specifications
{
    public class FullSeasonSpecification : IDownloadDecisionEngineSpecification
    {
        private readonly IReleaseProfileService _releaseProfileService;
        private readonly Logger _logger;
        private readonly AnimeAiringOverlay _animeAiring = AnimeAiringOverlay.FromEnvironment();

        public FullSeasonSpecification(IReleaseProfileService releaseProfileService, Logger logger)
        {
            _releaseProfileService = releaseProfileService;
            _logger = logger;
        }

        public SpecificationPriority Priority => SpecificationPriority.Default;
        public RejectionType Type => RejectionType.Permanent;

        public virtual DownloadSpecDecision IsSatisfiedBy(RemoteEpisode subject, ReleaseDecisionInformation information)
        {
            if (subject.ParsedEpisodeInfo.FullSeason && !AllowedWithoutAllEpisodesAired(subject))
            {
                _logger.Debug("Checking if all episodes in full season release have aired. {0}", subject.Release.Title);

                var managed = subject.Episodes.Where(e => subject.Series.SeriesType == SeriesTypes.Anime &&
                    _animeAiring.AppliesTo(subject.Series.TvdbId, e.SeasonNumber)).ToList();
                if (managed.Count > 0)
                {
                    var now = DateTimeOffset.UtcNow;
                    var keys = managed.Select(e => new AnimeAiringOverlay.EpisodeKey(
                        subject.Series.TvdbId, e.TvdbId, e.SeasonNumber, e.EpisodeNumber));
                    var reason = _animeAiring.RejectReason(keys, now, now, 0);
                    if (reason != null)
                    {
                        return DownloadSpecDecision.Reject(DownloadRejectionReason.FullSeasonNotAired, reason);
                    }
                }

                if (subject.Episodes.Except(managed).Any(e => !e.AirDateUtc.HasValue || e.AirDateUtc.Value.After(DateTime.UtcNow.AddHours(24))))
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
