using SaveSync.Core.Cloud;
using SaveSync.Core.Model;
using SaveSync.Core.Snapshots;
using SaveSync.Core.Sync;
using SaveSync.Core.Tests.Support;
using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.Core.Tests
{
    /// <summary>
    /// Two simulated PCs ("A" and "B") with their own save folders and plugin data, sharing one cloud folder.
    /// Each test is a story of play sessions; the engine is the real one.
    /// </summary>
    public class TwoPcSimulationTests : IDisposable
    {
        private readonly TempDir temp = new TempDir();
        private readonly FakeClock clock = new FakeClock();
        private readonly LocalFolderStore folder;
        private readonly FaultyStore cloud;
        private readonly TestPc a;
        private readonly TestPc b;

        public TwoPcSimulationTests()
        {
            Directory.CreateDirectory(temp.Sub("cloud"));
            folder = new LocalFolderStore(temp.Sub("cloud"));
            cloud = new FaultyStore(folder);
            a = new TestPc("PC-A", temp, cloud, clock, snapshotsToKeep: 3);
            b = new TestPc("PC-B", temp, cloud, clock, snapshotsToKeep: 3);
        }

        public void Dispose() => temp.Dispose();

        [Fact]
        public async Task AStoreRefusingTheStateWrite_IsTreatedLikeANewRevision_AndTheUploadIsRetried()
        {
            a.WriteSave("slot1.sav", "A: chapter 1");
            cloud.RejectNextPutState = true;

            var exit = await a.ExitAsync();

            // Decided again; nothing had really changed, so the second attempt uploads. The first attempt's snapshot is gone.
            Assert.Equal(ExitOutcome.Uploaded, exit.Outcome);
            Assert.Equal(1, exit.Uploaded.Revision);
            var snapshots = await cloud.ListSnapshotsAsync(TestPc.GameSyncId, CancellationToken.None);
            Assert.Equal(new[] { exit.Uploaded.Snapshot }, snapshots.Select(s => s.Name));
        }

        [Fact]
        public async Task UploadsAndDownloads_ReportTheirProgress_UpToTheSnapshotSize()
        {
            a.WriteSave("profile/settings.ini", "difficulty=hard");
            Assert.Equal(ExitOutcome.Uploaded, (await a.PlayAsync("A: chapter 1")).Outcome);
            var size = (await cloud.GetStateAsync(TestPc.GameSyncId, CancellationToken.None)).SnapshotBytes;
            Assert.NotNull(size);

            var upload = a.Transfers.Where(t => t.Uploading).ToList();
            Assert.NotEmpty(upload);
            Assert.All(upload, t => Assert.Equal(size, t.TotalBytes));
            Assert.Equal(size.Value, upload.Last().Bytes);

            Assert.Equal(LaunchOutcome.Downloaded, (await b.LaunchAsync()).Outcome);
            var download = b.Transfers.Where(t => !t.Uploading).ToList();
            Assert.NotEmpty(download);
            Assert.Equal(size.Value, download.Last().Bytes);
            Assert.Equal(size, download.Last().TotalBytes);
        }

        [Fact]
        public async Task EachSync_LogsHowLongItsStepsTook()
        {
            a.WriteSave("slot1.sav", "A: chapter 1");
            await a.LaunchAsync();
            await a.ExitAsync();
            await b.LaunchAsync();

            var launch = a.LogLines[0];
            Assert.StartsWith(TestPc.GameSyncId + ": launch sync steps: scan (1 files) ", launch);
            Assert.Contains("cloud state and other PCs' markers", launch);
            Assert.Contains("start writing this PC's marker", launch);
            Assert.Contains("; total ", launch);

            var quit = a.LogLines[1];
            Assert.StartsWith(TestPc.GameSyncId + ": quit sync steps: wait for background writes ", quit);
            Assert.Contains("scan (1 files)", quit);
            Assert.Contains("zip", quit);
            Assert.Contains("upload (", quit);
            Assert.Contains("write cloud state", quit);
            Assert.Contains("start deleting old versions", quit);
            Assert.Contains("start removing this PC's marker", quit);

            Assert.Contains("download (", b.LogLines.Single());
            Assert.Contains("restore", b.LogLines.Single());
        }

        [Fact]
        public async Task Launch_DoesNotWaitForTheMarkerWrite_ButQuitDoes()
        {
            a.WriteSave("slot1.sav", "A: chapter 1");
            await a.LaunchAsync();
            await a.ExitAsync();

            // Drive is slow to create the "playing now" marker.
            cloud.HoldSessionWrites = new TaskCompletionSource<bool>();
            var launch = await a.LaunchAsync();
            Assert.Equal(LaunchOutcome.UpToDate, launch.Outcome);
            Assert.Empty(await folder.ListSessionsAsync(TestPc.GameSyncId, CancellationToken.None));

            // Quitting waits for the marker before removing it, so no marker is left behind.
            var quit = a.ExitAsync();
            await Task.Delay(50);
            Assert.False(quit.IsCompleted);

            cloud.HoldSessionWrites.SetResult(true);
            Assert.Equal(ExitOutcome.NoChanges, (await quit).Outcome);
            Assert.True(await a.BackgroundWrites.WaitAsync(TestPc.GameSyncId));
            Assert.Empty(await folder.ListSessionsAsync(TestPc.GameSyncId, CancellationToken.None));
        }

        [Fact]
        public async Task Quit_DoesNotWaitForTheCleanUp()
        {
            a.WriteSave("slot1.sav", "A: chapter 1");
            await a.LaunchAsync();
            Assert.Single(await folder.ListSessionsAsync(TestPc.GameSyncId, CancellationToken.None));

            // Drive is slow to remove the marker: the upload is done anyway.
            cloud.HoldSessionDeletes = new TaskCompletionSource<bool>();
            Assert.Equal(ExitOutcome.Uploaded, (await a.ExitAsync()).Outcome);
            Assert.Single(await folder.ListSessionsAsync(TestPc.GameSyncId, CancellationToken.None));

            cloud.HoldSessionDeletes.SetResult(true);
            Assert.True(await a.BackgroundWrites.WaitAsync(TestPc.GameSyncId));
            Assert.Empty(await folder.ListSessionsAsync(TestPc.GameSyncId, CancellationToken.None));
        }

        [Fact]
        public async Task AQuickRelaunch_KeepsItsMarker()
        {
            a.WriteSave("slot1.sav", "A: chapter 1");
            await a.LaunchAsync();

            // The quit's marker removal is still running when the game is launched again.
            cloud.HoldSessionDeletes = new TaskCompletionSource<bool>();
            await a.ExitAsync();
            Assert.Equal(LaunchOutcome.UpToDate, (await a.LaunchAsync()).Outcome);

            // The removal finishes first, then the new marker is written: the new session keeps its marker.
            cloud.HoldSessionDeletes.SetResult(true);
            Assert.True(await a.BackgroundWrites.WaitAsync(TestPc.GameSyncId));
            Assert.Equal("PC-A", (await folder.ListSessionsAsync(TestPc.GameSyncId, CancellationToken.None)).Single().Machine);
        }

        [Fact]
        public async Task OldVersions_AreDeletedAfterTheQuitSync()
        {
            for (var i = 1; i <= 5; i++)
            {
                a.WriteSave("slot1.sav", "A: chapter " + i);
                await a.LaunchAsync();
                await a.ExitAsync();
            }

            Assert.True(await a.BackgroundWrites.WaitAsync(TestPc.GameSyncId));
            Assert.Equal(3, (await folder.ListSnapshotsAsync(TestPc.GameSyncId, CancellationToken.None)).Count);
        }

        [Fact]
        public async Task ClosingPlaynite_WaitsForBackgroundWrites_ButNotForever()
        {
            a.WriteSave("slot1.sav", "A: chapter 1");
            await a.LaunchAsync();
            cloud.HoldSessionDeletes = new TaskCompletionSource<bool>();
            await a.ExitAsync();

            Assert.False(await a.BackgroundWrites.WaitAllAsync(TimeSpan.FromMilliseconds(50)));

            cloud.HoldSessionDeletes.SetResult(true);
            Assert.True(await a.BackgroundWrites.WaitAllAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(await folder.ListSessionsAsync(TestPc.GameSyncId, CancellationToken.None));
        }

        [Fact]
        public async Task AMarkerWriteThatNeverFinishes_DoesNotBlockTheQuitSyncForever()
        {
            a.WriteSave("slot1.sav", "A: chapter 1");
            a.BackgroundWrites.MaxWait = TimeSpan.FromMilliseconds(100);
            cloud.HoldSessionWrites = new TaskCompletionSource<bool>();
            await a.LaunchAsync();

            a.WriteSave("slot1.sav", "A: chapter 2");
            var quit = await a.ExitAsync();

            Assert.Equal(ExitOutcome.Uploaded, quit.Outcome);
            Assert.Contains(a.LogLines, line => line.Contains("still running"));
        }

        [Fact]
        public async Task Launch_ReadsTheCloudStateAndTheMarkersAtTheSameTime()
        {
            a.WriteSave("slot1.sav", "A: chapter 1");
            cloud.HoldStateReads = new TaskCompletionSource<bool>();

            var launch = a.LaunchAsync();

            // The state read is held, yet the markers were already listed.
            Assert.Equal(1, cloud.SessionListings);
            Assert.False(launch.IsCompleted);

            cloud.HoldStateReads.SetResult(true);
            Assert.Equal(LaunchOutcome.NoCloudCopy, (await launch).Outcome);
        }

        [Fact]
        public async Task OfflineLaunch_StillLogsItsSteps()
        {
            a.WriteSave("slot1.sav", "A: chapter 1");
            cloud.Offline = true;
            a.Prompts.PlayOffline = true;

            await a.LaunchAsync();

            Assert.Contains("cloud failed", a.LogLines.Single());
            Assert.Contains("offline dialog", a.LogLines.Single());
        }

        [Fact]
        public async Task AlternatingPlay_FollowsTheSavesBetweenPcs()
        {
            // A has played before installing the plugin.
            a.WriteSave("slot1.sav", "A: chapter 1");
            Assert.Equal(LaunchOutcome.NoCloudCopy, (await a.LaunchAsync()).Outcome);
            a.WriteSave("slot1.sav", "A: chapter 2");
            var first = await a.ExitAsync();
            Assert.Equal(ExitOutcome.Uploaded, first.Outcome);
            Assert.Equal(1, first.Uploaded.Revision);

            // B has no saves yet: it downloads without asking and without a backup.
            var bLaunch = await b.LaunchAsync();
            Assert.Equal(LaunchOutcome.Downloaded, bLaunch.Outcome);
            Assert.Null(bLaunch.BackupPath);
            Assert.Equal("A: chapter 2", b.ReadSave("slot1.sav"));
            b.WriteSave("slot1.sav", "B: chapter 3");
            Assert.Equal(2, (await b.ExitAsync()).Uploaded.Revision);

            // Back on A: B's progress comes down, and A's old saves are backed up first.
            var aLaunch = await a.LaunchAsync();
            Assert.Equal(LaunchOutcome.Downloaded, aLaunch.Outcome);
            Assert.Equal("B: chapter 3", a.ReadSave("slot1.sav"));
            Assert.Equal("A: chapter 2", ReadFromZip(aLaunch.BackupPath, "root0/slot1.sav"));

            // A quits without saving: nothing to upload.
            Assert.Equal(ExitOutcome.NoChanges, (await a.ExitAsync()).Outcome);

            // Launching again with nothing new anywhere does nothing.
            Assert.Equal(LaunchOutcome.UpToDate, (await b.LaunchAsync()).Outcome);
            Assert.Equal(ExitOutcome.NoChanges, (await b.ExitAsync()).Outcome);

            Assert.Empty(a.Prompts.Asked);
            Assert.Empty(b.Prompts.Asked);
            Assert.False(a.State.SessionOpen);
            Assert.False(a.State.PendingUpload);
        }

        [Fact]
        public async Task OfflinePlay_IsUploadedWhenBackOnline()
        {
            await a.PlayAsync("v1");

            cloud.Offline = true;
            var launch = await a.LaunchAsync();
            Assert.Equal(LaunchOutcome.PlayingOffline, launch.Outcome);
            Assert.True(launch.ProceedWithLaunch);
            a.WriteSave("slot1.sav", "v2 (offline)");
            var exit = await a.ExitAsync();
            Assert.Equal(ExitOutcome.CloudUnavailable, exit.Outcome);
            Assert.True(a.State.PendingUpload);
            Assert.False(a.State.SessionOpen);

            // Back online: retrying the exit sync (what startup recovery does) uploads it.
            cloud.Offline = false;
            var retry = await a.ExitAsync();
            Assert.Equal(ExitOutcome.Uploaded, retry.Outcome);
            Assert.Equal(2, retry.Uploaded.Revision);
            Assert.False(a.State.PendingUpload);

            await b.LaunchAsync();
            Assert.Equal("v2 (offline)", b.ReadSave("slot1.sav"));
        }

        [Fact]
        public async Task Offline_UserCanCancelTheLaunch()
        {
            cloud.Offline = true;
            a.Prompts.PlayOffline = false;

            var launch = await a.LaunchAsync();

            Assert.Equal(LaunchOutcome.Cancelled, launch.Outcome);
            Assert.False(launch.ProceedWithLaunch);
            Assert.False(a.State.SessionOpen);
        }

        [Fact]
        public async Task ConflictAtLaunch_UseCloud_KeepsABackupOfTheLocalSaves()
        {
            await MakeBothChangedAsync();
            b.Prompts.LaunchChoices.Enqueue(LaunchConflictChoice.UseCloud);

            var launch = await b.LaunchAsync();

            Assert.Equal(new[] { "launch-conflict:BothChanged" }, b.Prompts.Asked);
            Assert.Equal(LaunchOutcome.Downloaded, launch.Outcome);
            Assert.Equal("A online", b.ReadSave("slot1.sav"));
            Assert.Equal("B offline", ReadFromZip(launch.BackupPath, "root0/slot1.sav"));
            Assert.Equal(ExitOutcome.NoChanges, (await b.ExitAsync()).Outcome);
        }

        [Fact]
        public async Task ConflictAtLaunch_KeepLocal_UploadsTheLocalSavesOnExit()
        {
            await MakeBothChangedAsync();
            b.Prompts.LaunchChoices.Enqueue(LaunchConflictChoice.KeepLocal);

            Assert.Equal(LaunchOutcome.KeptLocal, (await b.LaunchAsync()).Outcome);
            Assert.Equal("B offline", b.ReadSave("slot1.sav"));

            // Even without new progress, the kept saves replace the cloud's on exit.
            var exit = await b.ExitAsync();
            Assert.Equal(ExitOutcome.Uploaded, exit.Outcome);
            Assert.Equal(3, exit.Uploaded.Revision);

            await a.LaunchAsync();
            Assert.Equal("B offline", a.ReadSave("slot1.sav"));
        }

        [Fact]
        public async Task ConflictAtLaunch_Cancel_ChangesNothing()
        {
            await MakeBothChangedAsync();
            b.Prompts.LaunchChoices.Enqueue(LaunchConflictChoice.CancelLaunch);

            var launch = await b.LaunchAsync();

            Assert.Equal(LaunchOutcome.Cancelled, launch.Outcome);
            Assert.Equal("B offline", b.ReadSave("slot1.sav"));
            Assert.Equal(2, (await folder.GetStateAsync(TestPc.GameSyncId, CancellationToken.None)).Revision);
        }

        [Fact]
        public async Task PlayingOnBothPcsAtOnce_WarnsAndAsksOnExit()
        {
            await a.PlayAsync("v1");
            await b.LaunchAsync();
            await b.ExitAsync();

            Assert.Equal(LaunchOutcome.UpToDate, (await a.LaunchAsync()).Outcome);
            Assert.Equal(LaunchOutcome.UpToDate, (await b.LaunchAsync()).Outcome);
            Assert.Equal(new[] { "active:PC-A" }, b.Prompts.Asked);

            a.WriteSave("slot1.sav", "A progress");
            Assert.Equal(ExitOutcome.Uploaded, (await a.ExitAsync()).Outcome);

            b.WriteSave("slot1.sav", "B progress");
            b.Prompts.ExitChoices.Enqueue(ExitConflictChoice.UploadMine);
            var exit = await b.ExitAsync();

            Assert.Equal("exit-conflict:BothChanged", b.Prompts.Asked.Last());
            Assert.Equal(ExitOutcome.Uploaded, exit.Outcome);
            Assert.Equal(3, exit.Uploaded.Revision);

            // A's revision 2 stays in the history.
            var snapshots = await folder.ListSnapshotsAsync(TestPc.GameSyncId, CancellationToken.None);
            Assert.Contains(snapshots, s => s.Name.StartsWith("r000002_", StringComparison.Ordinal) && s.Name.EndsWith("PC-A.zip", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ConflictAtExit_TakeCloud_BacksUpAndDownloads()
        {
            await PrepareConcurrentSessionsAsync();
            b.Prompts.ExitChoices.Enqueue(ExitConflictChoice.TakeCloud);

            var exit = await b.ExitAsync();

            Assert.Equal(ExitOutcome.TookCloud, exit.Outcome);
            Assert.Equal("A progress", b.ReadSave("slot1.sav"));
            Assert.Equal("B progress", ReadFromZip(exit.BackupPath, "root0/slot1.sav"));
        }

        [Fact]
        public async Task ConflictAtExit_DecideLater_LeavesBothSidesAlone()
        {
            await PrepareConcurrentSessionsAsync();
            b.Prompts.ExitChoices.Enqueue(ExitConflictChoice.DecideLater);

            var exit = await b.ExitAsync();

            Assert.Equal(ExitOutcome.Deferred, exit.Outcome);
            Assert.True(b.State.PendingUpload);
            Assert.Equal("B progress", b.ReadSave("slot1.sav"));
            Assert.Equal(2, (await folder.GetStateAsync(TestPc.GameSyncId, CancellationToken.None)).Revision);
        }

        [Fact]
        public async Task OtherPcSession_CanCancelTheLaunch_AndStaleSessionsAreIgnored()
        {
            await a.PlayAsync("v1");
            await a.LaunchAsync();

            b.Prompts.PlayWhileActiveElsewhere = false;
            Assert.Equal(LaunchOutcome.Cancelled, (await b.LaunchAsync()).Outcome);

            // A crashed and never ended its session; after 12 hours B no longer gets warned.
            clock.Advance(TimeSpan.FromHours(13));
            b.Prompts.Asked.Clear();
            Assert.True((await b.LaunchAsync()).ProceedWithLaunch);
            Assert.Empty(b.Prompts.Asked);
        }

        [Fact]
        public async Task InterruptedUpload_LeavesTheCloudConsistent_AndRetrySucceeds()
        {
            await a.PlayAsync("v1");

            await a.LaunchAsync();
            a.WriteSave("slot1.sav", "v2");
            cloud.FailPutStateCount = 1; // The snapshot uploads, then the connection drops before state.json.
            var exit = await a.ExitAsync();

            Assert.Equal(ExitOutcome.CloudUnavailable, exit.Outcome);
            Assert.Equal(1, (await folder.GetStateAsync(TestPc.GameSyncId, CancellationToken.None)).Revision);
            Assert.True(a.State.PendingUpload);

            // B still gets the last complete revision.
            await b.LaunchAsync();
            Assert.Equal("v1", b.ReadSave("slot1.sav"));
            await b.ExitAsync();

            Assert.Equal(ExitOutcome.Uploaded, (await a.ExitAsync()).Outcome);
            await b.LaunchAsync();
            Assert.Equal("v2", b.ReadSave("slot1.sav"));
        }

        [Fact]
        public async Task AnotherPcCommitsDuringUpload_BecomesAConflict()
        {
            await a.PlayAsync("v1");
            await b.LaunchAsync();
            await b.ExitAsync();

            await a.LaunchAsync();
            a.WriteSave("slot1.sav", "A progress");
            b.Prompts.PlayWhileActiveElsewhere = true;
            await b.LaunchAsync();
            b.WriteSave("slot1.sav", "B progress");

            // While A uploads, B finishes its own upload first.
            cloud.AfterNextSnapshotUpload = async () => Assert.Equal(ExitOutcome.Uploaded, (await b.ExitAsync()).Outcome);
            a.Prompts.ExitChoices.Enqueue(ExitConflictChoice.UploadMine);
            var exit = await a.ExitAsync();

            Assert.Equal(new[] { "exit-conflict:BothChanged" }, a.Prompts.Asked);
            Assert.Equal(ExitOutcome.Uploaded, exit.Outcome);
            Assert.Equal(3, exit.Uploaded.Revision);

            // A's first attempt (also revision 2) was removed; B's revision 2 is kept.
            var revision2 = (await folder.ListSnapshotsAsync(TestPc.GameSyncId, CancellationToken.None))
                .Where(s => s.Name.StartsWith("r000002_", StringComparison.Ordinal)).ToList();
            Assert.Single(revision2);
            Assert.EndsWith("PC-B.zip", revision2[0].Name);
        }

        [Fact]
        public async Task EmptySaveFolderAtExit_IsNeverUploadedAutomatically()
        {
            await a.PlayAsync("v1");
            await a.LaunchAsync();
            a.DeleteAllSaves();
            a.Prompts.ExitChoices.Enqueue(ExitConflictChoice.DecideLater);

            var exit = await a.ExitAsync();

            Assert.Equal(new[] { "exit-conflict:LocalSavesEmpty" }, a.Prompts.Asked);
            Assert.Equal(ExitOutcome.Deferred, exit.Outcome);
            Assert.Equal(1, (await folder.GetStateAsync(TestPc.GameSyncId, CancellationToken.None)).Revision);
        }

        [Fact]
        public async Task SecondPcWithItsOwnSaves_IsAskedBeforeAnythingIsOverwritten()
        {
            await a.PlayAsync("A saves");
            b.WriteSave("slot1.sav", "B's own saves");
            b.Prompts.LaunchChoices.Enqueue(LaunchConflictChoice.KeepLocal);

            Assert.Equal(LaunchOutcome.KeptLocal, (await b.LaunchAsync()).Outcome);

            Assert.Equal(new[] { "launch-conflict:NeverSynced" }, b.Prompts.Asked);
            Assert.Equal(2, (await b.ExitAsync()).Uploaded.Revision);
        }

        [Fact]
        public async Task SnapshotHistory_KeepsOnlyTheNewest()
        {
            for (var i = 1; i <= 5; i++)
            {
                await a.PlayAsync("v" + i);
            }

            var names = (await folder.ListSnapshotsAsync(TestPc.GameSyncId, CancellationToken.None)).Select(s => s.Name).OrderBy(n => n).ToList();
            Assert.Equal(3, names.Count);
            Assert.StartsWith("r000003_", names[0]);
            Assert.StartsWith("r000005_", names[2]);
            Assert.Equal(names[2], (await folder.GetStateAsync(TestPc.GameSyncId, CancellationToken.None)).Snapshot);
        }

        [Fact]
        public async Task DownloadLatest_ReplacesLocalSavesAfterABackup()
        {
            Assert.True((await a.Engine.DownloadLatestAsync(a.Target, CancellationToken.None)).NothingInCloud);

            await a.PlayAsync("cloud version");
            b.WriteSave("slot1.sav", "B's own experiment");

            var result = await b.Engine.DownloadLatestAsync(b.Target, CancellationToken.None);

            Assert.Equal("cloud version", b.ReadSave("slot1.sav"));
            Assert.Equal("B's own experiment", ReadFromZip(result.BackupPath, "root0/slot1.sav"));
            Assert.Equal(1, b.State.BaseRevision);
            Assert.True((await b.Engine.DownloadLatestAsync(b.Target, CancellationToken.None)).AlreadyUpToDate);
            Assert.Empty(b.Prompts.Asked);
        }

        [Fact]
        public async Task GameConfig_RoundTripsThroughTheStore()
        {
            var config = new GameSyncConfig
            {
                SyncId = TestPc.GameSyncId,
                DisplayName = "Test Game",
                Roots =
                {
                    new SaveRootConfig
                    {
                        Path = @"%APPDATA%\Studio\Game\Saves",
                        Include = new System.Collections.Generic.List<string> { "*.sav" },
                        Exclude = new System.Collections.Generic.List<string> { "*.log" },
                    },
                },
            };

            await cloud.PutConfigAsync(config, CancellationToken.None);
            var read = await cloud.GetConfigAsync(TestPc.GameSyncId, CancellationToken.None);

            Assert.Equal("Test Game", read.DisplayName);
            Assert.Equal(new[] { "*.sav" }, read.Roots[0].Include); // Not ["**", "*.sav"].
            Assert.Equal(new[] { "*.log" }, read.Roots[0].Exclude);
            Assert.Equal(new[] { TestPc.GameSyncId }, await cloud.ListGameIdsAsync(CancellationToken.None));
        }

        /// <summary>Cloud at revision 2 ("A online"); B synced revision 1 and then changed its saves offline.</summary>
        private async Task MakeBothChangedAsync()
        {
            await a.PlayAsync("v1");
            await b.LaunchAsync();
            await b.ExitAsync();

            cloud.Offline = true;
            await b.PlayAsync("B offline");
            cloud.Offline = false;

            await a.PlayAsync("A online");
            b.Prompts.Asked.Clear();
        }

        /// <summary>Both PCs start from revision 1; A uploads revision 2 while B is still playing.</summary>
        private async Task PrepareConcurrentSessionsAsync()
        {
            await a.PlayAsync("v1");
            await b.LaunchAsync();
            await b.ExitAsync();
            await a.LaunchAsync();
            await b.LaunchAsync();
            a.WriteSave("slot1.sav", "A progress");
            await a.ExitAsync();
            b.WriteSave("slot1.sav", "B progress");
            b.Prompts.Asked.Clear();
        }

        private static string ReadFromZip(string zipPath, string entryName)
        {
            Assert.NotNull(zipPath);
            using (var zip = ZipFile.OpenRead(zipPath))
            using (var reader = new StreamReader(zip.GetEntry(entryName).Open(), Encoding.UTF8))
            {
                return reader.ReadToEnd();
            }
        }
    }
}
