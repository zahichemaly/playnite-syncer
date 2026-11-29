using SaveSync.Core.Sync;
using SaveSync.Core.Tests.Support;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.Mega.Tests
{
    /// <summary>
    /// Live tests talk to the real MEGA account Syncer is signed in to. They're off unless SAVESYNC_MEGA_TESTS=1, and
    /// they need a stored MEGA session: by default the plugin's (%APPDATA%\Playnite\ExtensionsData\&lt;plugin id&gt;\
    /// mega-session.bin), or SAVESYNC_MEGA_SESSION. Everything they create goes into a new "PlayniteSaveSync-test-…"
    /// folder, which is deleted for good at the end.
    /// </summary>
    public sealed class MegaLiveTests : IDisposable
    {
        private const string EnableVariable = "SAVESYNC_MEGA_TESTS";
        private const string SessionVariable = "SAVESYNC_MEGA_SESSION";
        private const string PluginId = "809b45c2-c7c2-4b23-8b7f-12302106fcda";

        private static readonly Lazy<string> SessionFile = new Lazy<string>(() =>
            Environment.GetEnvironmentVariable(SessionVariable)
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Playnite", "ExtensionsData", PluginId, "mega-session.bin"));

        private readonly MegaAccount account;
        private readonly string rootName = "PlayniteSaveSync-test-" + Guid.NewGuid().ToString("N").Substring(0, 8);

        public MegaLiveTests()
        {
            account = new MegaAccount(SessionFile.Value, "test");
        }

        public static string SkipReason
        {
            get
            {
                if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
                {
                    return $"Live MEGA tests are off. Set {EnableVariable}=1 to run them.";
                }

                return File.Exists(SessionFile.Value)
                    ? null
                    : $"No stored MEGA session at '{SessionFile.Value}'. Sign in to MEGA from the plugin first, or set {SessionVariable}.";
            }
        }

        [LiveMegaTheory]
        [MemberData(nameof(CloudStoreContract.Names), MemberType = typeof(CloudStoreContract))]
        public Task MeetsTheStoreContract(string check) => CloudStoreContract.RunAsync(check, new MegaStore(account, rootName));

        [LiveMegaFact]
        public async Task TwoPcs_SyncThroughMega()
        {
            using (var temp = new TempDir())
            {
                var clock = new FakeClock();
                var a = new TestPc("PC-A", temp, new MegaStore(account, rootName), clock);
                var b = new TestPc("PC-B", temp, new MegaStore(new MegaAccount(SessionFile.Value, "test"), rootName), clock);

                a.WriteSave("slot1.sav", "A: chapter 1");
                Assert.Equal(ExitOutcome.Uploaded, (await a.PlayAsync("A: chapter 2")).Outcome);

                // No waiting: MEGA shows a new file to another session on its next listing.
                Assert.Equal(LaunchOutcome.Downloaded, (await b.LaunchAsync()).Outcome);
                Assert.Equal("A: chapter 2", b.ReadSave("slot1.sav"));
                b.WriteSave("slot1.sav", "B: chapter 3");
                Assert.Equal(ExitOutcome.Uploaded, (await b.ExitAsync()).Outcome);

                Assert.Equal(LaunchOutcome.Downloaded, (await a.LaunchAsync()).Outcome);
                Assert.Equal("B: chapter 3", a.ReadSave("slot1.sav"));
                Assert.Empty(a.Prompts.Asked);
                Assert.Empty(b.Prompts.Asked);

                await a.BackgroundWrites.WaitAllAsync(TimeSpan.FromSeconds(30));
                await b.BackgroundWrites.WaitAllAsync(TimeSpan.FromSeconds(30));
            }
        }

        public void Dispose()
        {
            if (SkipReason != null)
            {
                return;
            }

            // Deleted for good, so test runs don't fill the rubbish bin.
            var all = account.GetAllAsync(CancellationToken.None).GetAwaiter().GetResult();
            var drive = all.Single(n => n.Kind == MegaNodeKind.CloudDrive);
            foreach (var folder in all.Where(n => n.ParentId == drive.Id && n.Kind == MegaNodeKind.Folder && n.Name == rootName))
            {
                account.DeleteAsync(folder, CancellationToken.None).GetAwaiter().GetResult();
            }
        }
    }

    public sealed class LiveMegaFactAttribute : FactAttribute
    {
        public LiveMegaFactAttribute()
        {
            Skip = MegaLiveTests.SkipReason;
        }
    }

    public sealed class LiveMegaTheoryAttribute : TheoryAttribute
    {
        public LiveMegaTheoryAttribute()
        {
            Skip = MegaLiveTests.SkipReason;
        }
    }
}
