using FluentAssertions;
using NUnit.Framework;
using NzbDrone.Core.DecisionEngine;
using NzbDrone.Core.DecisionEngine.Specifications;
using NzbDrone.Core.Parser.Model;
using NzbDrone.Core.Test.Framework;
using NzbDrone.Core.Tv;

namespace NzbDrone.Core.Test.DecisionEngineTests
{
    [TestFixture]
    public class AnimePartialCountSpecificationFixture : CoreTest<AnimePartialCountSpecification>
    {
        [TestCase("Tsuihou Sareta Tensei Juu Kishi wa Game Chishiki de Musou Suru | Jukishi [TV-1] [2026] [24 of 26] [WEBRip] [1080p] [RUS + JAP]")]
        [TestCase("Nia Liston [24 of 25] [1080p]")]
        [TestCase("Anime [ 1 OF 12 ]")]
        [TestCase("Anime [0 of 12]")]
        [TestCase("Anime [26 of 24]")]
        [TestCase("Anime S01E01-E24 [24 of 26]")]
        public void rejects_ambiguous_partial_counts(string title)
        {
            var decision = Subject.IsSatisfiedBy(Release(title, SeriesTypes.Anime), new());

            decision.Accepted.Should().BeFalse();
            decision.Reason.Should().Be(DownloadRejectionReason.AmbiguousNumbering);
        }

        [TestCase("[Group] Anime - 24 [1080p]")]
        [TestCase("Anime S01E01-E24 [1080p]")]
        [TestCase("Anime [26 of 26] [1080p]")]
        [TestCase("Anime 24 of 26")]
        [TestCase("Anime [24-26]")]
        public void leaves_other_numbering_to_native_parser(string title)
        {
            Subject.IsSatisfiedBy(Release(title, SeriesTypes.Anime), new()).Accepted.Should().BeTrue();
        }

        [Test]
        public void does_not_change_standard_series_decisions()
        {
            Subject.IsSatisfiedBy(Release("Standard [24 of 26]", SeriesTypes.Standard), new()).Accepted.Should().BeTrue();
        }

        private static RemoteEpisode Release(string title, SeriesTypes type)
        {
            return new RemoteEpisode
            {
                Series = new Series { SeriesType = type },
                Release = new ReleaseInfo { Title = title }
            };
        }
    }
}
