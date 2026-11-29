using CG.Web.MegaApiClient;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Mega
{
    /// <summary>
    /// The MEGA sign-in on this PC and the calls the store makes with it.
    /// <para>
    /// Signing in takes the email and password once. MEGA answers with a session (an ID and the account's master
    /// key), which is stored encrypted for the Windows account; the password is never stored. Resuming the session
    /// makes no request, so an ended session only shows when a call fails with <see cref="ApiResultCode.BadSessionId"/>:
    /// the stored session is then deleted and <see cref="MegaSignInRequiredException"/> thrown.
    /// </para>
    /// </summary>
    public sealed class MegaAccount : IMegaNodes
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Syncer MEGA session");

        private readonly string sessionPath;
        private readonly ProductInfoHeaderValue userAgent;
        private readonly Action<string> trace;
        private readonly object gate = new object();
        private Task<IMegaApiClient> client;

        /// <param name="sessionPath">Where the encrypted session is kept.</param>
        /// <param name="version">Syncer's version, sent in the User-Agent.</param>
        /// <param name="trace">Gets one line per request (command names and times; never contents or secrets).</param>
        public MegaAccount(string sessionPath, string version, Action<string> trace = null)
        {
            this.sessionPath = sessionPath;
            userAgent = new ProductInfoHeaderValue("Syncer", version);
            this.trace = trace;
        }

        public bool HasStoredSession => File.Exists(sessionPath);

        /// <summary>The email address the stored session was signed in with; null if there's none or it can't be read.</summary>
        public string Email
        {
            get
            {
                try
                {
                    return LoadSession()?.Email;
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        /// <summary>
        /// Signs in and stores the session. Throws <see cref="MegaTwoFactorRequiredException"/> if the account needs a
        /// two-factor code and none was given, and <see cref="MegaSignInFailedException"/> with a message for the user
        /// if MEGA turns the sign-in down.
        /// </summary>
        public async Task SignInAsync(string email, string password, string twoFactorCode, CancellationToken cancel)
        {
            email = (email ?? string.Empty).Trim();
            twoFactorCode = string.IsNullOrWhiteSpace(twoFactorCode) ? null : twoFactorCode.Trim();
            if (email.Length == 0 || string.IsNullOrEmpty(password))
            {
                throw new MegaSignInFailedException("Enter your MEGA email and password.");
            }

            // The session this sign-in replaces: ended at MEGA once the new one works, so it doesn't stay open there.
            // (Resuming reads the stored session now, before it's overwritten, and makes no request.)
            Task<IMegaApiClient> previous;
            lock (gate)
            {
                previous = client ?? (HasStoredSession ? ResumeAsync() : null);
            }

            var api = NewClient();
            MegaApiClient.LogonSessionToken token;
            try
            {
                var auth = await api.GenerateAuthInfosAsync(email, password, twoFactorCode).ConfigureAwait(false);
                cancel.ThrowIfCancellationRequested();
                token = await api.LoginAsync(auth).ConfigureAwait(false);
            }
            catch (ApiException e) when (e.ApiResultCode == ApiResultCode.TwoFactorAuthenticationError)
            {
                if (twoFactorCode == null)
                {
                    throw new MegaTwoFactorRequiredException(e);
                }

                throw new MegaSignInFailedException("That two-factor code isn't right. Enter the current code from your authenticator app.", e);
            }
            catch (ApiException e) when (e.ApiResultCode == ApiResultCode.ResourceNotExists || e.ApiResultCode == ApiResultCode.BadArguments)
            {
                throw new MegaSignInFailedException("The email or password isn't right.", e);
            }
            catch (ApiException e) when (e.ApiResultCode == ApiResultCode.TooManyRequests)
            {
                throw new MegaSignInFailedException("MEGA has seen too many sign-in attempts. Wait a while, then try again.", e);
            }

            cancel.ThrowIfCancellationRequested();
            SaveSession(new StoredSession(email, token.SessionId, token.MasterKey));
            lock (gate)
            {
                client = Task.FromResult<IMegaApiClient>(api);
            }

            if (previous != null)
            {
                _ = EndQuietlyAsync(previous);
            }
        }

        /// <summary>Ends a session that's no longer stored, at MEGA. Best effort: it's only tidying up.</summary>
        private async Task EndQuietlyAsync(Task<IMegaApiClient> session)
        {
            try
            {
                var api = await session.ConfigureAwait(false);
                await api.LogoutAsync().ConfigureAwait(false);
                trace?.Invoke("MEGA: ended the previous session at MEGA");
            }
            catch (Exception e)
            {
                // Already ended (BadSessionId), unreadable, or MEGA unreachable: nothing more to do.
                trace?.Invoke("MEGA: didn't end the previous session at MEGA: " + e.Message);
            }
        }

        /// <summary>The account's storage use; also checks that the session still works.</summary>
        public Task<MegaQuota> GetQuotaAsync(CancellationToken cancel)
        {
            return CallAsync(async api =>
            {
                var info = await api.GetAccountInformationAsync().ConfigureAwait(false);
                return new MegaQuota(info.UsedQuota, info.TotalQuota);
            });
        }

        /// <summary>
        /// Ends the session at MEGA and deletes it from this PC. The local part always happens; returns a problem
        /// for the user if MEGA couldn't be told, or null.
        /// </summary>
        public async Task<string> SignOutAsync(CancellationToken cancel)
        {
            Task<IMegaApiClient> current;
            lock (gate)
            {
                current = client ?? (HasStoredSession ? ResumeAsync() : null);
                client = null;
            }

            try
            {
                if (current != null)
                {
                    var api = await current.ConfigureAwait(false);
                    await api.LogoutAsync().ConfigureAwait(false);
                    trace?.Invoke("MEGA: session ended at MEGA");
                }

                return null;
            }
            catch (ApiException e) when (e.ApiResultCode == ApiResultCode.BadSessionId)
            {
                return null;
            }
            catch (Exception e)
            {
                trace?.Invoke("MEGA: couldn't end the session at MEGA: " + e.Message);
                return "MEGA couldn't be reached to end Syncer's session there, so it stays open on MEGA's side until it expires. " +
                       "You can close it in your MEGA account's security settings. (" + e.Message + ")";
            }
            finally
            {
                DeleteSession();
            }
        }

        // ---- IMegaNodes --------------------------------------------------------------------------------------------

        public Task<IReadOnlyList<MegaNode>> GetAllAsync(CancellationToken cancel)
        {
            return CallAsync<IReadOnlyList<MegaNode>>(async api => (await api.GetNodesAsync().ConfigureAwait(false)).Select(ToNode).ToList());
        }

        public Task<MegaNode> CreateFolderAsync(MegaNode parent, string name, CancellationToken cancel)
        {
            return CallAsync(async api => ToNode(await api.CreateFolderAsync(name, Native(parent)).ConfigureAwait(false)));
        }

        public Task<MegaNode> UploadAsync(MegaNode parent, string name, Stream content, CancellationToken cancel)
        {
            return CallAsync(async api => ToNode(await api.UploadAsync(content, name, Native(parent), null, null, cancel).ConfigureAwait(false)));
        }

        public Task DownloadAsync(MegaNode file, Stream destination, CancellationToken cancel)
        {
            return CallAsync(async api =>
            {
                using (var source = await api.DownloadAsync(Native(file), null, cancel).ConfigureAwait(false))
                {
                    await source.CopyToAsync(destination, 81920, cancel).ConfigureAwait(false);
                }

                return 0;
            });
        }

        public Task DeleteAsync(MegaNode node, CancellationToken cancel)
        {
            return CallAsync(async api =>
            {
                await api.DeleteAsync(Native(node), false).ConfigureAwait(false);
                return 0;
            });
        }

        // ---- Internals ---------------------------------------------------------------------------------------------

        private async Task<T> CallAsync<T>(Func<IMegaApiClient, Task<T>> call)
        {
            Task<IMegaApiClient> current;
            lock (gate)
            {
                if (client == null || client.IsFaulted || client.IsCanceled)
                {
                    client = ResumeAsync();
                }

                current = client;
            }

            var api = await current.ConfigureAwait(false);
            try
            {
                return await call(api).ConfigureAwait(false);
            }
            catch (ApiException e) when (e.ApiResultCode == ApiResultCode.BadSessionId)
            {
                lock (gate)
                {
                    // Only if nobody signed in again meanwhile.
                    if (client == current)
                    {
                        client = null;
                        DeleteSession();
                    }
                }

                trace?.Invoke("MEGA: the session has ended");
                throw new MegaSignInRequiredException("MEGA ended Syncer's session. Sign in to MEGA again.", e);
            }
            catch (ApiException e) when (e.ApiResultCode == ApiResultCode.ResourceNotExists)
            {
                throw new MegaNotFoundException("MEGA says the file or folder doesn't exist.", e);
            }
        }

        private async Task<IMegaApiClient> ResumeAsync()
        {
            var stored = LoadSession() ?? throw new MegaSignInRequiredException("Syncer isn't signed in to MEGA.");
            var api = NewClient();
            await api.LoginAsync(new MegaApiClient.LogonSessionToken(stored.SessionId, stored.MasterKey)).ConfigureAwait(false);
            return api;
        }

        private IMegaApiClient NewClient()
        {
            return new MegaApiClient(new Options(computeApiRequestRetryWaitDelay: RetryDelay), new MegaWebClient(userAgent, trace));
        }

        /// <summary>
        /// When MEGA asks to try again: wait 0.25, 0.5, 1, 2 and 3 s, then give up, about 7 s in all. The library's
        /// default keeps trying for over 3 minutes, far too long for a launch that's waiting.
        /// </summary>
        private static bool RetryDelay(int attempt, out TimeSpan delay)
        {
            delay = TimeSpan.FromMilliseconds(Math.Min(3000, 250 * Math.Pow(2, Math.Max(0, attempt - 1))));
            return attempt <= 5;
        }

        private static MegaNode ToNode(INode node)
        {
            MegaNodeKind kind;
            switch (node.Type)
            {
                case NodeType.File:
                    kind = MegaNodeKind.File;
                    break;
                case NodeType.Directory:
                    kind = MegaNodeKind.Folder;
                    break;
                case NodeType.Root:
                    kind = MegaNodeKind.CloudDrive;
                    break;
                default:
                    kind = MegaNodeKind.Other;
                    break;
            }

            return new MegaNode(node.Id, node.ParentId, node.Name ?? string.Empty, kind, node.Size, node.CreationDate?.ToUniversalTime(), node);
        }

        private static INode Native(MegaNode node)
        {
            return node.Native as INode ?? throw new ArgumentException($"{node} didn't come from MEGA.", nameof(node));
        }

        private StoredSession LoadSession()
        {
            if (!File.Exists(sessionPath))
            {
                return null;
            }

            var json = JObject.Parse(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(sessionPath), Entropy, DataProtectionScope.CurrentUser)));
            return new StoredSession((string)json["email"], (string)json["sid"], Convert.FromBase64String((string)json["mk"]));
        }

        private void SaveSession(StoredSession session)
        {
            var json = new JObject
            {
                ["email"] = session.Email,
                ["sid"] = session.SessionId,
                ["mk"] = Convert.ToBase64String(session.MasterKey),
            };
            var bytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(json.ToString()), Entropy, DataProtectionScope.CurrentUser);

            Directory.CreateDirectory(Path.GetDirectoryName(sessionPath));
            var temp = sessionPath + ".tmp";
            File.WriteAllBytes(temp, bytes);
            if (File.Exists(sessionPath))
            {
                File.Replace(temp, sessionPath, null);
            }
            else
            {
                File.Move(temp, sessionPath);
            }
        }

        private void DeleteSession()
        {
            try
            {
                File.Delete(sessionPath);
            }
            catch (IOException)
            {
                // Best effort; it's encrypted for this Windows account either way.
            }
        }

        private sealed class StoredSession
        {
            public StoredSession(string email, string sessionId, byte[] masterKey)
            {
                Email = email;
                SessionId = sessionId;
                MasterKey = masterKey;
            }

            public string Email { get; }

            public string SessionId { get; }

            public byte[] MasterKey { get; }
        }
    }

    public sealed class MegaQuota
    {
        public MegaQuota(long usedBytes, long totalBytes)
        {
            UsedBytes = usedBytes;
            TotalBytes = totalBytes;
        }

        public long UsedBytes { get; }

        public long TotalBytes { get; }
    }

    /// <summary>The account has two-factor sign-in turned on, and no code was given.</summary>
    public class MegaTwoFactorRequiredException : Exception
    {
        public MegaTwoFactorRequiredException(Exception inner = null)
            : base("This MEGA account uses two-factor sign-in. Enter the code from your authenticator app.", inner) { }
    }

    /// <summary>MEGA turned the sign-in down; the message says why, for the user.</summary>
    public class MegaSignInFailedException : Exception
    {
        public MegaSignInFailedException(string message, Exception inner = null) : base(message, inner) { }
    }
}
