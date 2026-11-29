using SaveSync.Core.Cloud;
using SaveSync.Core.Model;
using SaveSync.Core.Snapshots;
using SaveSync.Core.Sync;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Core.Tests.Support
{
    internal sealed class TempDir : IDisposable
    {
        public TempDir()
        {
            Root = Path.Combine(Path.GetTempPath(), "SaveSyncTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string Sub(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    internal static class Files
    {
        public static void Write(string path, string content)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }

        public static string Read(string path) => File.ReadAllText(path, Encoding.UTF8);
    }

    internal sealed class FakeClock
    {
        public DateTime Now { get; set; } = new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

        public void Advance(TimeSpan by) => Now = Now + by;
    }

    /// <summary>Answers the engine's questions from a script and records what was asked.</summary>
    internal sealed class ScriptedPrompts : ISyncPrompts
    {
        public bool PlayOffline { get; set; } = true;

        public bool PlayWhileActiveElsewhere { get; set; } = true;

        public Queue<LaunchConflictChoice> LaunchChoices { get; } = new Queue<LaunchConflictChoice>();

        public Queue<ExitConflictChoice> ExitChoices { get; } = new Queue<ExitConflictChoice>();

        public List<string> Asked { get; } = new List<string>();

        public List<SyncConflict> Conflicts { get; } = new List<SyncConflict>();

        public Task<bool> ConfirmPlayOfflineAsync(SyncTarget target, Exception error)
        {
            Asked.Add("offline");
            return Task.FromResult(PlayOffline);
        }

        public Task<bool> ConfirmPlayWhileActiveElsewhereAsync(SyncTarget target, IReadOnlyList<SessionInfo> sessions)
        {
            Asked.Add("active:" + string.Join(",", sessions.Select(s => s.Machine)));
            return Task.FromResult(PlayWhileActiveElsewhere);
        }

        public Task<LaunchConflictChoice> ResolveLaunchConflictAsync(SyncConflict conflict)
        {
            Asked.Add("launch-conflict:" + conflict.Reason);
            Conflicts.Add(conflict);
            if (LaunchChoices.Count == 0)
            {
                throw new InvalidOperationException("Unexpected launch conflict: " + conflict.Reason);
            }

            return Task.FromResult(LaunchChoices.Dequeue());
        }

        public Task<ExitConflictChoice> ResolveExitConflictAsync(SyncConflict conflict)
        {
            Asked.Add("exit-conflict:" + conflict.Reason);
            Conflicts.Add(conflict);
            if (ExitChoices.Count == 0)
            {
                throw new InvalidOperationException("Unexpected exit conflict: " + conflict.Reason);
            }

            return Task.FromResult(ExitChoices.Dequeue());
        }
    }

    /// <summary>Wraps a store to simulate being offline, a lost connection, or another PC acting mid-upload.</summary>
    internal sealed class FaultyStore : ICloudStore
    {
        private readonly ICloudStore inner;

        public FaultyStore(ICloudStore inner)
        {
            this.inner = inner;
        }

        public bool Offline { get; set; }

        /// <summary>Number of upcoming PutStateAsync calls that fail (the snapshot upload before them succeeds).</summary>
        public int FailPutStateCount { get; set; }

        /// <summary>The next state write is refused as a store's conditional write would (another PC wrote first).</summary>
        public bool RejectNextPutState { get; set; }

        /// <summary>Runs once, right after the next snapshot upload finishes.</summary>
        public Func<Task> AfterNextSnapshotUpload { get; set; }

        public Task<IReadOnlyList<string>> ListGameIdsAsync(CancellationToken cancel) { Check(); return inner.ListGameIdsAsync(cancel); }

        public Task<GameSyncConfig> GetConfigAsync(string syncId, CancellationToken cancel) { Check(); return inner.GetConfigAsync(syncId, cancel); }

        public Task PutConfigAsync(GameSyncConfig config, CancellationToken cancel) { Check(); return inner.PutConfigAsync(config, cancel); }

        /// <summary>While set and not completed, state reads wait for it (to see what runs alongside them).</summary>
        public TaskCompletionSource<bool> HoldStateReads { get; set; }

        /// <summary>While set and not completed, "playing now" marker writes wait for it (a slow Drive).</summary>
        public TaskCompletionSource<bool> HoldSessionWrites { get; set; }

        public int SessionListings { get; private set; }

        public int Preparations { get; private set; }

        public async Task<CloudState> GetStateAsync(string syncId, CancellationToken cancel)
        {
            Check();
            if (HoldStateReads != null)
            {
                await HoldStateReads.Task;
            }

            return await inner.GetStateAsync(syncId, cancel);
        }

        public Task PutStateAsync(string syncId, CloudState state, CancellationToken cancel)
        {
            Check();
            if (FailPutStateCount > 0)
            {
                FailPutStateCount--;
                throw new IOException("Connection lost (simulated).");
            }

            if (RejectNextPutState)
            {
                RejectNextPutState = false;
                throw new CloudStateChangedException("The state changed since it was read (simulated conditional write).");
            }

            return inner.PutStateAsync(syncId, state, cancel);
        }

        public async Task<string> UploadSnapshotAsync(string syncId, string name, Stream content, CancellationToken cancel)
        {
            Check();
            var reference = await inner.UploadSnapshotAsync(syncId, name, content, cancel);
            var hook = AfterNextSnapshotUpload;
            if (hook != null)
            {
                AfterNextSnapshotUpload = null;
                await hook();
            }

            return reference;
        }

        public Task DownloadSnapshotAsync(string syncId, string name, string reference, Stream destination, CancellationToken cancel) { Check(); return inner.DownloadSnapshotAsync(syncId, name, reference, destination, cancel); }

        public Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string syncId, CancellationToken cancel) { Check(); return inner.ListSnapshotsAsync(syncId, cancel); }

        public Task DeleteSnapshotAsync(string syncId, string name, CancellationToken cancel) { Check(); return inner.DeleteSnapshotAsync(syncId, name, cancel); }

        public async Task PutSessionAsync(string syncId, SessionInfo session, CancellationToken cancel)
        {
            Check();
            if (HoldSessionWrites != null)
            {
                await HoldSessionWrites.Task;
            }

            await inner.PutSessionAsync(syncId, session, cancel);
        }

        /// <summary>While set and not completed, marker removals wait for it (a slow Drive).</summary>
        public TaskCompletionSource<bool> HoldSessionDeletes { get; set; }

        public async Task DeleteSessionAsync(string syncId, string machine, CancellationToken cancel)
        {
            Check();
            if (HoldSessionDeletes != null)
            {
                await HoldSessionDeletes.Task;
            }

            await inner.DeleteSessionAsync(syncId, machine, cancel);
        }

        public Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string syncId, CancellationToken cancel)
        {
            Check();
            SessionListings++;
            return inner.ListSessionsAsync(syncId, cancel);
        }

        public Task PrepareAsync(string syncId, CancellationToken cancel)
        {
            Check();
            Preparations++;
            return inner.PrepareAsync(syncId, cancel);
        }

        private void Check()
        {
            if (Offline)
            {
                throw new IOException("No connection (simulated).");
            }
        }
    }

    /// <summary>A simulated PC: its own save folder, plugin data folder and engine, sharing a cloud store with other PCs.</summary>
    internal sealed class TestPc
    {
        public const string GameSyncId = "steam-1245620";

        private readonly FakeClock clock;

        public TestPc(string name, TempDir temp, ICloudStore cloud, FakeClock clock, int snapshotsToKeep = 10)
        {
            this.clock = clock;
            Name = name;
            SavesDirectory = temp.Sub(name, "AppData", "Roaming", "Studio", "Game", "Saves");
            var data = temp.Sub(name, "PluginData");
            LocalStates = new LocalStateStore(Path.Combine(data, "state"));
            Backups = new BackupStore(Path.Combine(data, "backups"), 3);
            Engine = new SyncEngine(cloud, LocalStates, Backups, new SyncOptions
            {
                MachineName = name,
                TempDirectory = Path.Combine(data, "temp"),
                UtcNow = () => clock.Now,
                SnapshotsToKeep = snapshotsToKeep,
                Log = LogLines.Add,
                BackgroundWrites = BackgroundWrites,
                Transfer = Transfers.Add,
            });
            Target = new SyncTarget(GameSyncId, "Test Game", new[] { new ResolvedRoot(SavesDirectory) });
        }

        public string Name { get; }

        /// <summary>Every progress report from snapshot uploads and downloads, in order.</summary>
        public List<TransferProgress> Transfers { get; } = new List<TransferProgress>();

        public string SavesDirectory { get; }

        public LocalStateStore LocalStates { get; }

        public BackupStore Backups { get; }

        public SyncEngine Engine { get; }

        public SyncTarget Target { get; }

        public ScriptedPrompts Prompts { get; } = new ScriptedPrompts();

        public BackgroundWrites BackgroundWrites { get; } = new BackgroundWrites();

        /// <summary>What the engine logged (its step timings).</summary>
        public System.Collections.Generic.List<string> LogLines { get; } = new System.Collections.Generic.List<string>();

        public LocalSyncState State => LocalStates.Load(GameSyncId);

        public void WriteSave(string relativePath, string content) => Files.Write(SavePath(relativePath), content);

        public string ReadSave(string relativePath) => Files.Read(SavePath(relativePath));

        public bool HasSave(string relativePath) => File.Exists(SavePath(relativePath));

        public void DeleteAllSaves()
        {
            if (Directory.Exists(SavesDirectory))
            {
                Directory.Delete(SavesDirectory, true);
            }
        }

        public Task<LaunchResult> LaunchAsync()
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            return Engine.BeforeLaunchAsync(Target, Prompts, CancellationToken.None);
        }

        public Task<ExitResult> ExitAsync()
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            return Engine.AfterExitAsync(Target, Prompts, CancellationToken.None);
        }

        /// <summary>Launch, change the save, exit. Asserts nothing; returns the exit result.</summary>
        public async Task<ExitResult> PlayAsync(string slotContent, string slot = "slot1.sav")
        {
            var launch = await LaunchAsync();
            if (!launch.ProceedWithLaunch)
            {
                throw new InvalidOperationException($"{Name}: launch was cancelled ({launch.Outcome}).");
            }

            WriteSave(slot, slotContent);
            return await ExitAsync();
        }

        private string SavePath(string relativePath) => Path.Combine(SavesDirectory, relativePath.Replace('/', '\\'));
    }
}
