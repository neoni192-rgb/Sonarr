import { useCallback } from 'react';
import {
  useManageSettings,
  useSaveSettings,
  useSettings,
} from 'Settings/useSettings';

export interface MetadataSourceSettingsModel {
  preferredMetadataLanguage: number;
  enableAnimeAiringIntegration: boolean;
  enableAnimeAiringRecoverySearch: boolean;
  automaticAnimeAiringTvdbIds: string;
  reviewedAnimeAiringMappings: string;
}

const PATH = '/settings/metadata';

export const useMetadataSourceSettingsValues = () => {
  const { data } = useSettings<MetadataSourceSettingsModel>(PATH);

  return data;
};

export const useMetadataSourceSettings = () => {
  return useSettings<MetadataSourceSettingsModel>(PATH);
};

export const useManageMetadataSourceSettings = () => {
  return useManageSettings<MetadataSourceSettingsModel>(PATH);
};

export const useSaveMetadataSourceSettings = (onSuccess?: () => void) => {
  const { save, isSaving, saveError } =
    useSaveSettings<Pick<MetadataSourceSettingsModel, 'preferredMetadataLanguage'>>(
      PATH,
      onSuccess
    );

  const saveSettings = useCallback(
    (changes: Pick<MetadataSourceSettingsModel, 'preferredMetadataLanguage'>) => {
      save(changes);
    },
    [save]
  );

  return { saveSettings, isSaving, saveError };
};
