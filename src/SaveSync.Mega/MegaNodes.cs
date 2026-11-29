using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Mega
{
    public enum MegaNodeKind
    {
        File,
        Folder,

        /// <summary>The top of the account's Cloud Drive.</summary>
        CloudDrive,

        /// <summary>The inbox, the rubbish bin and anything else the store doesn't use.</summary>
        Other,
    }

    /// <summary>A file or folder in the MEGA account, as the store sees it.</summary>
    public sealed class MegaNode
    {
        public MegaNode(string id, string parentId, string name, MegaNodeKind kind, long size, DateTime? createdUtc, object native = null)
        {
            Id = id;
            ParentId = parentId;
            Name = name;
            Kind = kind;
            Size = size;
            CreatedUtc = createdUtc;
            Native = native;
        }

        /// <summary>MEGA's handle, which stays the same for the node's life.</summary>
        public string Id { get; }

        public string ParentId { get; }

        public string Name { get; }

        public MegaNodeKind Kind { get; }

        public long Size { get; }

        /// <summary>Whole seconds only: two files made in the same second have the same time.</summary>
        public DateTime? CreatedUtc { get; }

        /// <summary>The library's own node, which its calls need.</summary>
        internal object Native { get; }

        public override string ToString() => $"{Kind} '{Name}' ({Id})";
    }

    /// <summary>
    /// The MEGA calls the store makes. <see cref="MegaAccount"/> implements it over MegaApiClient; the tests use an
    /// in-memory fake.
    /// </summary>
    public interface IMegaNodes
    {
        /// <summary>Every node in the account. MEGA has no call that lists a single folder.</summary>
        Task<IReadOnlyList<MegaNode>> GetAllAsync(CancellationToken cancel);

        Task<MegaNode> CreateFolderAsync(MegaNode parent, string name, CancellationToken cancel);

        /// <summary>Always adds a new file: MEGA can't replace a file's contents.</summary>
        Task<MegaNode> UploadAsync(MegaNode parent, string name, Stream content, CancellationToken cancel);

        Task DownloadAsync(MegaNode file, Stream destination, CancellationToken cancel);

        /// <summary>Deletes for good, rather than moving it to the rubbish bin, which counts against the storage.</summary>
        Task DeleteAsync(MegaNode node, CancellationToken cancel);
    }

    /// <summary>Syncer needs a MEGA sign-in: there's none on this PC, or MEGA ended the session.</summary>
    public class MegaSignInRequiredException : Exception
    {
        public MegaSignInRequiredException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>MEGA says a node doesn't exist (anymore). The store then looks again with a fresh listing.</summary>
    public class MegaNotFoundException : Exception
    {
        public MegaNotFoundException(string message, Exception inner = null) : base(message, inner) { }
    }
}
