using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Models;
using Playnite.SDK.Plugins;
using SaveSync.Providers;
using SaveSync.Services;
using SaveSync.Settings;
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Controls;

namespace SaveSync
{
    /// <summary>
    /// Syncer: before a synced game starts, get its newest saves from the cloud; after it exits, upload them.
    /// This class only wires Playnite's events and menus to <see cref="SyncCoordinator"/>.
    /// </summary>
    public class SaveSyncPlugin : GenericPlugin
    {
        private const string GameMenuSection = "Syncer";
        private const string MainMenuSection = "@Syncer";

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly SaveSyncSettingsViewModel settings;

        public override Guid Id { get; } = Guid.Parse("809b45c2-c7c2-4b23-8b7f-12302106fcda");

        public SaveSyncPlugin(IPlayniteAPI api) : base(api)
        {
            var dataDirectory = GetPluginUserDataPath();
            Directory.CreateDirectory(dataDirectory);

            settings = new SaveSyncSettingsViewModel(this, api);
            var version = typeof(SaveSyncPlugin).Assembly.GetName().Version.ToString(3);
            var providers = new CloudProviders(
                new GoogleDriveProvider(dataDirectory, () => settings.Settings),
                new OneDriveProvider(dataDirectory, () => settings.Settings),
                new DropboxProvider(dataDirectory, () => settings.Settings),
                new MegaProvider(dataDirectory, () => settings.Settings, version),
                new FolderProvider(dataDirectory, () => settings.Settings));
            Coordinator = new SyncCoordinator(api, providers, () => settings.Settings, dataDirectory);
            Properties = new GenericPluginProperties { HasSettings = true };
        }

        internal SyncCoordinator Coordinator { get; }

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            Safely("starting up", () => Coordinator.OnApplicationStarted());
        }

        public override void OnApplicationStopped(OnApplicationStoppedEventArgs args)
        {
            try
            {
                Coordinator.OnApplicationStopped();
            }
            catch (Exception e)
            {
                // No notifications while Playnite is closing; just log it.
                logger.Error(e, "Syncer failed while finishing its background writes.");
            }
        }

        public override void OnGameStarting(OnGameStartingEventArgs args)
        {
            // Playnite waits for this method before starting the game, and setting CancelStartup stops the launch.
            Safely("getting the latest saves", () => Coordinator.BeforeLaunch(args));
        }

        public override void OnGameStopped(OnGameStoppedEventArgs args)
        {
            Safely("uploading the saves", () => Coordinator.AfterExit(args.Game));
        }

        public override IEnumerable<GameMenuItem> GetGameMenuItems(GetGameMenuItemsArgs args)
        {
            if (args.Games.Count != 1)
            {
                yield break;
            }

            var game = args.Games[0];
            if (Coordinator.ActiveLink(game) == null)
            {
                yield return GameItem("Set up save sync…", () => Coordinator.Configure(game));
                yield break;
            }

            yield return GameItem("Upload saves now", () => Coordinator.UploadNow(game));
            yield return GameItem($"Download saves from {Coordinator.Provider.Name}…", () => Coordinator.DownloadNow(game));
            yield return GameItem("Change save folders…", () => Coordinator.Configure(game));
            yield return GameItem("Open local backups", () => Coordinator.OpenBackups(game));
            yield return GameItem("Stop syncing this game…", () => Coordinator.StopSyncing(game));
        }

        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            yield return new MainMenuItem
            {
                Description = "Settings…",
                MenuSection = MainMenuSection,
                Action = _ => OpenSettingsView(),
            };
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return settings;
        }

        public override UserControl GetSettingsView(bool firstRunSettings)
        {
            return new SaveSyncSettingsView();
        }

        private GameMenuItem GameItem(string description, Action action)
        {
            return new GameMenuItem
            {
                Description = description,
                MenuSection = GameMenuSection,
                Action = _ => Safely(description.TrimEnd('…').ToLowerInvariant(), action),
            };
        }

        /// <summary>Never let a Syncer failure break Playnite: log it and show a notification.</summary>
        private void Safely(string what, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                logger.Error(e, "Syncer failed while " + what + ".");
                PlayniteApi.Notifications.Add(new NotificationMessage(
                    "SaveSync-error-" + Guid.NewGuid(),
                    $"Syncer ran into a problem while {what}: {e.Message}",
                    NotificationType.Error));
            }
        }
    }
}
