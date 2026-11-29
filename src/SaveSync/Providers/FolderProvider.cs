using Playnite.SDK;
using SaveSync.Common;
using SaveSync.Core.Cloud;
using SaveSync.Settings;
using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Providers
{
    /// <summary>
    /// A folder every PC can reach: a NAS or other network share, or a folder another app keeps in sync. There's no
    /// account: "signing in" is choosing the folder, which each PC remembers in its own data folder (the same share
    /// can have a different path on each PC, such as a drive letter on one and \\nas\games on another).
    /// Syncer keeps the saves in a subfolder named in the settings, created when the chosen folder can be reached.
    /// </summary>
    internal sealed class FolderProvider : CloudProvider
    {
        public const string ProviderId = "folder";

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly object gate = new object();
        private readonly string choicePath;
        private readonly Func<SaveSyncSettings> settings;
        private LocalFolderStore store;

        public FolderProvider(string dataDirectory, Func<SaveSyncSettings> settings)
        {
            choicePath = Path.Combine(dataDirectory, "shared-folder.txt");
            this.settings = settings;
        }

        public override string Id => ProviderId;

        public override string Name => "the shared folder";

        public override string ServiceName => "the shared folder";

        public override string DisplayName => "Shared folder (NAS, network drive)";

        public override string SignInHow => "Pick the folder all your PCs use";

        public override string SignInReasons => "Syncer needs to know which folder your PCs share, such as a folder on a NAS or a network drive.";

        public override string SetupStatus =>
            "Any folder all your PCs can reach works: a NAS or other network share, or a folder another app keeps in sync. " +
            "When it can't be reached, Syncer asks before you play without syncing.";

        public override string NotSignedIn => "Syncer has no shared folder chosen";

        public override string SignInPrompt => "Choose the folder now?";

        public override string SignInButton => "Choose folder";

        public override string SignInVerb => "choose it";

        public override string AccountHeading => "Shared folder";

        public override string SignInLabel => "Choose folder…";

        public override string SignOutLabel => "Forget folder";

        public override string SignOutQuestion =>
            "Stop using this folder on this PC?\n\nSaves stop syncing on this PC until you choose a folder again. Nothing is deleted.";

        public override string NotSignedInStatus => "No folder chosen.";

        public override string SignedInStatus(string account) => $"Using {account}.";

        public override string UncheckedStatus(string problem) => $"Using {ChosenFolder}, but it can't be reached right now: {problem}";

        public override string FolderHeading => "Folder for Syncer";

        public override string FolderHint => "Syncer keeps the saves in a folder with this name inside the shared folder. Use the same name on every PC.";

        public override bool HasStoredSignIn => ChosenFolder != null;

        /// <summary>The store in Syncer's folder inside the chosen one (recreated if either changes).</summary>
        public override ICloudStore Store
        {
            get
            {
                var chosen = ChosenFolder ?? throw new SharedFolderNotChosenException();
                var name = settings().DriveRootFolderName;
                var root = Path.Combine(chosen, string.IsNullOrWhiteSpace(name) ? "PlayniteSaveSync" : name.Trim());
                lock (gate)
                {
                    if (store == null || !string.Equals(store.RootDirectory, root, StringComparison.OrdinalIgnoreCase))
                    {
                        store = new LocalFolderStore(root, createRoot: true);
                    }

                    return store;
                }
            }
        }

        /// <summary>The folder this PC chose, or null.</summary>
        private string ChosenFolder
        {
            get
            {
                try
                {
                    var text = File.Exists(choicePath) ? File.ReadAllText(choicePath, Encoding.UTF8).Trim() : null;
                    return string.IsNullOrEmpty(text) ? null : text;
                }
                catch (IOException)
                {
                    return null;
                }
            }
        }

        public override ProgressOutcome<string> SignIn(IPlayniteAPI api)
        {
            var folder = api.Dialogs.SelectFolder();
            if (string.IsNullOrWhiteSpace(folder))
            {
                return new ProgressOutcome<string>(null, true, null);
            }

            folder = folder.Trim();
            Directory.CreateDirectory(Path.GetDirectoryName(choicePath));
            File.WriteAllText(choicePath, folder, Encoding.UTF8);
            logger.Info($"Shared folder chosen: {folder}");
            return new ProgressOutcome<string>(folder, false, null);
        }

        /// <summary>The chosen folder, once it's been checked that it can be reached.</summary>
        public override Task<string> GetAccountAsync(CancellationToken cancel)
        {
            var chosen = ChosenFolder ?? throw new SharedFolderNotChosenException();
            return Task.Run(() =>
            {
                var check = Task.Run(() => Directory.Exists(chosen));
                if (!check.Wait(LocalFolderStore.DefaultReachTimeout))
                {
                    throw new IOException($"It didn't answer within {LocalFolderStore.DefaultReachTimeout.TotalSeconds:0} seconds.");
                }

                if (!check.Result)
                {
                    throw new DirectoryNotFoundException("It doesn't exist, or this PC can't reach it.");
                }

                return chosen;
            }, cancel);
        }

        public override Task<string> SignOutAsync(CancellationToken cancel)
        {
            if (File.Exists(choicePath))
            {
                File.Delete(choicePath);
            }

            lock (gate)
            {
                store = null;
            }

            return Task.FromResult<string>(null);
        }

        protected override bool IsSignInRequired(Exception error) => error is SharedFolderNotChosenException;
    }

    internal sealed class SharedFolderNotChosenException : Exception
    {
        public SharedFolderNotChosenException() : base("No shared folder is chosen on this PC.") { }
    }
}
