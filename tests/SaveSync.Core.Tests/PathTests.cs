using SaveSync.Core.Paths;
using System.Collections.Generic;
using Xunit;

namespace SaveSync.Core.Tests
{
    public class PathTokensTests
    {
        private static PathContext Alice() => new PathContext(new Dictionary<string, string>
        {
            [PathContext.UserProfile] = @"C:\Users\Alice",
            [PathContext.AppData] = @"C:\Users\Alice\AppData\Roaming",
            [PathContext.LocalAppData] = @"C:\Users\Alice\AppData\Local",
            [PathContext.LocalLow] = @"C:\Users\Alice\AppData\LocalLow",
            [PathContext.SavedGames] = @"C:\Users\Alice\Saved Games",
            [PathContext.Documents] = @"D:\OneDrive\Documents",
            [PathContext.InstallDir] = @"E:\Games\Foo\",
        });

        private static PathContext Bob() => new PathContext(new Dictionary<string, string>
        {
            [PathContext.UserProfile] = @"C:\Users\Bob",
            [PathContext.AppData] = @"C:\Users\Bob\AppData\Roaming",
            [PathContext.InstallDir] = @"D:\SteamLibrary\steamapps\common\Foo",
        });

        [Theory]
        [InlineData(@"%APPDATA%\Studio\Game", @"C:\Users\Alice\AppData\Roaming\Studio\Game")]
        [InlineData(@"%appdata%/Studio/Game/", @"C:\Users\Alice\AppData\Roaming\Studio\Game")]
        [InlineData(@"{LocalLow}\Studio", @"C:\Users\Alice\AppData\LocalLow\Studio")]
        [InlineData(@"{SavedGames}\Foo", @"C:\Users\Alice\Saved Games\Foo")]
        [InlineData(@"{InstallDir}\saves", @"E:\Games\Foo\saves")]
        [InlineData(@"{Documents}\My Games\Foo", @"D:\OneDrive\Documents\My Games\Foo")]
        [InlineData(@"F:\Saves\Foo", @"F:\Saves\Foo")]
        public void Expand_ResolvesPlaceholders(string template, string expected)
        {
            Assert.Equal(expected, PathTokens.Expand(template, Alice()));
        }

        [Theory]
        [InlineData(@"%WINDIR%\x")]
        [InlineData(@"{Desktop}\x")]
        [InlineData(@"{SavedGames}\x")] // Bob has no SavedGames value.
        public void Expand_UnknownOrMissingPlaceholder_Throws(string template)
        {
            Assert.Throws<PathTokenException>(() => PathTokens.Expand(template, Bob()));
        }

        [Theory]
        [InlineData(@"Saves\Foo")]
        [InlineData(@"\Saves\Foo")]
        [InlineData(@"C:Saves")]
        [InlineData("")]
        public void Expand_NonAbsolutePath_Throws(string template)
        {
            Assert.Throws<PathTokenException>(() => PathTokens.Expand(template, Alice()));
        }

        [Theory]
        [InlineData(@"C:\Users\Alice\AppData\Roaming\Studio\Game", @"%APPDATA%\Studio\Game")]
        [InlineData(@"C:\Users\Alice\AppData\LocalLow\Studio", @"{LocalLow}\Studio")]
        [InlineData(@"C:\Users\Alice\AppData\Local\Studio", @"%LOCALAPPDATA%\Studio")]
        [InlineData(@"C:\Users\Alice\Saved Games\Foo", @"{SavedGames}\Foo")]
        [InlineData(@"C:\Users\Alice\notes", @"%USERPROFILE%\notes")]
        [InlineData(@"C:\Users\Alice", @"%USERPROFILE%")]
        [InlineData(@"c:\users\alice\appdata\roaming\x", @"%APPDATA%\x")]
        [InlineData(@"E:\Games\Foo\saves", @"{InstallDir}\saves")]
        [InlineData(@"C:\Users\AliceBob\x", @"C:\Users\AliceBob\x")]
        [InlineData(@"F:\Elsewhere", @"F:\Elsewhere")]
        public void Collapse_UsesLongestMatchingFolder(string absolute, string expected)
        {
            Assert.Equal(expected, PathTokens.Collapse(absolute, Alice()));
        }

