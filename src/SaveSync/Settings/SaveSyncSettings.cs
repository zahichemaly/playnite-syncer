using Playnite.SDK;
using Playnite.SDK.Data;
using SaveSync.Common;
using SaveSync.GoogleDrive;
using SaveSync.Providers;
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
        private string cloudProviderId = GoogleDriveProvider.ProviderId;
        private string driveRootFolderName = GoogleDriveStore.DefaultRootFolderName;
        private string machineName = string.Empty;
        private int snapshotsToKeep = 10;
        private int backupsToKeep = 5;
        private int settleDelaySeconds = 3;

        /// <summary>
        /// The cloud this PC syncs with, by <see cref="CloudProvider.Id"/>. Settings saved before there was a choice
        /// don't have it, so they get Google Drive, which was the only provider then.
        /// </summary>
        public string CloudProviderId { get => cloudProviderId; set => SetValue(ref cloudProviderId, value); }

        /// <summary>
        /// The folder the saves are kept in, in whichever cloud is chosen. Named after Drive because it was the only
        /// provider when this setting was added; renaming it would lose the saved value.
        /// </summary>
        public string DriveRootFolderName { get => driveRootFolderName; set => SetValue(ref driveRootFolderName, value); }

        /// <summary>Shown to other PCs ("playing on …", "uploaded by …"). Empty = the Windows computer name.</summary>
        public string MachineName { get => machineName; set => SetValue(ref machineName, value); }

        /// <summary>Snapshots kept per game in the cloud.</summary>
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

        // Labels that name the cloud provider in use.
        public string AccountHeading => $"{Provider.ServiceName} account";

        public string SignInText => $"Sign in to {Provider.ServiceName}…";

        public string ProviderStatus => Provider.SetupStatus;

        public string FolderHeading => $"{Provider.Name} folder";

        public string FolderHint => $"Saves are stored in this folder in {Provider.Name}. Use the same name on every PC.";

        public string SnapshotsLabel => $"Versions to keep per game in {Provider.Name}";

        public string DefaultMachineName => $"Leave empty to use this PC's name ({Environment.MachineName}).";

        public ICommand SignInCommand { get; }

        public ICommand SignOutCommand { get; }

        private CloudProvider Provider => plugin.Coordinator.Provider;

        public void BeginEdit()
        {
            editingClone = Serialization.GetClone(Settings);
            foreach (var label in new[] { nameof(AccountHeading), nameof(SignInText), nameof(ProviderStatus), nameof(FolderHeading), nameof(FolderHint), nameof(SnapshotsLabel) })
            {
                OnPropertyChanged(label);
            }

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
            var provider = Provider;
            var folder = Settings.DriveRootFolderName?.Trim();
            if (string.IsNullOrEmpty(folder))
            {
                errors.Add($"The {provider.Name} folder name can't be empty.");
            }
            else if (folder.IndexOfAny(new[] { '/', '\\', '\'' }) >= 0)
            {
                errors.Add($"The {provider.Name} folder name can't contain / \\ or '.");
            }

            if (Settings.SnapshotsToKeep < 1 || Settings.SnapshotsToKeep > 100)
            {
                errors.Add($"Keep between 1 and 100 versions in {provider.Name}.");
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
            var provider = Provider;
            if (!provider.HasStoredSignIn)
            {
                AccountStatus = "Not signed in.";
                return;
            }

            AccountStatus = $"Checking the {provider.ServiceName} account…";
            Task.Run(async () =>
            {
                try
                {
                    var account = await provider.GetAccountAsync(CancellationToken.None).ConfigureAwait(false);
                    AccountStatus = $"Signed in as {account}.";
                }
                catch (Exception e) when (provider.IsSignInProblem(e))
                {
                    AccountStatus = "Not signed in: the sign-in expired or was removed. Sign in again.";
                }
                catch (Exception e)
                {
                    AccountStatus = "Signed in, but the account couldn't be checked: " + provider.Describe(e);
                }
            });
        }

        private void SignIn()
        {
            var account = plugin.Coordinator.SignIn();
            if (account != null)
            {
                AccountStatus = $"Signed in as {account}.";
            }
            else
            {
                RefreshAccountStatus();
            }
        }

        private void SignOut()
        {
            var provider = Provider;
            if (Ui.Ask(api, $"Sign out of {provider.ServiceName} on this PC?\n\nSaves stop syncing on this PC until you sign in again. Nothing is deleted.",
                    MessageBoxImage.Question, "Sign out", "Cancel") != 0)
            {
                return;
            }

            var outcome = Ui.Run(api, "Syncer: signing out…", false, async cancel =>
            {
                await provider.SignOutAsync(cancel).ConfigureAwait(false);
                return true;
            });
            AccountStatus = outcome.Error == null ? "Not signed in." : "Sign-out failed: " + provider.Describe(outcome.Error);
        }
    }
}
