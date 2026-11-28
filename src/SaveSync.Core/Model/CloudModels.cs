using System;

namespace SaveSync.Core.Model
{
    /// <summary>
    /// state.json in a game's cloud folder: which snapshot is current. It's written last when uploading,
    /// so it always points at a complete snapshot.
    /// </summary>
    public sealed class CloudState
    {
        public int SchemaVersion { get; set; } = 1;

        /// <summary>Increases by one with every upload. Decisions compare revisions, never clocks.</summary>
        public long Revision { get; set; }

        /// <summary>File name of the current snapshot in the game's snapshots folder.</summary>
        public string Snapshot { get; set; }

        /// <summary>
        /// The store's own handle for the snapshot (the Drive file ID), so another PC can fetch it directly instead
        /// of searching by name, which Drive can take a while to index. Null for stores that address files by name.
        /// </summary>
        public string SnapshotRef { get; set; }

        /// <summary>The snapshot zip's size, for download progress. Null in states written before 0.2.0.</summary>
        public long? SnapshotBytes { get; set; }

        /// <summary><see cref="SaveManifest.ContentHash"/> of the current snapshot.</summary>
        public string ContentHash { get; set; }

        public int FileCount { get; set; }

        public long TotalBytes { get; set; }

        public DateTime UploadedUtc { get; set; }

        public string Machine { get; set; }
    }

    /// <summary>sessions/&lt;machine&gt;.json: "this PC is playing the game right now". Each PC writes only its own file.</summary>
    public sealed class SessionInfo
    {
        public string Machine { get; set; }

        public DateTime StartedUtc { get; set; }

        public string GameName { get; set; }
    }

    public sealed class SnapshotInfo
    {
        public SnapshotInfo(string name, long sizeBytes)
        {
            Name = name;
            SizeBytes = sizeBytes;
        }

        public string Name { get; }

        public long SizeBytes { get; }
    }
}