        [Fact]
        public void PortablePath_MovesBetweenUsersAndInstallFolders()
        {
            var portable = PathTokens.Collapse(@"C:\Users\Alice\AppData\Roaming\Studio\Game\Saves", Alice());
            Assert.Equal(@"C:\Users\Bob\AppData\Roaming\Studio\Game\Saves", PathTokens.Expand(portable, Bob()));

            var inInstall = PathTokens.Collapse(@"E:\Games\Foo\Saved", Alice());
            Assert.Equal(@"D:\SteamLibrary\steamapps\common\Foo\Saved", PathTokens.Expand(inInstall, Bob()));
        }

        [Fact]
        public void ForCurrentUser_FindsTheStandardFolders()
        {
            var context = PathContext.ForCurrentUser(@"E:\Games\Foo");
            foreach (var token in new[] { PathContext.UserProfile, PathContext.AppData, PathContext.LocalAppData, PathContext.Documents, PathContext.SavedGames, PathContext.LocalLow, PathContext.InstallDir })
            {
                Assert.True(context.TryGet(token, out var value) && value.Length > 3, token + " should have a value");
            }
        }
    }

    public class PathFilterTests
    {
        [Theory]
        [InlineData("**", "a/b/c.sav", true)]
        [InlineData("*.sav", "a.sav", true)]
        [InlineData("*.sav", "dir/a.sav", false)]
        [InlineData("**/*.sav", "a.sav", true)]
        [InlineData("**/*.sav", "x/y/a.sav", true)]
        [InlineData("**/*.sav", "x/y/a.dat", false)]
        [InlineData("save?.dat", "save1.dat", true)]
        [InlineData("save?.dat", "save10.dat", false)]
        [InlineData("Saves/**", "saves/x/y.bin", true)]
        [InlineData(@"Saves\*.bin", "Saves/y.bin", true)]
        [InlineData("file[1].sav", "file[1].sav", true)]
        [InlineData("file[1].sav", "file1.sav", false)]
        public void Include(string glob, string path, bool expected)
        {
            Assert.Equal(expected, new PathFilter(new[] { glob }, null).IsMatch(path));
        }

        [Theory]
        [InlineData("*.log", "a.log", false)]
        [InlineData("*.log", "dir/a.log", true)]
        [InlineData("**/*.log", "dir/a.log", false)]
        [InlineData("cache/**", "cache/x/y", false)]
        [InlineData("cache/**", "slot1.sav", true)]
        public void Exclude(string excludeGlob, string path, bool expected)
        {
            Assert.Equal(expected, new PathFilter(null, new[] { excludeGlob }).IsMatch(path));
        }
    }

    public class SyncIdsTests
    {
        [Theory]
        [InlineData("Steam", "1245620", "steam-1245620")]
        [InlineData("GOG", "1207658930", "gog-1207658930")]
        [InlineData(null, "abc", "library-abc")]
        public void ForLibraryGame(string source, string gameId, string expected)
        {
            Assert.Equal(expected, SyncIds.ForLibraryGame(source, gameId));
        }

        [Theory]
        [InlineData("Hollow Knight: Silksong", "custom-hollow-knight-silksong")]
        [InlineData("冥契のルペルカリア", "custom-冥契のルペルカリア")]
        [InlineData("  ¡¡!!  ", "custom-game")]
        public void ForCustomGame(string name, string expected)
        {
            var id = SyncIds.ForCustomGame(name);
            Assert.Equal(expected, id);
            Assert.True(SyncIds.IsValid(id));
        }

        [Theory]
        [InlineData("steam-1", true)]
        [InlineData("custom-冥契", true)]
        [InlineData("", false)]
        [InlineData("../x", false)]
        [InlineData("a/b", false)]
        [InlineData("a b", false)]
        [InlineData("-leading", false)]
        public void IsValid(string id, bool expected)
        {
            Assert.Equal(expected, SyncIds.IsValid(id));
        }
    }
}
