using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using Xunit;

namespace SaveSync.GoogleDrive.Tests.Live
{
    /// <summary>
    /// Live tests talk to the real Google Drive of whoever signed in through the plugin. They're off unless
    /// SAVESYNC_DRIVE_TESTS=1. They need google-client.json in the repo root and a stored sign-in: by default the
    /// plugin's (%APPDATA%\Playnite\ExtensionsData\&lt;plugin id&gt;\google-token.bin), or SAVESYNC_DRIVE_TOKEN.
    /// Everything they create goes into a new "PlayniteSaveSync-test-…" folder, which is moved to the Drive
    /// trash at the end.
    /// </summary>
    internal static class LiveDriveEnvironment
    {
        public const string EnableVariable = "SAVESYNC_DRIVE_TESTS";
        public const string TokenVariable = "SAVESYNC_DRIVE_TOKEN";

        private const string PluginId = "809b45c2-c7c2-4b23-8b7f-12302106fcda";

        private static readonly Lazy<string> skipReason = new Lazy<string>(FindSkipReason);

        /// <summary>Null when live tests can run.</summary>
        public static string SkipReason => skipReason.Value;

        public static string ClientFile { get; private set; }

        public static string TokenFile { get; private set; }

        private static string FindSkipReason()
        {
            if (Environment.GetEnvironmentVariable(EnableVariable) != "1")
            {
                return $"Live Google Drive tests are off. Set {EnableVariable}=1 to run them.";
            }

            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "SaveSync.slnx")))
            {
                directory = directory.Parent;
            }

            ClientFile = directory == null ? null : Path.Combine(directory.FullName, GoogleClientConfig.FileName);
            if (ClientFile == null || !File.Exists(ClientFile))
            {
                return $"{GoogleClientConfig.FileName} isn't in the repository root.";
            }

            TokenFile = Environment.GetEnvironmentVariable(TokenVariable)
                        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Playnite", "ExtensionsData", PluginId, "google-token.bin");
            if (!File.Exists(TokenFile))
            {
                return $"No stored Google sign-in at '{TokenFile}'. Sign in from the plugin first, or set {TokenVariable}.";
            }

            return null;
        }
    }

    public sealed class LiveDriveFactAttribute : FactAttribute
    {
        public LiveDriveFactAttribute()
        {
            Skip = LiveDriveEnvironment.SkipReason;
        }
    }

    public sealed class LiveDriveTheoryAttribute : TheoryAttribute
    {
        public LiveDriveTheoryAttribute()
        {
            Skip = LiveDriveEnvironment.SkipReason;
        }
    }

    /// <summary>One signed-in Drive client and a throwaway root folder, shared by a test class.</summary>
    public sealed class LiveDrive : IDisposable
    {
        private readonly string tokenCopy;

        public LiveDrive()
        {
            RootFolderName = "PlayniteSaveSync-test-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            if (LiveDriveEnvironment.SkipReason != null)
            {
                return;
            }

            // Work on a copy: if Google rejected the sign-in, GoogleAuth would delete the token file.
            tokenCopy = Path.Combine(Path.GetTempPath(), "SaveSyncTests", "token-" + Guid.NewGuid().ToString("N") + ".bin");
            Directory.CreateDirectory(Path.GetDirectoryName(tokenCopy));
            File.Copy(LiveDriveEnvironment.TokenFile, tokenCopy);

            var client = GoogleClientConfig.Load(LiveDriveEnvironment.ClientFile);
            Http = GoogleHttp.CreateClient();
            Drive = new DriveClient(new GoogleAuth(client.ClientId, client.ClientSecret, tokenCopy, Http), Http)
            {
                // Small enough that the 3 MB contract check exercises resumable, chunked uploads.
                ResumableThreshold = 1024 * 1024,
                ChunkSize = 256 * 1024,
            };
        }

        public HttpClient Http { get; }

        public DriveClient Drive { get; }

        public string RootFolderName { get; }

        /// <summary>A new store over the shared test folder. Separate instances behave like separate PCs (no shared cache).</summary>
        public GoogleDriveStore NewStore() => new GoogleDriveStore(Drive, RootFolderName);

        public void Dispose()
        {
            if (Drive == null)
            {
                return;
            }

            try
            {
                foreach (var folder in Drive.FindFoldersAsync(RootFolderName, "root", CancellationToken.None).GetAwaiter().GetResult())
                {
                    Drive.TrashAsync(folder.Id, CancellationToken.None).GetAwaiter().GetResult();
                }
            }
            finally
            {
                File.Delete(tokenCopy);
                Http.Dispose();
            }
        }
    }
}
