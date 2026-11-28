using SaveSync.Core.Model;
using SaveSync.Core.Snapshots;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace SaveSync.Core.Sync
{
    /// <summary>One game's sync setup on this PC: its sync ID and save folders resolved to absolute paths.</summary>
    public sealed class SyncTarget
    {
        public SyncTarget(string syncId, string gameName, IReadOnlyList<ResolvedRoot> roots)
        {
            SyncIds.Validate(syncId);
            SyncId = syncId;
            GameName = gameName;
            Roots = roots;
        }

        public string SyncId { get; }

        public string GameName { get; }

        public IReadOnlyList<ResolvedRoot> Roots { get; }
    }

    public sealed class SyncOptions
    {
        public string MachineName { get; set; } = Environment.MachineName;

        /// <summary>Snapshots kept in the cloud per game (the current one is always kept).</summary>
        public int SnapshotsToKeep { get; set; } = 10;

        public ScanLimits Limits { get; set; } = new ScanLimits();

        /// <summary>Another PC's "playing now" marker older than this is ignored (that PC probably crashed).</summary>
        public TimeSpan SessionStaleAfter { get; set; } = TimeSpan.FromHours(12);

        /// <summary>For zips being uploaded or downloaded, and for staging restores.</summary>
        public string TempDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "PlayniteSaveSync");

        public Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

        /// <summary>Receives one line per sync with how long each step took (for the log). Optional.</summary>
        public Action<string> Log { get; set; }

        /// <summary>Writes still running after a sync returned. Share one instance between engines.</summary>
        public BackgroundWrites BackgroundWrites { get; set; } = new BackgroundWrites();

        /// <summary>Gets how far a snapshot upload or download is, many times while it runs. Optional.</summary>
        public Action<TransferProgress> Transfer { get; set; }
    }

    public sealed class TransferProgress
    {
        public TransferProgress(bool uploading, long bytes, long? totalBytes)
        {
            Uploading = uploading;
            Bytes = bytes;
            TotalBytes = totalBytes;
        }

        public bool Uploading { get; }

        public long Bytes { get; }

        /// <summary>Null when it isn't known: downloading a snapshot uploaded before versions recorded its size.</summary>
        public long? TotalBytes { get; }
    }

    public sealed class SyncConflict
    {
        public SyncTarget Target { get; set; }

        public ConflictReason Reason { get; set; }

        public SaveManifest Local { get; set; }

        public CloudState Remote { get; set; }

        public LocalSyncState Base { get; set; }
    }

    public enum LaunchConflictChoice
    {
        /// <summary>Back up the local saves and download the cloud's.</summary>
        UseCloud,

        /// <summary>Keep the local saves; they're uploaded over the cloud's when the game exits.</summary>
        KeepLocal,

        CancelLaunch,
    }

    public enum ExitConflictChoice
    {
        /// <summary>Upload the local saves as the newest revision (the cloud's stay in the snapshot history).</summary>
        UploadMine,

        /// <summary>Back up the local saves and download the cloud's.</summary>
        TakeCloud,

        /// <summary>Leave both as they are; ask again next time.</summary>
        DecideLater,
    }

    /// <summary>Every question the engine may ask the user. The Playnite layer shows dialogs; tests answer from a script.</summary>
    public interface ISyncPrompts
    {
        /// <summary>The cloud couldn't be reached before launch. True = play anyway (upload later).</summary>
        Task<bool> ConfirmPlayOfflineAsync(SyncTarget target, Exception error);

        /// <summary>Another PC has a recent "playing now" marker. True = play anyway.</summary>
        Task<bool> ConfirmPlayWhileActiveElsewhereAsync(SyncTarget target, IReadOnlyList<SessionInfo> sessions);

        Task<LaunchConflictChoice> ResolveLaunchConflictAsync(SyncConflict conflict);

        Task<ExitConflictChoice> ResolveExitConflictAsync(SyncConflict conflict);
    }

    public enum LaunchOutcome
    {
        NoCloudCopy,
        UpToDate,
        Downloaded,
        LocalNewer,
        KeptLocal,
        PlayingOffline,
        Cancelled,
    }

    public sealed class LaunchResult
    {
        public LaunchOutcome Outcome { get; set; }

        public bool ProceedWithLaunch => Outcome != LaunchOutcome.Cancelled;

        /// <summary>Local backup taken before downloading, if any.</summary>
        public string BackupPath { get; set; }

        public CloudState Remote { get; set; }

        public Exception Error { get; set; }

        public override string ToString() => Outcome.ToString();
    }

    public enum ExitOutcome
    {
        NoChanges,
        Uploaded,
        TookCloud,
        Deferred,
        CloudUnavailable,
    }

    public sealed class DownloadResult
    {
        public bool NothingInCloud { get; set; }

        public bool AlreadyUpToDate { get; set; }

        public CloudState Remote { get; set; }

        public string BackupPath { get; set; }
    }

    public sealed class ExitResult
    {
        public ExitOutcome Outcome { get; set; }

        /// <summary>The new cloud state after an upload.</summary>
        public CloudState Uploaded { get; set; }

        public string BackupPath { get; set; }

        public Exception Error { get; set; }

        public override string ToString() => Outcome.ToString();
    }
}
