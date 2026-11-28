using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using SaveSync.Common;
using SaveSync.Configure;
using SaveSync.Core;
using SaveSync.Core.Model;
using SaveSync.Core.Paths;
using SaveSync.Core.Snapshots;
using SaveSync.Core.Sync;
using SaveSync.Providers;
using SaveSync.Settings;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace SaveSync.Services
{
    /// <summary>Connects Playnite's game events and menus to the sync engine.</summary>
    internal sealed class SyncCoordinator
    {
        private const string NotificationPrefix = "SaveSync-";
        private const string SignInNotificationId = NotificationPrefix + "signin";

        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly Regex UnsafeMachineChars = new Regex("[^A-Za-z0-9._-]", RegexOptions.CultureInvariant);

        private readonly IPlayniteAPI api;
        private readonly CloudProviders providers;
        private readonly Func<SaveSyncSettings> settings;
        private readonly string dataDirectory;
        private readonly ConcurrentDictionary<string, LocalStateStore> localStates = new ConcurrentDictionary<string, LocalStateStore>();

        // Sync IDs that have saves in the cloud, fetched at startup, so launching an unlinked game can offer to
        // link it without asking the cloud every time.
        private volatile CloudGameIds cloudGameIds;

        // Marker writes that finish after the game has started; the quit sync waits for them.
        private readonly BackgroundWrites backgroundWrites = new BackgroundWrites();

        public SyncCoordinator(IPlayniteAPI api, CloudProviders providers, Func<SaveSyncSettings> settings, string dataDirectory)
        {
            this.api = api;
            this.providers = providers;
            this.settings = settings;
            this.dataDirectory = dataDirectory;
            Links = new LinkStore(Path.Combine(dataDirectory, "links.json"));
        }

        /// <summary>
        /// The provider the settings choose. Read it once per operation and keep using that one, so a settings
        /// change halfway through doesn't mix two clouds.
        /// </summary>
        public CloudProvider Provider => providers.Get(settings().CloudProviderId);

        public CloudProviders Providers => providers;

        public LinkStore Links { get; }

        public string MachineName
        {
            get
            {
                var name = settings().MachineName;
                name = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim();
                return UnsafeMachineChars.Replace(name, "-").Trim('-', '.', '_');
            }
        }

        public static string GameKey(Game game) => game.Id.ToString();

        /// <summary>Library games get an ID that's the same on every PC (e.g. steam-1245620); games added by hand get one from their name.</summary>
        public static string DefaultSyncId(Game game)
        {
            return game.PluginId != Guid.Empty && !string.IsNullOrWhiteSpace(game.GameId)
                ? SyncIds.ForLibraryGame(game.Source?.Name, game.GameId)
                : SyncIds.ForCustomGame(game.Name);
        }

        public PathContext PathContextFor(Game game)
        {
            string installDirectory = null;
            if (!string.IsNullOrWhiteSpace(game.InstallDirectory))
            {
                installDirectory = api.ExpandGameVariables(game, game.InstallDirectory);
            }

            return PathContext.ForCurrentUser(installDirectory);
        }

        public GameLink ActiveLink(Game game)
        {
            var link = Links.Get(GameKey(game));
            return link != null && link.IsActive ? link : null;
        }

        // ---- Game events -------------------------------------------------------------------------------------------

        public void BeforeLaunch(OnGameStartingEventArgs args)
        {
            var game = args.Game;
            var link = Links.Get(GameKey(game)) ?? OfferToLinkCloudGame(game);
            if (link == null || !link.IsActive)
            {
                return;
            }

            if (!TryGetTarget(game, link, out var target, out var problem))
            {
                if (!StartAnyway(problem))
                {
                    args.CancelStartup = true;
                }

                return;
            }

            // The whole wait the user sees, including Playnite's progress dialog; the engine logs its own steps.
            var watch = Stopwatch.StartNew();
            var provider = Provider;
            ProgressOutcome<LaunchResult> outcome;
            while (true)
            {
                var prompts = new PlaynitePrompts(api, provider);
                outcome = Ui.Run(api, $"Syncer: getting the latest saves for {game.Name}…", true,
                    (cancel, status) => CreateEngine(provider, status).BeforeLaunchAsync(target, prompts, cancel));

                // "Sign in now" in the not-signed-in dialog: the engine stopped without changing anything, so sign in
                // and run the launch sync again. If signing in fails, the same dialog comes back with the other choices.
                if (!prompts.SignInRequested)
                {
                    break;
                }

                SignIn();
            }

            if (outcome.Canceled)
            {
                logger.Info($"{game.Name}: launch sync cancelled by the user; not starting the game.");
                args.CancelStartup = true;
                return;
            }

            if (outcome.Error != null)
            {
                logger.Error(outcome.Error, $"{game.Name}: launch sync failed.");
                if (!StartAnyway("Syncer couldn't sync the saves:\n" + provider.Describe(outcome.Error)))
                {
                    args.CancelStartup = true;
                }

                return;
            }

            logger.Info($"{game.Name}: before launch → {outcome.Value.Outcome} ({watch.ElapsedMilliseconds} ms in all).");
            if (!outcome.Value.ProceedWithLaunch)
            {
                args.CancelStartup = true;
            }
        }

        public void AfterExit(Game game)
        {
            var link = ActiveLink(game);
            if (link != null)
            {
                Upload(game, link, TimeSpan.FromSeconds(Math.Max(0, settings().SettleDelaySeconds)), interactive: false);
            }
        }

        /// <summary>Startup: flag uploads that never finished, and learn which games already have saves in the cloud.</summary>
        public void OnApplicationStarted()
        {
            var provider = Provider;
            logger.Info($"Syncing saves with {provider.Name}.");
            var states = LocalStatesFor(provider);
            foreach (var link in Links.All().Where(l => l.IsActive))
            {
                var state = states.Load(link.SyncId);
                if ((state.SessionOpen || state.PendingUpload) && Guid.TryParse(link.GameKey, out var id))
                {
                    var game = api.Database.Games.Get(id);
                    if (game != null)
                    {
                        NotifyPending(game, state.SessionOpen ? "Playnite closed before they were uploaded." : "An earlier upload didn't finish.");
                    }
                }
            }

            if (provider.HasStoredSignIn)
            {
                Task.Run(RefreshCloudGameIdsAsync);
            }
            else if (Links.All().Any(l => l.IsActive))
            {
                NotifySignIn();
            }
        }

        /// <summary>
        /// Playnite is closing: give the background writes (removing the "playing now" marker, deleting old versions)
        /// a few seconds to finish, so quitting a game and then Playnite right away doesn't leave a marker behind.
        /// </summary>
        public void OnApplicationStopped()
        {
            var watch = Stopwatch.StartNew();
            var finished = Task.Run(() => backgroundWrites.WaitAllAsync(TimeSpan.FromSeconds(5))).Result;
            if (watch.ElapsedMilliseconds > 50 || !finished)
            {
                logger.Info($"Waited {watch.ElapsedMilliseconds} ms for background writes at shutdown" + (finished ? "." : "; some didn't finish."));
            }
        }

        /// <summary>The settings now name another provider: start over with it, as at startup.</summary>
        public void OnProviderChanged()
        {
            var provider = Provider;
            logger.Info($"Syncing saves with {provider.Name} from now on.");
            api.Notifications.Remove(SignInNotificationId);
            if (provider.HasStoredSignIn)
            {
                Task.Run(RefreshCloudGameIdsAsync);
            }
            else if (Links.All().Any(l => l.IsActive))
            {
                NotifySignIn();
            }
        }

        public async Task RefreshCloudGameIdsAsync()
        {
            var provider = Provider;
            try
            {
                var store = provider.Store;
                var ids = new HashSet<string>(await store.ListGameIdsAsync(CancellationToken.None).ConfigureAwait(false), StringComparer.Ordinal);

                // Games set up on this PC that this cloud doesn't have yet, such as after switching to another
                // provider: put their setup there, so other PCs can find them.
                var missing = Links.All()
                    .Where(l => l.IsActive && l.Config != null && !ids.Contains(l.SyncId))
                    .GroupBy(l => l.SyncId, StringComparer.Ordinal)
                    .Select(g => g.First())
                    .ToList();
                foreach (var link in missing)
                {
                    try
                    {
                        var config = link.Config;
                        config.SyncId = link.SyncId;
                        await store.PutConfigAsync(config, CancellationToken.None).ConfigureAwait(false);
                        ids.Add(link.SyncId);
                        logger.Info($"{link.SyncId}: saved its setup to {provider.Name}, which didn't have it.");
                    }
                    catch (Exception e)
                    {
                        logger.Warn(e, $"{link.SyncId}: couldn't save its setup to {provider.Name}.");
                    }
                }

                cloudGameIds = new CloudGameIds(provider.Id, ids);

                // Look up what each set-up game's next launch needs now, so clicking Play doesn't wait for it.
                foreach (var syncId in Links.All().Where(l => l.IsActive && ids.Contains(l.SyncId)).Select(l => l.SyncId).Distinct())
                {
                    try
                    {
                        await store.PrepareAsync(syncId, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception e)
                    {
                        logger.Warn(e, $"{syncId}: couldn't look up its files in {provider.Name} ahead of time.");
                    }
                }
            }
            catch (Exception e)
            {
                logger.Warn(e, $"Couldn't list the games in {provider.Name}.");
                if (provider.IsSignInProblem(e) && Links.All().Any(l => l.IsActive))
                {
                    // The sign-in expired or was removed: say so now rather than at the next game launch.
                    _ = api.MainView.UIDispatcher.BeginInvoke(new Action(NotifySignIn));
                }
            }
        }

        // ---- Sign-in -----------------------------------------------------------------------------------------------

        /// <summary>
        /// Signs in to a provider: the settings' choice, or the given one (the settings page signs in to the one it
        /// shows, which may not be saved yet). Returns the account, or null if it failed (after saying why) or was cancelled.
        /// </summary>
        public string SignIn(CloudProvider provider = null)
        {
            provider = provider ?? Provider;
            var outcome = provider.SignIn(api);
            if (outcome.Canceled)
            {
                return null;
            }

            if (outcome.Error != null)
            {
                logger.Error(outcome.Error, $"{provider.ServiceName} sign-in failed.");
                api.Dialogs.ShowErrorMessage($"{provider.ServiceName} sign-in failed:\n" + provider.Describe(outcome.Error), Ui.Caption);
                return null;
            }

            logger.Info($"Signed in to {provider.ServiceName}.");
            api.Notifications.Remove(SignInNotificationId);
            Task.Run(RefreshCloudGameIdsAsync);
            return outcome.Value;
        }

        /// <summary>Explains that Syncer isn't signed in and offers to sign in. True if the user is signed in afterwards.</summary>
        public bool OfferSignIn(string problem, string declineLabel)
        {
            var provider = Provider;
            var choice = Ui.Ask(api, problem + "\n\n" + provider.SignInReasons + $"\n\n{provider.SignInPrompt} {provider.SignInHow}.",
                MessageBoxImage.Warning, provider.SignInButton, declineLabel);
            return choice == 0 && SignIn() != null;
        }

        /// <summary>"Syncer isn't signed in to Google, so it can't …": the start of a sign-in problem.</summary>
        public string NotSignedIn(string consequence) => $"{Provider.NotSignedIn}, so {consequence}";

        /// <summary>
        /// <see cref="Ui.Run{T}"/> for cloud work. If it fails because Syncer isn't signed in, offers to sign in
        /// (explaining <paramref name="signInProblem"/>) and then runs the work once more.
        /// </summary>
        public ProgressOutcome<T> RunSignedIn<T>(string text, bool cancelable, string signInProblem, Func<CancellationToken, Task<T>> work)
        {
            return RunSignedIn(text, cancelable, signInProblem, (cancel, status) => work(cancel));
        }

        /// <summary><see cref="RunSignedIn{T}(string, bool, string, Func{CancellationToken, Task{T}})"/> whose work can add a line to the dialog.</summary>
        public ProgressOutcome<T> RunSignedIn<T>(string text, bool cancelable, string signInProblem, Func<CancellationToken, Action<string>, Task<T>> work)
        {
            var outcome = Ui.Run(api, text, cancelable, work);
            if (outcome.Error != null && Provider.IsSignInProblem(outcome.Error) && OfferSignIn(signInProblem, "Cancel"))
            {
                outcome = Ui.Run(api, text, cancelable, work);
            }

            return outcome;
        }

        public void RememberCloudGame(string syncId)
        {
            var providerId = Provider.Id;
            var known = cloudGameIds;
            var ids = known != null && known.ProviderId == providerId
                ? new HashSet<string>(known.Ids, StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
            ids.Add(syncId);
            cloudGameIds = new CloudGameIds(providerId, ids);
        }

        // ---- Game menu ---------------------------------------------------------------------------------------------

        public void Configure(Game game)
        {
            if (ConfigureGameWindow.Show(api, this, game))
            {
                ClearNotification(game);
            }
        }

        public void UploadNow(Game game)
        {
            var link = ActiveLink(game);
            if (link != null)
            {
                Upload(game, link, TimeSpan.Zero, interactive: true);
            }
        }

        public void DownloadNow(Game game)
        {
            var link = ActiveLink(game);
            if (link == null)
            {
                return;
            }

            var provider = Provider;
            if (Ui.Ask(api, $"Replace this PC's saves for {game.Name} with the latest ones from {provider.Name}?\n\nThe current saves are backed up first.",
                    MessageBoxImage.Question, "Replace them", "Cancel") != 0)
            {
                return;
            }

            if (!TryGetTarget(game, link, out var target, out var problem))
            {
                api.Dialogs.ShowErrorMessage(problem, Ui.Caption);
                return;
            }

            // Not cancelable: stopping halfway through replacing save files is worse than waiting.
            var outcome = RunSignedIn($"Syncer: downloading the saves for {game.Name}…", false,
                NotSignedIn($"it can't download the saves for {game.Name}."),
                (cancel, status) => CreateEngine(provider, status).DownloadLatestAsync(target, cancel));
            if (outcome.Error != null)
            {
                logger.Error(outcome.Error, $"{game.Name}: download failed.");
                api.Dialogs.ShowErrorMessage("The download failed:\n" + provider.Describe(outcome.Error), Ui.Caption);
                return;
            }

            var result = outcome.Value;
            if (result.NothingInCloud)
            {
                api.Dialogs.ShowMessage($"{Ui.Sentence(provider.Name)} has no saves for {game.Name} yet.", Ui.Caption);
            }
            else if (result.AlreadyUpToDate)
            {
                api.Dialogs.ShowMessage($"This PC already has the latest saves for {game.Name}.", Ui.Caption);
            }
            else
            {
                ClearNotification(game);
                api.Dialogs.ShowMessage(
                    $"Downloaded the saves for {game.Name} uploaded by {result.Remote.Machine} {Ui.When(result.Remote.UploadedUtc)}." +
                    (result.BackupPath != null ? "\n\nThe previous saves are in this game's local backups." : string.Empty),
                    Ui.Caption);
            }
        }

        public void OpenBackups(Game game)
        {
            var link = ActiveLink(game);
            if (link == null)
            {
                return;
            }

            var folder = Path.Combine(dataDirectory, "backups", link.SyncId);
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
        }

        public void StopSyncing(Game game)
        {
            if (Ui.Ask(api, $"Stop syncing the saves for {game.Name} on this PC?\n\nNothing is deleted: the saves stay on this PC and in {Provider.Name}, and you can set it up again later.",
                    MessageBoxImage.Question, "Stop syncing", "Cancel") == 0)
            {
                Links.Remove(GameKey(game));
                ClearNotification(game);
            }
        }

        // ---- Internals ---------------------------------------------------------------------------------------------

        private LocalStateStore LocalStatesFor(CloudProvider provider)
        {
            return localStates.GetOrAdd(provider.Id, _ => new LocalStateStore(Path.Combine(dataDirectory, provider.LocalStateFolder)));
        }

        /// <param name="status">Shows a line under the progress dialog's text; transfers report their progress there.</param>
        private SyncEngine CreateEngine(CloudProvider provider, Action<string> status = null)
        {
            var current = settings();
            return new SyncEngine(
                provider.Store,
                LocalStatesFor(provider),
                new BackupStore(Path.Combine(dataDirectory, "backups"), current.BackupsToKeep),
                new SyncOptions
                {
                    MachineName = MachineName,
                    SnapshotsToKeep = current.SnapshotsToKeep,
                    TempDirectory = Path.Combine(dataDirectory, "temp"),
                    Log = message => logger.Info(message),
                    BackgroundWrites = backgroundWrites,
                    Transfer = status == null ? null : ShowTransfer(status),
                });
        }

        /// <summary>"Uploaded 1.2 MB of 3.4 MB", at most five times a second, and always the last one.</summary>
        private static Action<TransferProgress> ShowTransfer(Action<string> status)
        {
            var sinceShown = Stopwatch.StartNew();
            return progress =>
            {
                var finished = progress.TotalBytes.HasValue && progress.Bytes >= progress.TotalBytes.Value;
                if (!finished && sinceShown.ElapsedMilliseconds < 200)
                {
                    return;
                }

                sinceShown.Restart();
                var verb = progress.Uploading ? "Uploaded" : "Downloaded";
                status(progress.TotalBytes.HasValue
                    ? $"{verb} {Ui.Size(progress.Bytes)} of {Ui.Size(progress.TotalBytes.Value)}"
                    : $"{verb} {Ui.Size(progress.Bytes)}");
            };
        }

        private bool TryGetTarget(Game game, GameLink link, out SyncTarget target, out string problem)
        {
            try
            {
                target = new SyncTarget(link.SyncId, game.Name, link.Config.Resolve(PathContextFor(game)));
                problem = null;
                return true;
            }
            catch (Exception e)
            {
                logger.Warn(e, $"{game.Name}: couldn't resolve the save folders.");
                target = null;
                problem = $"Syncer couldn't work out the save folders for {game.Name}:\n{e.Message}";
                return false;
            }
        }

        private void Upload(Game game, GameLink link, TimeSpan settleDelay, bool interactive, bool offerSignIn = true)
        {
            if (!TryGetTarget(game, link, out var target, out var problem))
            {
                NotifyPending(game, problem);
                return;
            }

            var provider = Provider;
            var outcome = Ui.Run(api, $"Syncer: uploading the saves for {game.Name}…", true, async (cancel, status) =>
            {
                if (settleDelay > TimeSpan.Zero)
                {
                    // Give the game a moment to finish writing its saves.
                    await Task.Delay(settleDelay, cancel).ConfigureAwait(false);
                }

                return await CreateEngine(provider, status).AfterExitAsync(target, new PlaynitePrompts(api, provider), cancel).ConfigureAwait(false);
            });

            if (outcome.Canceled)
            {
                NotifyPending(game, "The upload was cancelled.");
                return;
            }

            var cloudError = outcome.Error ?? (outcome.Value.Outcome == ExitOutcome.CloudUnavailable ? outcome.Value.Error : null);
            if (provider.IsSignInProblem(cloudError))
            {
                logger.Warn(cloudError, $"{game.Name}: upload needs a {provider.ServiceName} sign-in.");
                if (offerSignIn && OfferSignIn(NotSignedIn($"the saves for {game.Name} couldn't be uploaded."), "Later"))
                {
                    Upload(game, link, TimeSpan.Zero, interactive, offerSignIn: false);
                    return;
                }

                NotifyPending(game, provider.NotSignedIn + ".");
                return;
            }

            if (outcome.Error != null)
            {
                logger.Error(outcome.Error, $"{game.Name}: upload failed.");
                NotifyPending(game, "The upload failed: " + provider.Describe(outcome.Error));
                return;
            }

            var result = outcome.Value;
            logger.Info($"{game.Name}: after exit → {result.Outcome}" + (result.Uploaded != null ? $" (revision {result.Uploaded.Revision})." : "."));
            switch (result.Outcome)
            {
                case ExitOutcome.CloudUnavailable:
                    NotifyPending(game, $"{Ui.Sentence(provider.Name)} couldn't be reached: " + provider.Describe(result.Error));
                    return;
                case ExitOutcome.Deferred:
                    NotifyPending(game, result.Error != null ? provider.Describe(result.Error) : "You chose to decide later.");
                    return;
            }

            ClearNotification(game);
            if (interactive)
            {
                api.Dialogs.ShowMessage(
                    result.Outcome == ExitOutcome.Uploaded ? $"Uploaded the saves for {game.Name} to {provider.Name}."
                    : result.Outcome == ExitOutcome.TookCloud ? $"Replaced this PC's saves for {game.Name} with the ones from {provider.Name}. The previous saves are in this game's local backups."
                    : $"Nothing to upload: {provider.Name} already has these saves for {game.Name}.",
                    Ui.Caption);
            }
        }

        /// <summary>When an unlinked library game is launched and the cloud already has its saves (from another PC), offer to link it.</summary>
        private GameLink OfferToLinkCloudGame(Game game)
        {
            var provider = Provider;
            var known = cloudGameIds;
            if (known == null || known.ProviderId != provider.Id || game.PluginId == Guid.Empty)
            {
                return null;
            }

            var syncId = DefaultSyncId(game);
            if (!known.Ids.Contains(syncId))
            {
                return null;
            }

            var choice = Ui.Ask(api,
                $"{Ui.Sentence(provider.Name)} has saves for {game.Name} from another PC.\n\nSync this game on this PC too? Its saves are downloaded now and uploaded when you quit.",
                MessageBoxImage.Question, "Sync it", "Never for this game", "Not now");
            if (choice == 1)
            {
                Links.Save(new GameLink { GameKey = GameKey(game), GameName = game.Name, Ignored = true });
            }

            if (choice != 0)
            {
                return null;
            }

            var outcome = Ui.Run(api, $"Syncer: reading the setup for {game.Name} from {provider.Name}…", true,
                cancel => provider.Store.GetConfigAsync(syncId, cancel));
            if (outcome.Canceled)
            {
                return null;
            }

            if (outcome.Error != null || outcome.Value == null || outcome.Value.Roots.Count == 0)
            {
                api.Dialogs.ShowErrorMessage(
                    $"Couldn't read this game's setup from {provider.Name}" + (outcome.Error != null ? ":\n" + provider.Describe(outcome.Error) : ".") +
                    "\n\nYou can set it up from the game's Syncer menu.",
                    Ui.Caption);
                return null;
            }

            var link = new GameLink { GameKey = GameKey(game), GameName = game.Name, SyncId = syncId, Config = outcome.Value };
            Links.Save(link);
            return link;
        }

        private bool StartAnyway(string problem)
        {
            return Ui.Ask(api, problem + "\n\nStart the game anyway, without syncing?", MessageBoxImage.Error, "Start anyway", "Cancel launch") == 0;
        }

        private void NotifyPending(Game game, string reason)
        {
            api.Notifications.Add(new NotificationMessage(
                NotificationPrefix + game.Id,
                $"Syncer: the latest saves for {game.Name} aren't in {Provider.Name} yet. {reason} Click here to upload them now.",
                NotificationType.Error,
                () => UploadNow(game)));
        }

        private void ClearNotification(Game game)
        {
            api.Notifications.Remove(NotificationPrefix + game.Id);
        }

        private void NotifySignIn()
        {
            api.Notifications.Add(new NotificationMessage(
                SignInNotificationId,
                NotSignedIn($"your games' saves aren't syncing. Click here to {Provider.SignInVerb}."),
                NotificationType.Error,
                () => SignIn()));
        }

        /// <summary>The sync IDs one provider has saves for.</summary>
        private sealed class CloudGameIds
        {
            public CloudGameIds(string providerId, HashSet<string> ids)
            {
                ProviderId = providerId;
                Ids = ids;
            }

            public string ProviderId { get; }

            public HashSet<string> Ids { get; }
        }
    }
}
