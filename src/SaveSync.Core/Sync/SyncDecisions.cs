using SaveSync.Core.Model;
using SaveSync.Core.Snapshots;

namespace SaveSync.Core.Sync
{
    public enum LaunchDecision
    {
        /// <summary>Nothing in the cloud yet: launch; the first upload happens on exit.</summary>
        NoCloudCopy,

        /// <summary>Local saves already equal the cloud's.</summary>
        UpToDate,

        /// <summary>Only the cloud changed (or there are no local saves): back up and download.</summary>
        Download,

        /// <summary>Only the local saves changed (e.g. an earlier upload failed): launch; upload on exit.</summary>
        LocalNewer,

        /// <summary>Both changed, or this PC never synced and has different saves: ask the user.</summary>
        Conflict,
    }

    public enum ExitDecision
    {
        NoChanges,
        Upload,
        Conflict,
    }

    public enum ConflictReason
    {
        /// <summary>Local saves and the cloud both changed since this PC last synced.</summary>
        BothChanged,

        /// <summary>This PC never synced this game and its saves differ from the cloud's.</summary>
        NeverSynced,

        /// <summary>The save folders are empty but the cloud has saves: probably a wrong path, so never upload automatically.</summary>
        LocalSavesEmpty,
    }

    public sealed class Verdict<TDecision>
    {
        public Verdict(TDecision decision, ConflictReason? reason = null)
        {
            Decision = decision;
            Reason = reason;
        }

        public TDecision Decision { get; }

        /// <summary>Set when <see cref="Decision"/> is a conflict.</summary>
        public ConflictReason? Reason { get; }

        public override string ToString() => Reason == null ? Decision.ToString() : $"{Decision} ({Reason})";
    }

    /// <summary>
    /// The three-way comparison between the local saves (L), what this PC last synced (B = base), and the cloud (R).
    /// Pure functions: no I/O, so every case is unit-tested. Content is compared by hash, the cloud by revision.
    /// </summary>
    public static class SyncDecisions
    {
        public static Verdict<LaunchDecision> BeforeLaunch(SaveManifest local, LocalSyncState baseState, CloudState remote)
        {
            if (remote == null)
            {
                return new Verdict<LaunchDecision>(LaunchDecision.NoCloudCopy);
            }

            if (local.ContentHash == remote.ContentHash)
            {
                return new Verdict<LaunchDecision>(LaunchDecision.UpToDate);
            }

            if (local.IsEmpty)
            {
                // Nothing local to lose, e.g. the first launch on a second PC.
                return new Verdict<LaunchDecision>(LaunchDecision.Download);
            }

            if (baseState.BaseRevision == null)
            {
                return new Verdict<LaunchDecision>(LaunchDecision.Conflict, ConflictReason.NeverSynced);
            }

            var localChanged = local.ContentHash != baseState.BaseHash;
            var remoteChanged = remote.Revision != baseState.BaseRevision.Value;

            if (!localChanged && remoteChanged)
            {
                return new Verdict<LaunchDecision>(LaunchDecision.Download);
            }

            if (localChanged && !remoteChanged)
            {
                return new Verdict<LaunchDecision>(LaunchDecision.LocalNewer);
            }

            // Both changed. (Neither changed yet the hashes differ can't happen in this protocol; treat it as a conflict too.)
            return new Verdict<LaunchDecision>(LaunchDecision.Conflict, ConflictReason.BothChanged);
        }

        public static Verdict<ExitDecision> AfterExit(SaveManifest local, LocalSyncState baseState, CloudState remote)
        {
            if (remote != null && local.ContentHash == remote.ContentHash)
            {
                return new Verdict<ExitDecision>(ExitDecision.NoChanges);
            }

            if (remote == null)
            {
                // A first upload, or the cloud copy is gone: another account or folder, or deleted. Upload what this
                // PC has even if it didn't change since its last sync, which was with a cloud copy that's not there.
                return new Verdict<ExitDecision>(local.IsEmpty ? ExitDecision.NoChanges : ExitDecision.Upload);
            }

            if (baseState.BaseRevision != null && local.ContentHash == baseState.BaseHash)
            {
                // This session didn't change anything. If the cloud moved on meanwhile, the next launch downloads it.
                return new Verdict<ExitDecision>(ExitDecision.NoChanges);
            }

            if (local.IsEmpty)
            {
                return new Verdict<ExitDecision>(ExitDecision.Conflict, ConflictReason.LocalSavesEmpty);
            }

            if (baseState.BaseRevision == null)
            {
                return new Verdict<ExitDecision>(ExitDecision.Conflict, ConflictReason.NeverSynced);
            }

            return remote.Revision == baseState.BaseRevision.Value
                ? new Verdict<ExitDecision>(ExitDecision.Upload)
                : new Verdict<ExitDecision>(ExitDecision.Conflict, ConflictReason.BothChanged);
        }
    }
}
