using Playnite.SDK;
using Playnite.SDK.Data;
using SaveSync.Common;
using SaveSync.GoogleDrive;
using SaveSync.Providers;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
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
        private int accountCheck;
        private IReadOnlyList<ProviderOption> providerOptions;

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
                if (settings != null)
                {
                    settings.PropertyChanged -= OnSettingChanged;
                }

                settings = value;
                if (settings != null)
                {
                    settings.PropertyChanged += OnSettingChanged;
                }

                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedProviderId));
            }
        }

        public string AccountStatus { get => accountStatus; set => SetValue(ref accountStatus, value); }

        /// <summary>
        /// The cloud services to choose from. Built once: a new list makes WPF's list box drop its selection and
        /// write "nothing" back as the chosen service.
        /// </summary>
        public IReadOnlyList<ProviderOption> ProviderOptions =>
            providerOptions ?? (providerOptions = plugin.Coordinator.Providers.All.Select(p => new ProviderOption(p.Id, p.Name)).ToList());

        /// <summary>The service chosen in the list. An empty choice, which WPF sends when the list's selection is lost, is ignored.</summary>
        public string SelectedProviderId
        {
            get => Provider.Id;
            set
            {
                if (!string.IsNullOrEmpty(value) && value != Settings.CloudProviderId)
                {
                    Settings.CloudProviderId = value;
                }
            }
        }

        // Labels that name the cloud provider chosen in the settings.
        public string AccountHeading => $"{Provider.ServiceName} account";

        public string SignInText => $"Sign in to {Provider.ServiceName}…";

        public string ProviderStatus => Provider.SetupStatus;

        public string FolderHeading => $"{Provider.Name} folder";

        public string FolderHint => $"Saves are stored in this folder in {Provider.Name}. Use the same name on every PC.";

        public string SnapshotsLabel => $"Versions to keep per game in {Provider.Name}";

        public string DefaultMachineName => $"Leave empty to use this PC's name ({Environment.MachineName}).";

        public ICommand SignInCommand { get; }

        public ICommand SignOutCommand { get; }

        /// <summary>The provider chosen in the settings, saved or not yet.</summary>
        private CloudProvider Provider => plugin.Coordinator.Providers.Get(Settings.CloudProviderId);

        public void BeginEdit()
        {
            editingClone = Serialization.GetClone(Settings);
            RefreshProviderLabels();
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
            Settings.CloudProviderId = Provider.Id;
            plugin.SavePluginSettings(Settings);
            if (editingClone != null && plugin.Coordinator.Providers.Get(editingClone.CloudProviderId).Id != Settings.CloudProviderId)
            {
                plugin.Coordinator.OnProviderChanged();
            }
        }

        private void OnSettingChanged(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(SaveSyncSettings.CloudProviderId))
            {
                RefreshProviderLabels();
                RefreshAccountStatus();
            }
        }

        private void RefreshProviderLabels()
        {
            foreach (var label in new[] { nameof(SelectedProviderId), nameof(AccountHeading), nameof(SignInText), nameof(ProviderStatus), nameof(FolderHeading), nameof(FolderHint), nameof(SnapshotsLabel) })
            {
                OnPropertyChanged(label);
            }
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
            // A check that finishes after the user picked another provider mustn't overwrite the newer status.
            var check = Interlocked.Increment(ref accountCheck);
            if (!provider.HasStoredSignIn)
            {
                AccountStatus = "Not signed in.";
                return;
            }

            AccountStatus = $"Checking the {provider.ServiceName} account…";
            Task.Run(async () =>
            {
                string status;
                try
                {
                    var account = await provider.GetAccountAsync(CancellationToken.None).ConfigureAwait(false);
                    status = $"Signed in as {account}.";
                }
                catch (Exception e) when (provider.IsSignInProblem(e))
                {
                    status = "Not signed in: the sign-in expired or was removed. Sign in again.";
                }
                catch (Exception e)
                {
                    status = "Signed in, but the account couldn't be checked: " + provider.Describe(e);
                }

                if (check == Volatile.Read(ref accountCheck))
                {
                    AccountStatus = status;
                }
            });
        }

        private void SignIn()
        {
            Interlocked.Increment(ref accountCheck);
            var account = plugin.Coordinator.SignIn(Provider);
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

            Interlocked.Increment(ref accountCheck);
            var outcome = Ui.Run(api, "Syncer: signing out…", false, cancel => provider.SignOutAsync(cancel));
            AccountStatus = outcome.Error != null ? "Sign-out failed: " + provider.Describe(outcome.Error)
                : outcome.Value != null ? "Not signed in on this PC. " + outcome.Value
                : "Not signed in.";
        }
    }

    /// <summary>A cloud service in the settings' list.</summary>
    public sealed class ProviderOption
    {
        public ProviderOption(string id, string name)
        {
            Id = id;
            Name = name;
        }

        public string Id { get; }

        public string Name { get; }
    }
}
