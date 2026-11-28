using SaveSync.Core.IO;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SaveSync.Core.Model
{
    /// <summary>On this PC: which launcher game (Playnite's Game.Id) syncs under which sync ID, with a copy of its setup.</summary>
    public sealed class GameLink
    {
        /// <summary>The launcher's ID for the game on this PC (Playnite's Game.Id).</summary>
        public string GameKey { get; set; }

        public string GameName { get; set; }

        /// <summary>Null when <see cref="Ignored"/>.</summary>
        public string SyncId { get; set; }

        /// <summary>Local copy of the game's game.json, so launches don't need to fetch it.</summary>
        public GameSyncConfig Config { get; set; }

        /// <summary>The user said not to offer syncing for this game.</summary>
        public bool Ignored { get; set; }

        [Newtonsoft.Json.JsonIgnore]
        public bool IsActive => !Ignored && SyncId != null && Config != null && Config.Roots.Count > 0;
    }

    /// <summary>All of this PC's game links, in one JSON file (links.json in the plugin data folder).</summary>
    public sealed class LinkStore
    {
        private readonly string path;
        private readonly object gate = new object();
        private Dictionary<string, GameLink> links;

        public LinkStore(string path)
        {
            this.path = path;
        }

        public GameLink Get(string gameKey)
        {
            lock (gate)
            {
                return Links().TryGetValue(gameKey, out var link) ? Clone(link) : null;
            }
        }

        public IReadOnlyList<GameLink> All()
        {
            lock (gate)
            {
                return Links().Values.Select(Clone).ToList();
            }
        }

        public void Save(GameLink link)
        {
            if (string.IsNullOrEmpty(link.GameKey))
            {
                throw new ArgumentException("A link needs a game key.");
            }

            if (!link.Ignored)
            {
                SyncIds.Validate(link.SyncId);
            }

            lock (gate)
            {
                Links()[link.GameKey] = Clone(link);
                Write();
            }
        }

        public void Remove(string gameKey)
        {
            lock (gate)
            {
                if (Links().Remove(gameKey))
                {
                    Write();
                }
            }
        }

        private Dictionary<string, GameLink> Links()
        {
            if (links == null)
            {
                var list = File.Exists(path) ? Json.FromBytes<List<GameLink>>(File.ReadAllBytes(path)) : null;
                links = (list ?? new List<GameLink>())
                    .Where(l => !string.IsNullOrEmpty(l.GameKey))
                    .GroupBy(l => l.GameKey, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
            }

            return links;
        }

        private void Write()
        {
            AtomicFile.WriteAllBytes(path, Json.ToBytes(links.Values.OrderBy(l => l.GameName, StringComparer.OrdinalIgnoreCase).ToList()));
        }

        /// <summary>Callers get copies, so editing one doesn't change the store until it's saved.</summary>
        private static GameLink Clone(GameLink link) => Json.FromBytes<GameLink>(Json.ToBytes(link));
    }
}
