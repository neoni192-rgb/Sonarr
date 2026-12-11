using System.Globalization;
using System.Text.RegularExpressions;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.DecisionEngine.Specifications
{
    public class AnimePartialCountSpecification : IDownloadDecisionEngineSpecification
    {
        private static readonly Regex PartialCountRegex = new(@"\[\s*(?<count>[0-9]{1,4})\s+of\s+(?<total>[0-9]{1,4})\s*\]", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public SpecificationPriority Priority => SpecificationPriority.Default;
        public RejectionType Type => RejectionType.Permanent;

        public virtual DownloadSpecDecision IsSatisfiedBy(RemoteEpisode subject, ReleaseDecisionInformation information)
        {
            if (subject.Series.SeriesType != SeriesTypes.Anime)
            {
                return DownloadSpecDecision.Accept();
            }

            // A bracketed partial count does not establish which episodes a release
            // contains. Never infer episode membership from either number.
            foreach (Match match in PartialCountRegex.Matches(subject.Release.Title ?? string.Empty))
            {
                var count = int.Parse(match.Groups["count"].Value, CultureInfo.InvariantCulture);
                var total = int.Parse(match.Groups["total"].Value, CultureInfo.InvariantCulture);
                if (count != total || count == 0)
                {
                    return DownloadSpecDecision.Reject(DownloadRejectionReason.AmbiguousNumbering, "Anime release has an ambiguous incomplete episode count");
                }
            }

            return DownloadSpecDecision.Accept();
        }
    }
}
