using SaveSync.Core.Sync;
using SaveSync.Core.Tests.Support;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace SaveSync.GoogleDrive.Tests.Live
{
    /// <summary>The store contract and a two-PC story against the real Google Drive. Off by default; see <see cref="LiveDriveEnvironment"/>.</summary>
    public class GoogleDriveStoreLiveTests : IClassFixture<LiveDrive>, IDisposable
    {
        private readonly LiveDrive live;
        private readonly ITestOutputHelper output;
        private readonly TempDir temp = new TempDir();

        public GoogleDriveStoreLiveTests(LiveDrive live, ITestOutputHelper output)
        {
            this.live = live;
            this.output = output;
        }

        public void Dispose() => temp.Dispose();

        [LiveDriveTheory]
        [MemberData(nameof(CloudStoreContract.Names), MemberType = typeof(CloudStoreContract))]
        public Task MeetsTheStoreContract(string check)
        {
            return CloudStoreContract.RunAsync(check, live.NewStore());
        }

        [LiveDriveFact]
        public async Task ResumableUploads_ReadGooglesRangeHeader()
        {
            var before = live.Drive.RangeHeadersSeen;
            var bytes = new byte[1200 * 1024];
            new Random(7).NextBytes(bytes);

            await live.NewStore().UploadSnapshotAsync("contract-range", "r000001_20261128-100000Z_PC-A.zip", new MemoryStream(bytes), CancellationToken.None);

            // 1.2 MB in 256 KiB chunks: four "308 Resume Incomplete" answers, each saying how much Google has.
            Assert.True(live.Drive.RangeHeadersSeen - before >= 4, $"Saw {live.Drive.RangeHeadersSeen - before} Range headers.");
        }

        [LiveDriveFact]
        public async Task TwoPcs_SyncThroughGoogleDrive()
        {
            var clock = new FakeClock();
            var storeA = live.NewStore();
            var storeB = live.NewStore();
            var a = new TestPc("PC-A", temp, storeA, clock);
            var b = new TestPc("PC-B", temp, storeB, clock);

            a.WriteSave("slot1.sav", "A: chapter 1");
            a.WriteSave("profile/settings.ini", "difficulty=hard");
            Assert.Equal(ExitOutcome.Uploaded, (await a.PlayAsync("A: chapter 2")).Outcome);

            // A brand-new game's folder and state.json must be found by name the first time, and Drive's search
            // takes a moment to see new files. (A real PC switch takes longer than that.)
            var waited = await WaitUntilAsync(async () => await storeB.GetStateAsync(TestPc.GameSyncId, CancellationToken.None) != null);
            output.WriteLine($"Drive search showed the new game to another PC after {waited.TotalSeconds:0.0} s.");

            Assert.Equal(LaunchOutcome.Downloaded, (await b.LaunchAsync()).Outcome);
            Assert.Equal("A: chapter 2", b.ReadSave("slot1.sav"));
            Assert.Equal("difficulty=hard", b.ReadSave("profile/settings.ini"));
            b.WriteSave("slot1.sav", "B: chapter 3");
            var bExit = await b.ExitAsync();
            Assert.Equal(ExitOutcome.Uploaded, bExit.Outcome);
            Assert.Equal(2, bExit.Uploaded.Revision);
            Assert.NotNull(bExit.Uploaded.SnapshotRef);

            // Immediately, with no waiting: A gets B's brand-new snapshot through the file ID in state.json.
            var aLaunch = await a.LaunchAsync();
            Assert.Equal(LaunchOutcome.Downloaded, aLaunch.Outcome);
            Assert.Equal("B: chapter 3", a.ReadSave("slot1.sav"));
            a.WriteSave("slot1.sav", "A: chapter 4");
            Assert.Equal(ExitOutcome.Uploaded, (await a.ExitAsync()).Outcome);

            // Same for a third PC with an empty cache, launching the moment A finished uploading.
            var c = new TestPc("PC-C", temp, live.NewStore(), clock);
            Assert.Equal(LaunchOutcome.Downloaded, (await c.LaunchAsync()).Outcome);
            Assert.Equal("A: chapter 4", c.ReadSave("slot1.sav"));
            Assert.Equal(ExitOutcome.NoChanges, (await c.ExitAsync()).Outcome);

            Assert.Empty(a.Prompts.Asked);
            Assert.Empty(b.Prompts.Asked);
            Assert.Empty(c.Prompts.Asked);
        }

        private static async Task<TimeSpan> WaitUntilAsync(Func<Task<bool>> condition)
        {
            var timer = Stopwatch.StartNew();
            while (!await condition())
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(90))
                {
                    throw new TimeoutException("Google Drive didn't show the new files within 90 s.");
                }

                await Task.Delay(TimeSpan.FromSeconds(1));
            }

            return timer.Elapsed;
        }
    }
}
