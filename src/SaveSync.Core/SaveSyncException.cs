using System;

namespace SaveSync.Core
{
    public class SaveSyncException : Exception
    {
        public SaveSyncException(string message) : base(message) { }

        public SaveSyncException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>A save path placeholder couldn't be resolved, or a path doesn't resolve to an absolute path.</summary>
    public class PathTokenException : SaveSyncException
    {
        public PathTokenException(string message) : base(message) { }
    }

    /// <summary>A save folder holds far more data than a save should: almost always a wrong path (e.g. the whole install folder).</summary>
    public class SaveRootTooLargeException : SaveSyncException
    {
        public SaveRootTooLargeException(string message) : base(message) { }
    }

    /// <summary>A snapshot's content doesn't match its manifest or the cloud state that points to it.</summary>
    public class SnapshotIntegrityException : SaveSyncException
    {
        public SnapshotIntegrityException(string message) : base(message) { }
    }

    /// <summary>Any failure talking to the cloud store (offline, auth, quota, missing file...). The inner exception has the details.</summary>
    public class CloudUnavailableException : SaveSyncException
    {
        public CloudUnavailableException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// A store refused to write the state because another PC wrote it after this PC read it (a conditional write,
    /// such as OneDrive's If-Match). The engine treats it like its own re-check finding a new revision.
    /// </summary>
    public class CloudStateChangedException : SaveSyncException
    {
        public CloudStateChangedException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>Another PC committed a new revision while this PC was uploading.</summary>
    internal class RemoteChangedException : SaveSyncException
    {
        public RemoteChangedException(string message) : base(message) { }
    }
}
