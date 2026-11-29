using Playnite.SDK;
using SaveSync.Common;
using SaveSync.Core.Model;
using SaveSync.Core.Sync;
using SaveSync.Providers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;

namespace SaveSync.Services
{
    /// <summary>The engine's questions as Playnite dialogs. Called from the background thread of a progress dialog.</summary>
    internal sealed class PlaynitePrompts : ISyncPrompts
    {
        private readonly IPlayniteAPI api;
        private readonly CloudProvider provider;

        public PlaynitePrompts(IPlayniteAPI api, CloudProvider provider)
        {
            this.api = api;
            this.provider = provider;
        }

        /// <summary>
        /// The user chose "Sign in now" because Syncer isn't signed in. The launch sync then reports "cancelled";
        /// the caller signs in and runs the launch sync again.
        /// </summary>
        public bool SignInRequested { get; private set; }

        public Task<bool> ConfirmPlayOfflineAsync(SyncTarget target, Exception error)
        {
            if (provider.IsSignInProblem(error))
            {
                var signInChoice = Ui.AskFromBackground(
                    api,
                    $"{provider.NotSignedIn}, so it can't get the latest saves for {target.GameName}.\n\n" +
                    provider.SignInReasons + $"\n\n{provider.SignInPrompt} {provider.SignInHow}, and the game starts afterwards.",
                    MessageBoxImage.Warning,
                    provider.SignInButton,
                    "Play without syncing",
                    "Cancel launch");
                SignInRequested = signInChoice == 0;
                return Task.FromResult(signInChoice == 1);
            }

            var choice = Ui.AskFromBackground(
                api,
                $"Syncer couldn't check {provider.Name} for {target.GameName}:\n{provider.Describe(error)}\n\n" +
                $"Play without syncing? Your saves are uploaded when you quit if {provider.Name} can be reached by then, " +
                "or later from the game's Syncer menu.",
                MessageBoxImage.Warning,
                "Play without syncing",
                "Cancel launch");
            return Task.FromResult(choice == 0);
        }

        public Task<bool> ConfirmPlayWhileActiveElsewhereAsync(SyncTarget target, IReadOnlyList<SessionInfo> sessions)
        {
            var latest = sessions.OrderByDescending(s => s.StartedUtc).First();
            var choice = Ui.AskFromBackground(
                api,
                $"{target.GameName} has been running on {latest.Machine} since {Ui.When(latest.StartedUtc)}.\n\n" +
                "If you play here at the same time, you'll have to choose between the two sets of saves afterwards.",
                MessageBoxImage.Warning,
                "Play anyway",
                "Cancel launch");
            return Task.FromResult(choice == 0);
        }

        public Task<LaunchConflictChoice> ResolveLaunchConflictAsync(SyncConflict conflict)
        {
            var intro = conflict.Reason == ConflictReason.NeverSynced
                ? $"This PC has its own saves for {conflict.Target.GameName}, and they're different from the ones in {provider.Name}."
                : $"The saves for {conflict.Target.GameName} changed both on this PC and in {provider.Name} since this PC last synced.";

            var choice = Ui.AskFromBackground(
                api,
                intro + "\n\n" + Details(conflict) + "\n\nWhichever saves get replaced are backed up first.",
                MessageBoxImage.Warning,
                $"Use the saves from {provider.Name}",
                "Keep this PC's saves",
                "Cancel launch");

            return Task.FromResult(choice == 0 ? LaunchConflictChoice.UseCloud
                : choice == 1 ? LaunchConflictChoice.KeepLocal
                : LaunchConflictChoice.CancelLaunch);
        }

        public Task<ExitConflictChoice> ResolveExitConflictAsync(SyncConflict conflict)
        {
            string intro;
            switch (conflict.Reason)
            {
                case ConflictReason.LocalSavesEmpty:
                    intro = $"The save folder for {conflict.Target.GameName} is empty now, but {provider.Name} has saves. " +
                            "That usually means the save folder setting is wrong, so nothing was uploaded.";
                    break;
                case ConflictReason.NeverSynced:
                    intro = $"This PC's saves for {conflict.Target.GameName} are different from the ones in {provider.Name}, " +
                            "and this PC hasn't synced this game before.";
                    break;
                default:
                    intro = $"While you were playing {conflict.Target.GameName}, another PC uploaded newer saves.";
                    break;
            }

            var choice = Ui.AskFromBackground(
                api,
                intro + "\n\n" + Details(conflict) + $"\n\nWhichever saves get replaced are kept: in {provider.Name}'s history or in this PC's backups.",
                MessageBoxImage.Warning,
                "Upload this PC's saves",
                $"Use the saves from {provider.Name}",
                "Decide later");

            return Task.FromResult(choice == 0 ? ExitConflictChoice.UploadMine
                : choice == 1 ? ExitConflictChoice.TakeCloud
                : ExitConflictChoice.DecideLater);
        }

        private string Details(SyncConflict conflict)
        {
            var remote = conflict.Remote;
            var cloud = $"{Ui.Sentence(provider.Name)}: uploaded by {remote.Machine} {Ui.When(remote.UploadedUtc)}, {remote.FileCount} file(s), {Ui.Size(remote.TotalBytes)}.";
            var local = $"This PC: {conflict.Local.Files.Count} file(s), {Ui.Size(conflict.Local.TotalBytes)}" +
                        (conflict.Base.LastSyncUtc.HasValue ? $", last synced {Ui.When(conflict.Base.LastSyncUtc.Value)}." : ", never synced.");
            return cloud + "\n" + local;
        }
    }
}
