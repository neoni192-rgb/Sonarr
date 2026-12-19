using FluentValidation;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Languages;
using NzbDrone.Core.MetadataSource.AniList;
using Sonarr.Http;

namespace Sonarr.Api.V5.Settings;

[V5ApiController("settings/metadata")]
public class MetadataSourceSettingsController : SettingsController<MetadataSourceSettingsResource>
{
    public MetadataSourceSettingsController(IConfigFileProvider configFileProvider, IConfigService configService)
        : base(configFileProvider, configService)
    {
        SharedValidator.RuleFor(c => c.PreferredMetadataLanguage).Custom((value, context) =>
        {
            if (!Language.All.Any(o => o.Id == value))
            {
                context.AddFailure("Invalid Metadata Language value");
            }
        });

        SharedValidator.RuleFor(c => c.PreferredMetadataLanguage)
                       .GreaterThanOrEqualTo(1)
                       .WithMessage("The Metadata Language value cannot be less than 1");

        // Omitted fields from legacy metadata-language clients remain unchanged.
        SharedValidator.RuleFor(c => c.AutomaticAnimeAiringTvdbIds)
                       .Must(BeValidAutomaticScope)
                       .WithMessage("Use * for automatic library discovery, or up to 100 unique positive TVDB series IDs separated by semicolons.");

        SharedValidator.RuleFor(c => c.ReviewedAnimeAiringMappings)
                       .Must(BeValidReviewedMappings)
                       .WithMessage("Use non-overlapping reviewed mappings: TVDB:season:first:last:AniList:MAL, separated by semicolons.");
    }

    private static bool BeValidAutomaticScope(string? value)
    {
        try
        {
            ReviewedAnimeAiringService.ParseAutomaticScope(value);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static bool BeValidReviewedMappings(string? value)
    {
        try
        {
            ReviewedAnimeAiringService.Parse(value);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    protected override MetadataSourceSettingsResource ToResource(IConfigFileProvider configFile, IConfigService model)
    {
        return MetadataSourceSettingsResourceMapper.ToResource(model);
    }
}
