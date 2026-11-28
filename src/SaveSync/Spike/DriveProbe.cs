using Playnite.SDK;
using SaveSync.Cloud;
using SaveSync.Settings;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace SaveSync.Spike
{
    /// <summary>
    /// Phase 0 main-menu actions that check Google sign-in and whether files created by one
    /// sign-in (or PC) are visible to another under the drive.file scope.
    /// </summary>
    internal sealed class DriveProbe
    {
        private const string ProbeFolderName = "_phase0";

        private static readonly HttpClient http = CreateHttpClient();

        private readonly IPlayniteAPI api;
        private readonly Func<SaveSyncSettings> getSettings;
        private readonly string tokenPath;
        private readonly string caption;

        private GoogleAuth auth;

        public DriveProbe(IPlayniteAPI api, Func<SaveSyncSettings> getSettings, string dataDirectory, string caption)
        {
            this.api = api;
            this.getSettings = getSettings;
            this.caption = caption;
            tokenPath = Path.Combine(dataDirectory, "google-token.bin");
        }

        public void SignIn()
        {
            Run("Waiting for Google sign-in in your browser… (Cancel to stop waiting)", async progress =>
            {
                var auth = GetAuth();
                await auth.SignInAsync(progress.CancelToken);
                var user = await new DriveClient(auth, http).GetUserAsync(progress.CancelToken);
                return $"Signed in as {user}.\nGranted scopes: {auth.GrantedScopes}";
            });
        }

        public void ShowAccount()
        {
            Run("Checking the Google account…", async progress =>
            {
                var auth = GetAuth();
                if (!auth.HasStoredToken)
                {
                    return "Not signed in.";
                }

                var user = await new DriveClient(auth, http).GetUserAsync(progress.CancelToken);
                return $"Signed in as {user}.\nGranted scopes: {auth.GrantedScopes}";
            });
        }

        public void UploadProbeFile()
        {
            Run("Uploading a probe file to Google Drive…", async progress =>
            {
                var drive = new DriveClient(GetAuth(), http);
                var root = await drive.GetOrCreateFolderAsync(RootFolderName(), "root", progress.CancelToken);
                var probeFolder = await drive.GetOrCreateFolderAsync(ProbeFolderName, root.Id, progress.CancelToken);

                var now = DateTime.UtcNow;
                var name = $"phase0_{Environment.MachineName}_{now:yyyyMMdd-HHmmss}.txt";
                var content = Encoding.UTF8.GetBytes(
                    $"Written by {Environment.MachineName} at {now:yyyy-MM-dd HH:mm:ss} UTC by the Save Sync Phase 0 probe.");

                var file = await drive.UploadAsync(
                    probeFolder.Id,
                    name,
                    content,
                    "text/plain",
                    new Dictionary<string, string> { ["machine"] = Environment.MachineName, ["probe"] = "phase0" },
                    progress.CancelToken);

                return $"Uploaded {RootFolderName()}/{ProbeFolderName}/{file.Name}\n(file ID {file.Id}).";
            });
        }

        public void ListProbeFiles()
        {
            Run("Listing probe files in Google Drive…", async progress =>
            {
                var drive = new DriveClient(GetAuth(), http);
                var report = new StringBuilder();

                var roots = await drive.FindFoldersAsync(RootFolderName(), "root", progress.CancelToken);
                report.AppendLine($"'{RootFolderName()}' folders visible to this app in My Drive: {roots.Count}");
                if (roots.Count == 0)
                {
                    report.AppendLine("→ None. If another PC or sign-in uploaded a probe file, the app can't see it: drive.file visibility FAILED (or nothing was uploaded yet).");
                    return report.ToString();
                }

                if (roots.Count > 1)
                {
                    report.AppendLine("→ More than one: an earlier sign-in or PC probably couldn't see the existing folder and created another.");
                }

                var otherMachines = 0;
                foreach (var root in roots)
                {
                    var probeFolders = await drive.FindFoldersAsync(ProbeFolderName, root.Id, progress.CancelToken);
                    foreach (var folder in probeFolders)
                    {
                        var files = (await drive.ListChildrenAsync(folder.Id, progress.CancelToken))
                            .Where(f => !f.IsFolder)
                            .OrderBy(f => f.CreatedTime)
                            .ToList();

                        report.AppendLine();
                        report.AppendLine($"{root.Name}/{folder.Name} (folder ID {folder.Id}): {files.Count} file(s)");
                        foreach (var file in files)
                        {
                            string machine = null;
                            file.AppProperties?.TryGetValue("machine", out machine);
                            if (machine != null && !string.Equals(machine, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                            {
                                otherMachines++;
                            }

                            var text = Encoding.UTF8.GetString(await drive.DownloadAsync(file.Id, progress.CancelToken));
                            report.AppendLine($"• {file.Name}");
                            report.AppendLine($"    from {machine ?? "?"}, created {file.CreatedTime:yyyy-MM-dd HH:mm:ss} UTC");
                            report.AppendLine($"    content: {text}");
                        }
                    }
                }

                report.AppendLine();
                report.AppendLine($"Files from other PCs that this PC could list and download: {otherMachines}");
                return report.ToString();
            });
        }

        public void SignOut()
        {
            Run("Signing out of Google…", async progress =>
            {
                var result = await GetAuth().SignOutAsync(progress.CancelToken);
                return "Signed out. " + result;
            });
        }

        private string RootFolderName()
        {
            var name = getSettings().DriveRootFolderName;
            return string.IsNullOrWhiteSpace(name) ? "PlayniteSaveSync" : name.Trim();
        }

        /// <summary>Reuses one GoogleAuth (and its cached access token) for the plugin's lifetime.</summary>
        private GoogleAuth GetAuth()
        {
            if (auth == null)
            {
                var client = GoogleClientConfig.Load(GoogleClientConfig.DefaultPath);
                auth = new GoogleAuth(client.ClientId, client.ClientSecret, tokenPath, http);
            }

            return auth;
        }

        private void Run(string progressText, Func<GlobalProgressActionArgs, Task<string>> work)
        {
            PhaseLog.Write("Drive probe: " + progressText);
            string message = null;
            var result = api.Dialogs.ActivateGlobalProgress(
                (Func<GlobalProgressActionArgs, Task>)(async progress =>
                {
                    // Task.Run: run the work with no UI synchronization context, so its awaits
                    // can't deadlock however Playnite waits on this task.
                    message = await Task.Run(() => work(progress)).ConfigureAwait(false);
                }),
                new GlobalProgressOptions(progressText, true) { IsIndeterminate = true });

            if (result.Canceled)
            {
                PhaseLog.Write("Drive probe: cancelled.");
                return;
            }

            if (result.Error != null)
            {
                PhaseLog.Write("Drive probe ERROR: " + result.Error);
                api.Dialogs.ShowErrorMessage(Describe(result.Error), caption);
                return;
            }

            PhaseLog.Write("Drive probe result:\n" + message);
            api.Dialogs.ShowMessage(message, caption);
        }

        private static string Describe(Exception error)
        {
            while (error is AggregateException && error.InnerException != null)
            {
                error = error.InnerException;
            }

            return error is HttpRequestException
                ? "Couldn't reach Google: " + (error.InnerException?.Message ?? error.Message)
                : error.Message;
        }

        private static HttpClient CreateHttpClient()
        {
            // Playnite targets .NET Framework 4.6.2; make sure TLS 1.2 is on for Google's endpoints.
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            return new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
        }
    }
}
