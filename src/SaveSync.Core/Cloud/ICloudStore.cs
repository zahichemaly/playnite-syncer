using SaveSync.Core.Model;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Core.Cloud
{
    /// <summary>
    /// Where synced saves live. Layout per game (folder named by its sync ID):
    /// <code>
    /// &lt;SyncId&gt;/game.json            shared configuration (GameSyncConfig)
    /// &lt;SyncId&gt;/state.json           current revision (CloudState), written last
    /// &lt;SyncId&gt;/snapshots/*.zip      snapshot history
    /// &lt;SyncId&gt;/sessions/&lt;pc&gt;.json  "playing now" markers, one per PC
    /// </code>
    /// Implementations: <see cref="LocalFolderStore"/> (tests, network shares) and the Google Drive store (plugin).
    /// Any failure may be thrown as any exception; the engine treats them all as "cloud unavailable".
    /// </summary>
    public interface ICloudStore
    {
        Task<IReadOnlyList<string>> ListGameIdsAsync(CancellationToken cancel);

        /// <summary>Null if the game has no configuration in the cloud.</summary>
        Task<GameSyncConfig> GetConfigAsync(string syncId, CancellationToken cancel);

        Task PutConfigAsync(GameSyncConfig config, CancellationToken cancel);

        /// <summary>Null if nothing was uploaded for the game yet.</summary>
        Task<CloudState> GetStateAsync(string syncId, CancellationToken cancel);

        Task PutStateAsync(string syncId, CloudState state, CancellationToken cancel);

        /// <summary>Returns the store's handle for the new snapshot (see <see cref="CloudState.SnapshotRef"/>), or null.</summary>
        Task<string> UploadSnapshotAsync(string syncId, string name, Stream content, CancellationToken cancel);

        /// <param name="reference">The handle <see cref="UploadSnapshotAsync"/> returned, if known; the name is the fallback.</param>
        Task DownloadSnapshotAsync(string syncId, string name, string reference, Stream destination, CancellationToken cancel);

        Task<IReadOnlyList<SnapshotInfo>> ListSnapshotsAsync(string syncId, CancellationToken cancel);

        Task DeleteSnapshotAsync(string syncId, string name, CancellationToken cancel);

        Task PutSessionAsync(string syncId, SessionInfo session, CancellationToken cancel);

        Task DeleteSessionAsync(string syncId, string machine, CancellationToken cancel);

        Task<IReadOnlyList<SessionInfo>> ListSessionsAsync(string syncId, CancellationToken cancel);

        /// <summary>
        /// Optional speed-up, run in the background: looks up whatever the next launch and quit syncs of this game
        /// need, so they don't have to. Nothing depends on it having run.
        /// </summary>
        Task PrepareAsync(string syncId, CancellationToken cancel);
    }
}
