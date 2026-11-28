using Playnite.SDK;
using Playnite.SDK.Events;
using Playnite.SDK.Plugins;
using SaveSync.Settings;
using SaveSync.Spike;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace SaveSync
{
    public class SaveSyncPlugin : GenericPlugin
    {
        private const string DialogCaption = "Save Sync – Phase 0";
        private const string MenuSection = "@Save Sync (Phase 0)";

        private static readonly ILogger logger = LogManager.GetLogger();

        private readonly SaveSyncSettingsViewModel settings;
        private readonly DriveProbe driveProbe;

        // Measures, per game, the time from OnGameStarting to the later events.
        private readonly ConcurrentDictionary<Guid, Stopwatch> launchTimers = new ConcurrentDictionary<Guid, Stopwatch>();

        public override Guid Id { get; } = Guid.Parse("809b45c2-c7c2-4b23-8b7f-12302106fcda");

        public SaveSyncPlugin(IPlayniteAPI api) : base(api)
        {
            settings = new SaveSyncSettingsViewModel(this);
            Properties = new GenericPluginProperties { HasSettings = true };
            PhaseLog.Init(GetPluginUserDataPath());
            driveProbe = new DriveProbe(api, () => settings.Settings, GetPluginUserDataPath(), DialogCaption);
        }

        public override void OnApplicationStarted(OnApplicationStartedEventArgs args)
        {
            PhaseLog.Write($"Playnite started. Mode={PlayniteApi.ApplicationInfo.Mode}, plugin {GetType().Assembly.GetName().Version}");
        }

        public override void OnGameStarting(OnGameStartingEventArgs args)
        {
            var timer = Stopwatch.StartNew();
            launchTimers[args.Game.Id] = timer;
            PhaseLog.Write(
                $"OnGameStarting ENTER game='{args.Game.Name}' Id={args.Game.Id} GameId={args.Game.GameId} " +
                $"PluginId={args.Game.PluginId} action='{args.SourceAction?.Name}' installDir='{args.Game.InstallDirectory}'");

            try
            {
                if (settings.Settings.ProbeLaunch)
                {
                    RunLaunchProbe(args, timer);
                }
                else
                {
                    PhaseLog.Write("Launch probe is turned off.");
                }
            }
            catch (Exception e)
            {
                PhaseLog.Write("Launch probe failed: " + e);
            }

            PhaseLog.Write($"OnGameStarting EXIT after {timer.ElapsedMilliseconds} ms, CancelStartup={args.CancelStartup}");
        }

        private void RunLaunchProbe(OnGameStartingEventArgs args, Stopwatch timer)
        {
            const string delay = "Delay 10 s, then launch";
            const string cancel = "Cancel the launch";
            const string launchNow = "Launch now";

            var choice = PlayniteApi.Dialogs.ShowMessage(
                $"Phase 0 launch probe for '{args.Game.Name}'.\n\n" +
                "• Delay 10 s: shows a progress dialog first, like a save download would. " +
                "Press Cancel in that dialog to test cancelling a launch mid-download.\n" +
                "• Cancel the launch: sets CancelStartup straight away.\n" +
                "• Launch now: does nothing.",
                DialogCaption,
                MessageBoxImage.Question,
                new List<MessageBoxOption>
                {
                    new MessageBoxOption(delay, true, false),
                    new MessageBoxOption(cancel, false, false),
                    new MessageBoxOption(launchNow, false, true),
                });

            PhaseLog.Write($"Launch probe choice: '{choice?.Title}' (after {timer.ElapsedMilliseconds} ms)");

            if (choice?.Title == cancel)
            {
                args.CancelStartup = true;
                PhaseLog.Write("CancelStartup set to true directly.");
                return;
            }

            if (choice?.Title != delay)
            {
                return;
            }

            var result = PlayniteApi.Dialogs.ActivateGlobalProgress(progress =>
            {
                PhaseLog.Write("Launch probe: progress action started.");
                progress.IsIndeterminate = false;
                progress.ProgressMaxValue = 100;
                for (var i = 0; i < 100; i++)
                {
                    if (progress.CancelToken.IsCancellationRequested)
                    {
                        PhaseLog.Write($"Launch probe: progress action saw Cancel at {i / 10.0:0.0} s.");
                        return;
                    }

                    progress.CurrentProgressValue = i;
                    progress.Text = $"Simulating save download… {10 - i / 10} s left";
                    Thread.Sleep(100);
                }

                PhaseLog.Write("Launch probe: progress action finished.");
            }, new GlobalProgressOptions("Simulating save download…", true) { IsIndeterminate = false });

            PhaseLog.Write(
                $"Launch probe: ActivateGlobalProgress returned after {timer.ElapsedMilliseconds} ms. " +
                $"Canceled={result.Canceled}, Error={result.Error?.Message ?? "none"}");

            if (result.Canceled)
            {
                args.CancelStartup = true;
                PhaseLog.Write("CancelStartup set to true because the progress dialog was cancelled.");
            }
        }

        public override void OnGameStarted(OnGameStartedEventArgs args)
        {
            PhaseLog.Write(
                $"OnGameStarted game='{args.Game.Name}' pid={args.StartedProcessId} " +
                $"{SinceStarting(args.Game.Id)}");
        }

        public override void OnGameStartupCancelled(OnGameStartupCancelledEventArgs args)
        {
            PhaseLog.Write($"OnGameStartupCancelled game='{args.Game.Name}' {SinceStarting(args.Game.Id)}");
        }

        public override void OnGameStopped(OnGameStoppedEventArgs args)
        {
            var timer = Stopwatch.StartNew();
            PhaseLog.Write(
                $"OnGameStopped ENTER game='{args.Game.Name}' ElapsedSeconds={args.ElapsedSeconds} " +
                $"ManuallyStopped={args.ManuallyStopped} {SinceStarting(args.Game.Id)}");

            try
            {
                if (settings.Settings.ProbeExit)
                {
                    var result = PlayniteApi.Dialogs.ActivateGlobalProgress(progress =>
                    {
                        PhaseLog.Write("Exit probe: progress action started.");
                        for (var i = 0; i < 30 && !progress.CancelToken.IsCancellationRequested; i++)
                        {
                            Thread.Sleep(100);
                        }
                    }, new GlobalProgressOptions($"Simulating save upload for {args.Game.Name}…", true));

                    PhaseLog.Write($"Exit probe: ActivateGlobalProgress returned. Canceled={result.Canceled}, Error={result.Error?.Message ?? "none"}");
                }
            }
            catch (Exception e)
            {
                PhaseLog.Write("Exit probe failed: " + e);
            }

            PhaseLog.Write($"OnGameStopped EXIT after {timer.ElapsedMilliseconds} ms");
        }

        public override IEnumerable<MainMenuItem> GetMainMenuItems(GetMainMenuItemsArgs args)
        {
            yield return MenuItem("Sign in to Google…", driveProbe.SignIn);
            yield return MenuItem("Show signed-in account", driveProbe.ShowAccount);
            yield return MenuItem("Upload a probe file", driveProbe.UploadProbeFile);
            yield return MenuItem("List and read probe files", driveProbe.ListProbeFiles);
            yield return MenuItem("Sign out (revoke access)", driveProbe.SignOut);
            yield return MenuItem("Open the Phase 0 log", OpenLog);
        }

        private static MainMenuItem MenuItem(string description, Action action)
        {
            return new MainMenuItem
            {
                Description = description,
                MenuSection = MenuSection,
                Action = _ => action(),
            };
        }

        private void OpenLog()
        {
            if (PhaseLog.FilePath == null || !System.IO.File.Exists(PhaseLog.FilePath))
            {
                PlayniteApi.Dialogs.ShowMessage("The Phase 0 log is empty so far.", DialogCaption);
                return;
            }

            Process.Start(new ProcessStartInfo(PhaseLog.FilePath) { UseShellExecute = true });
        }

        private string SinceStarting(Guid gameId)
        {
            return launchTimers.TryGetValue(gameId, out var timer)
                ? $"({timer.ElapsedMilliseconds} ms after OnGameStarting)"
                : "(no OnGameStarting seen)";
        }

        public override ISettings GetSettings(bool firstRunSettings)
        {
            return settings;
        }

        public override UserControl GetSettingsView(bool firstRunSettings)
        {
            return new SaveSyncSettingsView();
        }
    }
}
