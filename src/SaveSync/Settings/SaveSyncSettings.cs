using Playnite.SDK;
using Playnite.SDK.Data;
using SaveSync.GoogleDrive;
using System.Collections.Generic;

namespace SaveSync.Settings
{
    public class SaveSyncSettings : ObservableObject
    {
        private string driveRootFolderName = "PlayniteSaveSync";
        private bool probeLaunch = true;
        private bool probeExit = true;

        public string DriveRootFolderName { get => driveRootFolderName; set => SetValue(ref driveRootFolderName, value); }

        /// <summary>Phase 0: ask on every launch whether to delay or cancel it.</summary>
        public bool ProbeLaunch { get => probeLaunch; set => SetValue(ref probeLaunch, value); }

        /// <summary>Phase 0: show a 3-second progress dialog after a game exits.</summary>
        public bool ProbeExit { get => probeExit; set => SetValue(ref probeExit, value); }
    }

    public class SaveSyncSettingsViewModel : ObservableObject, ISettings
    {
        private readonly SaveSyncPlugin plugin;
        private SaveSyncSettings editingClone;
        private SaveSyncSettings settings;

        public SaveSyncSettings Settings
        {
            get => settings;
            set
            {
                settings = value;
                OnPropertyChanged();
            }
        }

        /// <summary>Shown on the settings page: whether google-client.json was found next to the DLL.</summary>
        public string GoogleClientStatus => GoogleClientConfig.Describe(GoogleClientConfig.DefaultPath);

        public SaveSyncSettingsViewModel(SaveSyncPlugin plugin)
        {
            this.plugin = plugin;
            Settings = plugin.LoadPluginSettings<SaveSyncSettings>() ?? new SaveSyncSettings();
        }

        public void BeginEdit()
        {
            editingClone = Serialization.GetClone(Settings);
            OnPropertyChanged(nameof(GoogleClientStatus));
        }

        public void CancelEdit()
        {
            Settings = editingClone;
        }

        public void EndEdit()
        {
            Settings.DriveRootFolderName = Settings.DriveRootFolderName?.Trim() ?? string.Empty;
            plugin.SavePluginSettings(Settings);
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();
            if (string.IsNullOrWhiteSpace(Settings.DriveRootFolderName))
            {
                errors.Add("The Google Drive folder name can't be empty.");
            }
            else if (Settings.DriveRootFolderName.IndexOfAny(new[] { '/', '\\', '\'' }) >= 0)
            {
                errors.Add("The Google Drive folder name can't contain / \\ or '.");
            }

            return errors.Count == 0;
        }
    }
}
