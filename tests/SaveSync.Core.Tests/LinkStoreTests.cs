using SaveSync.Core.Model;
using SaveSync.Core.Tests.Support;
using System;
using System.Collections.Generic;
using Xunit;

namespace SaveSync.Core.Tests
{
    public class LinkStoreTests : IDisposable
    {
        private readonly TempDir temp = new TempDir();

        public void Dispose() => temp.Dispose();

        [Fact]
        public void Links_ArePersistedAndRemoved()
        {
            var path = temp.Sub("links.json");
            new LinkStore(path).Save(Link("game-1", "steam-570"));
            new LinkStore(path).Save(new GameLink { GameKey = "game-2", GameName = "Ignored game", Ignored = true });

            var reopened = new LinkStore(path);
            Assert.Equal("steam-570", reopened.Get("game-1").SyncId);
            Assert.Equal(@"%APPDATA%\Valve\Saves", reopened.Get("GAME-1").Config.Roots[0].Path);
            Assert.True(reopened.Get("game-1").IsActive);
            Assert.False(reopened.Get("game-2").IsActive);
            Assert.Equal(2, reopened.All().Count);

            reopened.Remove("game-1");
            Assert.Null(new LinkStore(path).Get("game-1"));
        }

        [Fact]
        public void Get_ReturnsACopy()
        {
            var store = new LinkStore(temp.Sub("links.json"));
            store.Save(Link("game-1", "steam-570"));

            store.Get("game-1").SyncId = "changed-without-saving";

            Assert.Equal("steam-570", store.Get("game-1").SyncId);
        }

        [Fact]
        public void Save_RejectsAnInvalidSyncId()
        {
            var store = new LinkStore(temp.Sub("links.json"));
            Assert.Throws<ArgumentException>(() => store.Save(Link("game-1", "../escape")));
        }

        private static GameLink Link(string key, string syncId)
        {
            return new GameLink
            {
                GameKey = key,
                GameName = "Game " + key,
                SyncId = syncId,
                Config = new GameSyncConfig
                {
                    SyncId = syncId,
                    Roots = new List<SaveRootConfig> { new SaveRootConfig { Path = @"%APPDATA%\Valve\Saves" } },
                },
            };
        }
    }
}
