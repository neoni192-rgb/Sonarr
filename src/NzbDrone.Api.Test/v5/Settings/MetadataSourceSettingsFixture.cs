using FluentAssertions;
using FluentValidation;
using FluentValidation.TestHelper;
using Moq;
using NUnit.Framework;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Languages;
using Sonarr.Api.V5.Settings;

namespace NzbDrone.Api.Test.v5.Settings;

[TestFixture]
public class MetadataSourceSettingsFixture
{
    private class TestController : MetadataSourceSettingsController
    {
        public TestController(IConfigService config)
            : base(Mock.Of<IConfigFileProvider>(), config)
        {
        }

        public IValidator<MetadataSourceSettingsResource> Validator => SharedValidator;
    }

    [TestCase(null, null)]
    [TestCase("", "")]
    [TestCase("12345;67890", "20:2:1:12:40:30")]
    public void accepts_valid_scope_and_legacy_omissions(string automatic, string reviewed)
    {
        var controller = new TestController(Mock.Of<IConfigService>());
        var resource = new MetadataSourceSettingsResource
        {
            PreferredMetadataLanguage = Language.English.Id,
            AutomaticAnimeAiringTvdbIds = automatic,
            ReviewedAnimeAiringMappings = reviewed
        };

        controller.Validator.TestValidate(resource).ShouldNotHaveAnyValidationErrors();
    }

    [TestCase("20;20")]
    [TestCase("0")]
    [TestCase("20;")]
    public void rejects_invalid_automatic_scope(string automatic)
    {
        var controller = new TestController(Mock.Of<IConfigService>());
        var resource = new MetadataSourceSettingsResource
        {
            PreferredMetadataLanguage = Language.English.Id,
            AutomaticAnimeAiringTvdbIds = automatic
        };

        controller.Validator.TestValidate(resource).ShouldHaveValidationErrorFor(r => r.AutomaticAnimeAiringTvdbIds);
    }

    [TestCase("20:2:12:1:40:30")]
    [TestCase("20:2:1:12:40:30;20:2:12:14:41:31")]
    [TestCase("20:2:1:12:40")]
    public void rejects_invalid_reviewed_ranges(string reviewed)
    {
        var controller = new TestController(Mock.Of<IConfigService>());
        var resource = new MetadataSourceSettingsResource
        {
            PreferredMetadataLanguage = Language.English.Id,
            ReviewedAnimeAiringMappings = reviewed
        };

        controller.Validator.TestValidate(resource).ShouldHaveValidationErrorFor(r => r.ReviewedAnimeAiringMappings);
    }

    [Test]
    public void maps_current_anime_airing_settings()
    {
        var config = new Mock<IConfigService>();
        config.SetupGet(c => c.PreferredMetadataLanguage).Returns(Language.English.Id);
        config.SetupGet(c => c.EnableAnimeAiringIntegration).Returns(true);
        config.SetupGet(c => c.EnableAnimeAiringRecoverySearch).Returns(true);
        config.SetupGet(c => c.AutomaticAnimeAiringTvdbIds).Returns("20");
        config.SetupGet(c => c.ReviewedAnimeAiringMappings).Returns("21:2:1:12:40:30");

        var resource = MetadataSourceSettingsResourceMapper.ToResource(config.Object);

        resource.EnableAnimeAiringIntegration.Should().BeTrue();
        resource.EnableAnimeAiringRecoverySearch.Should().BeTrue();
        resource.AutomaticAnimeAiringTvdbIds.Should().Be("20");
        resource.ReviewedAnimeAiringMappings.Should().Be("21:2:1:12:40:30");
    }

    [Test]
    public void omitted_anime_fields_remain_null_for_language_only_clients()
    {
        var resource = new MetadataSourceSettingsResource { PreferredMetadataLanguage = Language.English.Id };

        resource.EnableAnimeAiringIntegration.Should().BeNull();
        resource.EnableAnimeAiringRecoverySearch.Should().BeNull();
        resource.AutomaticAnimeAiringTvdbIds.Should().BeNull();
        resource.ReviewedAnimeAiringMappings.Should().BeNull();
    }
}
