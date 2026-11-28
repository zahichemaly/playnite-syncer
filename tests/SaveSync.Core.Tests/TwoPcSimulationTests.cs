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
