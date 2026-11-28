using SaveSync.Core.IO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SaveSync.Core.Model
{
    /// <summary>What this PC knows about one game's sync (state/&lt;SyncId&gt;.json in the plugin data folder).</summary>
    public sealed class LocalSyncState
    {
        public string SyncId { get; set; }

        /// <summary>The cloud revision this PC last synced to (downloaded, uploaded, or accepted). Null if never synced.</summary>
        public long? BaseRevision { get; set; }

        /// <summary>Content hash of the local saves right after that sync.</summary>
        public string BaseHash { get; set; }

        /// <summary>A game session started and its exit sync hasn't finished (crash, power loss, Playnite closed).</summary>
        public bool SessionOpen { get; set; }

        /// <summary>Local changes still need uploading (offline play, failed upload, "decide later").</summary>
        public bool PendingUpload { get; set; }

        public DateTime? LastSyncUtc { get; set; }
    }

    public sealed class LocalStateStore
    {
        private readonly string directory;

        public LocalStateStore(string directory)
        {
            this.directory = directory;
        }

        public LocalSyncState Load(string syncId)
        {
            SyncIds.Validate(syncId);
            var path = PathFor(syncId);
            if (!File.Exists(path))
            {
                return new LocalSyncState { SyncId = syncId };
            }

            var state = Json.FromBytes<LocalSyncState>(File.ReadAllBytes(path)) ?? new LocalSyncState();
            state.SyncId = syncId;
            return state;
        }

        public void Save(LocalSyncState state)
        {
            SyncIds.Validate(state.SyncId);
            AtomicFile.WriteAllBytes(PathFor(state.SyncId), Json.ToBytes(state));
        }

        /// <summary>All games this PC has state for; used at startup to find unfinished sessions.</summary>
        public IReadOnlyList<LocalSyncState> LoadAll()
        {
            if (!Directory.Exists(directory))
            {
                return new LocalSyncState[0];
            }

            return Directory.EnumerateFiles(directory, "*.json")
                .Select(Path.GetFileNameWithoutExtension)
                .Where(SyncIds.IsValid)
                .Select(Load)
                .ToList();
        }

        private string PathFor(string syncId) => Path.Combine(directory, syncId + ".json");
    }
}
