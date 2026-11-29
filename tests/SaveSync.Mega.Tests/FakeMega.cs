using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Mega.Tests
{
    /// <summary>
    /// An in-memory MEGA account that behaves like the real one where it matters to the store: files can't be
    /// replaced, every listing is the whole account, creation times are whole seconds, and a node that's gone
    /// is reported as <see cref="MegaNotFoundException"/>.
    /// </summary>
    internal sealed class FakeMega : IMegaNodes
    {
        private readonly object gate = new object();
        private readonly Dictionary<string, Entry> entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private int lastId;

        public FakeMega()
        {
            CloudDrive = Add(null, string.Empty, MegaNodeKind.CloudDrive, null);
            Add(null, string.Empty, MegaNodeKind.Other, null); // the rubbish bin
        }

        public MegaNode CloudDrive { get; }

        /// <summary>The clock for creation times, which MEGA keeps to the second.</summary>
        public DateTime Now { get; set; } = new DateTime(2026, 11, 28, 10, 0, 0, DateTimeKind.Utc);

        public int Listings { get; private set; }

        public int Deletes { get; private set; }

        /// <summary>Runs inside the next download, before it reads the file (to change the account mid-call).</summary>
        public Action BeforeNextDownload { get; set; }

        public Task<IReadOnlyList<MegaNode>> GetAllAsync(CancellationToken cancel)
        {
            lock (gate)
            {
                Listings++;
                return Task.FromResult<IReadOnlyList<MegaNode>>(entries.Values.Select(e => e.Node).ToList());
            }
        }

        public Task<MegaNode> CreateFolderAsync(MegaNode parent, string name, CancellationToken cancel)
        {
            lock (gate)
            {
                Require(parent);
                return Task.FromResult(Add(parent, name, MegaNodeKind.Folder, null));
            }
        }

        public async Task<MegaNode> UploadAsync(MegaNode parent, string name, Stream content, CancellationToken cancel)
        {
            var buffer = new MemoryStream();
            await content.CopyToAsync(buffer).ConfigureAwait(false);
            lock (gate)
            {
                Require(parent);
                return Add(parent, name, MegaNodeKind.File, buffer.ToArray());
            }
        }

        public async Task DownloadAsync(MegaNode file, Stream destination, CancellationToken cancel)
        {
            var before = BeforeNextDownload;
            BeforeNextDownload = null;
            before?.Invoke();

            byte[] content;
            lock (gate)
            {
                content = Require(file).Content;
            }

            await destination.WriteAsync(content, 0, content.Length, cancel).ConfigureAwait(false);
        }

        public Task DeleteAsync(MegaNode node, CancellationToken cancel)
        {
            lock (gate)
            {
                Require(node);
                Remove(node.Id);
                Deletes++;
                return Task.FromResult(0);
            }
        }

        // ---- Helpers for setting up and inspecting the account -----------------------------------------------------

        public MegaNode AddFolder(MegaNode parent, string name)
        {
            lock (gate)
            {
                return Add(parent, name, MegaNodeKind.Folder, null);
            }
        }

        public MegaNode AddFile(MegaNode parent, string name, byte[] content)
        {
            lock (gate)
            {
                return Add(parent, name, MegaNodeKind.File, content);
            }
        }

        public MegaNode Folder(params string[] path)
        {
            lock (gate)
            {
                var current = CloudDrive;
                foreach (var name in path)
                {
                    current = entries.Values.Select(e => e.Node)
                        .Where(n => n.ParentId == current.Id && n.Kind == MegaNodeKind.Folder && n.Name == name)
                        .OrderBy(n => n.CreatedUtc).ThenBy(n => n.Id, StringComparer.Ordinal)
                        .FirstOrDefault();
                    if (current == null)
                    {
                        return null;
                    }
                }

                return current;
            }
        }

        /// <summary>The names of the files directly in a folder, sorted.</summary>
        public IReadOnlyList<string> FileNames(params string[] path)
        {
            lock (gate)
            {
                var folder = Folder(path);
                return folder == null
                    ? new string[0]
                    : entries.Values.Select(e => e.Node)
                        .Where(n => n.ParentId == folder.Id && n.Kind == MegaNodeKind.File)
                        .Select(n => n.Name)
                        .OrderBy(n => n, StringComparer.Ordinal)
                        .ToList();
            }
        }

        public int CountFolders(MegaNode parent, string name)
        {
            lock (gate)
            {
                return entries.Values.Count(e => e.Node.ParentId == parent.Id && e.Node.Kind == MegaNodeKind.Folder && e.Node.Name == name);
            }
        }

        private MegaNode Add(MegaNode parent, string name, MegaNodeKind kind, byte[] content)
        {
            var id = "H" + (++lastId).ToString("D5");
            var created = new DateTime(Now.Ticks - Now.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc);
            var node = new MegaNode(id, parent?.Id, name, kind, content?.Length ?? 0, created);
            entries[id] = new Entry(node, content);
            return node;
        }

        private Entry Require(MegaNode node)
        {
            if (!entries.TryGetValue(node.Id, out var entry))
            {
                throw new MegaNotFoundException($"{node} doesn't exist.");
            }

            return entry;
        }

        private void Remove(string id)
        {
            foreach (var child in entries.Values.Where(e => e.Node.ParentId == id).Select(e => e.Node.Id).ToList())
            {
                Remove(child);
            }

            entries.Remove(id);
        }

        private sealed class Entry
        {
            public Entry(MegaNode node, byte[] content)
            {
                Node = node;
                Content = content;
            }

            public MegaNode Node { get; }

            public byte[] Content { get; }
        }
    }
}
