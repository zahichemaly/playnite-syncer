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
    }
}
