import React, { useCallback } from 'react';
import Alert from 'Components/Alert';
import FieldSet from 'Components/FieldSet';
import Form from 'Components/Form/Form';
import FormInput from 'Components/Form/FormInput';
import FormInputHelpText from 'Components/Form/FormInputHelpText';
import FormLabel from 'Components/Form/FormLabel';
import FormRow from 'Components/Form/FormRow';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import PageContentBody from 'Components/Page/PageContentBody';
import PageHeading from 'Components/Page/PageHeading';
import { inputTypes, kinds } from 'Helpers/Props';
import settingsStyles from 'Settings/Settings.module.css';
import SettingsPage from 'Settings/SettingsPage';
import { InputChanged } from 'typings/inputs';
import translate from 'Utilities/String/translate';
import TheTvdb from './TheTvdb';
import { useManageMetadataSourceSettings } from './useMetadataSourceSettings';

function MetadataSourceSettings() {
  const {
    isFetching,
    isFetched,
    error,
    hasPendingChanges,
    hasSettings,
    settings,
    isSaving,
    validationErrors,
    validationWarnings,
    saveSettings,
    updateSetting,
  } = useManageMetadataSourceSettings();

  const handleInputChange = useCallback(
    ({ name, value }: InputChanged) => {
      if (name === 'preferredMetadataLanguage' && typeof value === 'number') {
        updateSetting(name, value);
      } else if (
        (name === 'enableAnimeAiringIntegration' ||
          name === 'enableAnimeAiringRecoverySearch') &&
        typeof value === 'boolean'
      ) {
        updateSetting(name, value);
      } else if (
        (name === 'automaticAnimeAiringTvdbIds' ||
          name === 'reviewedAnimeAiringMappings') &&
        typeof value === 'string'
      ) {
        updateSetting(name, value);
      }
    },
    [updateSetting]
  );

  const handleSavePress = useCallback(() => {
    saveSettings();
  }, [saveSettings]);

  return (
    <SettingsPage
      title={translate('MetadataSourceSettings')}
      hasPendingChanges={hasPendingChanges}
      isSaving={isSaving}
      onSavePress={handleSavePress}
    >
      <PageContentBody>
        <div className={settingsStyles.section}>
          <PageHeading
            scope={translate('Settings')}
            title={translate('MetadataSource')}
          />

          {isFetching && !isFetched ? <LoadingIndicator /> : null}

          {!isFetching && error ? (
            <Alert kind={kinds.DANGER}>
              {translate('MetadataSourceSettingsLoadError')}
            </Alert>
          ) : null}

          {hasSettings && isFetched && !error ? (
            <Form
              id="metadataSourceSettings"
              validationErrors={validationErrors}
              validationWarnings={validationWarnings}
            >
              <FieldSet legend={translate('Options')}>
                <FormRow>
                  <FormLabel>
                    {translate('PreferredMetadataLanguage')}
                  </FormLabel>

                  <FormInputHelpText
                    text={translate('PreferredMetadataLanguageHelpText')}
                  />
                  <FormInput
                    type={inputTypes.LANGUAGE_SELECT}
                    name="preferredMetadataLanguage"
                    includeAny={false}
                    onChange={handleInputChange}
                    {...settings.preferredMetadataLanguage}
                  />
                </FormRow>
              </FieldSet>

              <FieldSet legend={translate('SnxAnimeAiring')}>
                <FormRow>
                  <FormLabel>{translate('SnxEnableAnimeAiring')}</FormLabel>
                  <FormInputHelpText
                    text={translate('SnxEnableAnimeAiringHelp')}
                  />
                  <FormInput
                    type={inputTypes.CHECK}
                    name="enableAnimeAiringIntegration"
                    onChange={handleInputChange}
                    {...settings.enableAnimeAiringIntegration}
                  />
                </FormRow>

                <FormRow>
                  <FormLabel>{translate('SnxAnimeRecoverySearch')}</FormLabel>
                  <FormInputHelpText
                    text={translate('SnxAnimeRecoverySearchHelp')}
                  />
                  <FormInput
                    type={inputTypes.CHECK}
                    name="enableAnimeAiringRecoverySearch"
                    onChange={handleInputChange}
                    {...settings.enableAnimeAiringRecoverySearch}
                  />
                </FormRow>

                <FormRow>
                  <FormLabel>{translate('SnxAutomaticAnimeScope')}</FormLabel>
                  <FormInputHelpText
                    text={translate('SnxAutomaticAnimeScopeHelp')}
                  />
                  <FormInput
                    type={inputTypes.TEXT}
                    name="automaticAnimeAiringTvdbIds"
                    onChange={handleInputChange}
                    {...settings.automaticAnimeAiringTvdbIds}
                  />
                </FormRow>

                <FormRow>
                  <FormLabel>{translate('SnxReviewedAnimeMappings')}</FormLabel>
                  <FormInputHelpText
                    text={translate('SnxReviewedAnimeMappingsHelp')}
                  />
                  <FormInput
                    type={inputTypes.TEXT}
                    name="reviewedAnimeAiringMappings"
                    onChange={handleInputChange}
                    {...settings.reviewedAnimeAiringMappings}
                  />
                </FormRow>
              </FieldSet>
            </Form>
          ) : null}

          <FieldSet legend={translate('Source')}>
            <TheTvdb />
          </FieldSet>
        </div>
      </PageContentBody>
    </SettingsPage>
  );
}

export default MetadataSourceSettings;
