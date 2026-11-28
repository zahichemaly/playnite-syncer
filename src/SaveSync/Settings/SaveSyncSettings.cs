using Playnite.SDK;
using Playnite.SDK.Data;
using SaveSync.Common;
using SaveSync.GoogleDrive;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace SaveSync.Settings
{
    public class SaveSyncSettings : ObservableObject
    {
        private string driveRootFolderName = GoogleDriveStore.DefaultRootFolderName;
        private string machineName = string.Empty;
        private int snapshotsToKeep = 10;
        private int backupsToKeep = 5;
        private int settleDelaySeconds = 3;

        public string DriveRootFolderName { get => driveRootFolderName; set => SetValue(ref driveRootFolderName, value); }

        /// <summary>Shown to other PCs ("playing on …", "uploaded by …"). Empty = the Windows computer name.</summary>
        public string MachineName { get => machineName; set => SetValue(ref machineName, value); }

        /// <summary>Snapshots kept per game in Google Drive.</summary>
        public int SnapshotsToKeep { get => snapshotsToKeep; set => SetValue(ref snapshotsToKeep, value); }

        /// <summary>Local backups kept per game, taken before saves are replaced.</summary>
        public int BackupsToKeep { get => backupsToKeep; set => SetValue(ref backupsToKeep, value); }

        /// <summary>Wait after a game exits before reading its saves, in case it's still writing them.</summary>
        public int SettleDelaySeconds { get => settleDelaySeconds; set => SetValue(ref settleDelaySeconds, value); }
    }

    public class SaveSyncSettingsViewModel : ObservableObject, ISettings
    {
        private readonly SaveSyncPlugin plugin;
        private readonly IPlayniteAPI api;
        private SaveSyncSettings editingClone;
        private SaveSyncSettings settings;
        private string accountStatus = string.Empty;

        public SaveSyncSettingsViewModel(SaveSyncPlugin plugin, IPlayniteAPI api)
        {
            this.plugin = plugin;
            this.api = api;
            Settings = plugin.LoadPluginSettings<SaveSyncSettings>() ?? new SaveSyncSettings();
            SignInCommand = new DelegateCommand(SignIn);
            SignOutCommand = new DelegateCommand(SignOut);
        }

        public SaveSyncSettings Settings
        {
            get => settings;
            set
            {
                settings = value;
                OnPropertyChanged();
            }
        }

        public string AccountStatus { get => accountStatus; set => SetValue(ref accountStatus, value); }

        public string GoogleClientStatus => GoogleClientConfig.Describe(GoogleClientConfig.DefaultPath);

        public string DefaultMachineName => $"Leave empty to use this PC's name ({Environment.MachineName}).";

        public ICommand SignInCommand { get; }

        public ICommand SignOutCommand { get; }

        public void BeginEdit()
        {
            editingClone = Serialization.GetClone(Settings);
            OnPropertyChanged(nameof(GoogleClientStatus));
            RefreshAccountStatus();
        }

        public void CancelEdit()
        {
            Settings = editingClone;
        }

        public void EndEdit()
        {
            Settings.DriveRootFolderName = Settings.DriveRootFolderName?.Trim() ?? string.Empty;
            Settings.MachineName = Settings.MachineName?.Trim() ?? string.Empty;
            plugin.SavePluginSettings(Settings);
        }

        public bool VerifySettings(out List<string> errors)
        {
            errors = new List<string>();
            var folder = Settings.DriveRootFolderName?.Trim();
            if (string.IsNullOrEmpty(folder))
            {
                errors.Add("The Google Drive folder name can't be empty.");
            }
            else if (folder.IndexOfAny(new[] { '/', '\\', '\'' }) >= 0)
            {
                errors.Add("The Google Drive folder name can't contain / \\ or '.");
            }

            if (Settings.SnapshotsToKeep < 1 || Settings.SnapshotsToKeep > 100)
            {
                errors.Add("Keep between 1 and 100 versions in Google Drive.");
            }

            if (Settings.BackupsToKeep < 1 || Settings.BackupsToKeep > 50)
            {
                errors.Add("Keep between 1 and 50 local backups.");
            }

            if (Settings.SettleDelaySeconds < 0 || Settings.SettleDelaySeconds > 60)
            {
                errors.Add("The wait after a game closes must be between 0 and 60 seconds.");
            }

            return errors.Count == 0;
        }

        private void RefreshAccountStatus()
        {
            if (!plugin.Google.HasStoredSignIn)
            {
                AccountStatus = "Not signed in.";
                return;
            }

            AccountStatus = "Checking the Google account…";
            Task.Run(async () =>
            {
                try
                {
                    var user = await plugin.Google.GetUserAsync(CancellationToken.None).ConfigureAwait(false);
                    AccountStatus = $"Signed in as {user}.";
                }
                catch (Exception e)
                {
                    AccountStatus = "Signed in, but Google couldn't be reached: " + Ui.Describe(e);
                }
            });
        }

        private void SignIn()
        {
            var outcome = Ui.Run(api, "Save Sync: waiting for you to sign in to Google in your browser… (Cancel to stop waiting)", true,
                cancel => plugin.Google.SignInAsync(cancel));
            if (outcome.Canceled)
            {
                return;
            }

            if (outcome.Error != null)
            {
                AccountStatus = "Sign-in failed.";
                api.Dialogs.ShowErrorMessage("Google sign-in failed:\n" + Ui.Describe(outcome.Error), Ui.Caption);
                return;
            }

            AccountStatus = $"Signed in as {outcome.Value}.";
            Task.Run(plugin.Coordinator.RefreshCloudGameIdsAsync);
        }

        private void SignOut()
        {
            if (Ui.Ask(api, "Sign out of Google on this PC?\n\nSaves stop syncing on this PC until you sign in again. Nothing is deleted.",
                    MessageBoxImage.Question, "Sign out", "Cancel") != 0)
            {
                return;
            }

            var outcome = Ui.Run(api, "Save Sync: signing out…", false, cancel => plugin.Google.SignOutAsync(cancel));
            AccountStatus = outcome.Error == null ? "Not signed in." : "Sign-out failed: " + Ui.Describe(outcome.Error);
        }
    }
}
