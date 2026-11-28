using SaveSync.Core.Paths;
using System.Collections.Generic;
using System.Linq;

namespace SaveSync.Core.Model
{
    /// <summary>A game's sync setup, shared by all PCs (game.json in the game's cloud folder).</summary>
    public sealed class GameSyncConfig
    {
        public int SchemaVersion { get; set; } = 1;

        public string SyncId { get; set; }

        public string DisplayName { get; set; }

        public List<SaveRootConfig> Roots { get; set; } = new List<SaveRootConfig>();

        /// <summary>Resolves the portable paths for this PC. Throws <see cref="PathTokenException"/> if a placeholder has no value.</summary>
        public IReadOnlyList<ResolvedRoot> Resolve(PathContext context)
        {
            return Roots.Select(r => new ResolvedRoot(PathTokens.Expand(r.Path, context), new PathFilter(r.Include, r.Exclude))).ToList();
        }
    }

    /// <summary>One save folder, in portable form (e.g. <c>%APPDATA%\Studio\Game\Saves</c>), with optional globs.</summary>
    public sealed class SaveRootConfig
    {
        public string Path { get; set; }

        public List<string> Include { get; set; } = new List<string> { "**" };

        public List<string> Exclude { get; set; } = new List<string>();
    }

    /// <summary>A save folder resolved to an absolute path on this PC.</summary>
    public sealed class ResolvedRoot
    {
        public ResolvedRoot(string directory, PathFilter filter = null)
        {
            Directory = directory;
            Filter = filter ?? PathFilter.All;
        }

        public string Directory { get; }

        public PathFilter Filter { get; }
    }
}
