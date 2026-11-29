using SaveSync.Core.Cloud;
using SaveSync.Core.Tests.Support;
using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace SaveSync.Core.Tests
{
    public class LocalFolderStoreTests : IDisposable
    {
        private readonly TempDir temp = new TempDir();

        public void Dispose() => temp.Dispose();

        [Theory]
        [MemberData(nameof(CloudStoreContract.Names), MemberType = typeof(CloudStoreContract))]
        public Task MeetsTheStoreContract(string check)
        {
            Directory.CreateDirectory(temp.Sub("cloud"));
            return CloudStoreContract.RunAsync(check, new LocalFolderStore(temp.Sub("cloud")));
        }

        [Theory]
        [MemberData(nameof(CloudStoreContract.Names), MemberType = typeof(CloudStoreContract))]
        public Task MeetsTheStoreContract_CreatingItsFolder(string check)
        {
            Directory.CreateDirectory(temp.Sub("share"));
            return CloudStoreContract.RunAsync(check, new LocalFolderStore(temp.Sub("share", "PlayniteSaveSync"), createRoot: true));
        }

        [Fact]
        public async Task CreatesItsFolder_OnlyInAFolderThatExists()
        {
            Directory.CreateDirectory(temp.Sub("share"));
            var store = new LocalFolderStore(temp.Sub("share", "PlayniteSaveSync"), createRoot: true);

            Assert.Empty(await store.ListGameIdsAsync(default));
            Assert.True(Directory.Exists(temp.Sub("share", "PlayniteSaveSync")));

            // A share that isn't there (a NAS that's off) is an error, not a reason to create folders.
            var offline = new LocalFolderStore(temp.Sub("offline", "PlayniteSaveSync"), createRoot: true);
            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => offline.ListGameIdsAsync(default));
            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => offline.GetStateAsync("steam-1245620", default));
            Assert.False(Directory.Exists(temp.Sub("offline")));
        }

        [Fact]
        public async Task WithoutCreateRoot_AMissingFolderIsAnError()
        {
            var store = new LocalFolderStore(temp.Sub("missing"));

            await Assert.ThrowsAsync<DirectoryNotFoundException>(() => store.ListGameIdsAsync(default));
            Assert.False(Directory.Exists(temp.Sub("missing")));
        }
    }
}
