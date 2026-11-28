using SaveSync.Core.Model;
using SaveSync.Core.Snapshots;
using SaveSync.Core.Sync;
using Xunit;

namespace SaveSync.Core.Tests
{
    /// <summary>
    /// The decision table from PLAN.md §4.5. Hashes are stand-ins: "" means no local save files.
    /// baseRev 0 = this PC never synced; remoteRev 0 = nothing in the cloud.
    /// </summary>
    public class SyncDecisionsTests
    {
        [Theory]
        // No cloud copy yet.
        [InlineData("h1", 0, null, 0, null, LaunchDecision.NoCloudCopy, null)]
        [InlineData("", 0, null, 0, null, LaunchDecision.NoCloudCopy, null)]
        // Local already equals the cloud, whatever the base says.
        [InlineData("h2", 1, "h1", 2, "h2", LaunchDecision.UpToDate, null)]
        [InlineData("h2", 0, null, 2, "h2", LaunchDecision.UpToDate, null)]
        // No local saves: always download (e.g. first launch on the second PC).
        [InlineData("", 0, null, 3, "h3", LaunchDecision.Download, null)]
        [InlineData("", 1, "h1", 1, "h1", LaunchDecision.Download, null)]
        // Never synced on this PC, different saves on both sides.
        [InlineData("h1", 0, null, 1, "h2", LaunchDecision.Conflict, ConflictReason.NeverSynced)]
        // Only the cloud changed.
        [InlineData("h1", 1, "h1", 2, "h2", LaunchDecision.Download, null)]
        // Only the local saves changed (e.g. offline play or a failed upload).
        [InlineData("h3", 1, "h1", 1, "h1", LaunchDecision.LocalNewer, null)]
        // Both changed.
        [InlineData("h3", 1, "h1", 2, "h2", LaunchDecision.Conflict, ConflictReason.BothChanged)]
        // Inconsistent (can't happen in this protocol): never guess.
        [InlineData("h1", 1, "h1", 1, "h9", LaunchDecision.Conflict, ConflictReason.BothChanged)]
        public void BeforeLaunch(string localHash, long baseRev, string baseHash, long remoteRev, string remoteHash,
            LaunchDecision expected, ConflictReason? expectedReason)
        {
            var verdict = SyncDecisions.BeforeLaunch(Local(localHash), Base(baseRev, baseHash), Remote(remoteRev, remoteHash));
            Assert.Equal(expected, verdict.Decision);
            Assert.Equal(expectedReason, verdict.Reason);
        }

        [Theory]
        // Local equals the cloud.
        [InlineData("h2", 1, "h1", 2, "h2", ExitDecision.NoChanges, null)]
        // This session changed nothing, even though the cloud moved on meanwhile.
        [InlineData("h1", 1, "h1", 2, "h2", ExitDecision.NoChanges, null)]
        // First upload ever, unless there's nothing to upload.
        [InlineData("h1", 0, null, 0, null, ExitDecision.Upload, null)]
        [InlineData("", 0, null, 0, null, ExitDecision.NoChanges, null)]
        // The cloud copy is gone (another account or folder, or deleted): put this PC's saves there, even unchanged.
        [InlineData("h1", 1, "h1", 0, null, ExitDecision.Upload, null)]
        [InlineData("", 1, "h1", 0, null, ExitDecision.NoChanges, null)]
        // Normal case: local changed, cloud didn't.
        [InlineData("h3", 1, "h1", 1, "h1", ExitDecision.Upload, null)]
        // Another PC uploaded while this one played.
        [InlineData("h3", 1, "h1", 2, "h2", ExitDecision.Conflict, ConflictReason.BothChanged)]
        // Saves vanished (wrong path?): never upload an empty snapshot over real saves on its own.
        [InlineData("", 1, "h1", 1, "h1", ExitDecision.Conflict, ConflictReason.LocalSavesEmpty)]
        // Never synced and different from the cloud.
        [InlineData("h1", 0, null, 1, "h2", ExitDecision.Conflict, ConflictReason.NeverSynced)]
        public void AfterExit(string localHash, long baseRev, string baseHash, long remoteRev, string remoteHash,
            ExitDecision expected, ConflictReason? expectedReason)
        {
            var verdict = SyncDecisions.AfterExit(Local(localHash), Base(baseRev, baseHash), Remote(remoteRev, remoteHash));
            Assert.Equal(expected, verdict.Decision);
            Assert.Equal(expectedReason, verdict.Reason);
        }

        private static SaveManifest Local(string hash)
        {
            return hash == ""
                ? SaveManifest.Create(new ManifestEntry[0])
                : new SaveManifest { ContentHash = hash, Files = { new ManifestEntry { Path = "slot1.sav" } } };
        }

        private static LocalSyncState Base(long revision, string hash)
        {
            return revision == 0
                ? new LocalSyncState { SyncId = "steam-1" }
                : new LocalSyncState { SyncId = "steam-1", BaseRevision = revision, BaseHash = hash };
        }

        private static CloudState Remote(long revision, string hash)
        {
            return revision == 0 ? null : new CloudState { Revision = revision, ContentHash = hash, Snapshot = "r" + revision + "_x.zip" };
        }
    }
}
