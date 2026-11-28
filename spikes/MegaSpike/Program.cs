using CG.Web.MegaApiClient;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace MegaSpike
{
    /// <summary>
    /// Throwaway spike: can Syncer store saves in MEGA through MegaApiClient, on Playnite's runtime?
    /// <code>
    /// MegaSpike login    sign in once (email, password, two-factor code); saves only the session, DPAPI-encrypted
    /// MegaSpike nodes    times the full fetch of the account's file tree
    /// MegaSpike probe    the store operations Syncer needs, in a temporary PlayniteSaveSync-spike-… folder
    /// MegaSpike logout   ends the session on MEGA's side and checks the old session stops working
    /// </code>
    /// Everything is logged to %LOCALAPPDATA%\SyncerMegaSpike\spike.log. Request bodies, URLs' query strings,
    /// the password and the session are never logged.
    /// </summary>
    internal static class Program
    {
        private const string GameId = "steam-1245620";

        private static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SyncerMegaSpike");
        private static readonly string SessionFile = Path.Combine(DataDir, "mega-session.bin");
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SyncerMegaSpike");

        private static async Task<int> Main(string[] args)
        {
            Directory.CreateDirectory(DataDir);
            Log.Open(Path.Combine(DataDir, "spike.log"));
            Log.Line($"=== MegaSpike {string.Join(" ", args)} at {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            Log.Line($"CLR {Environment.Version}, SecurityProtocol {ServicePointManager.SecurityProtocol}, " +
                     $"Newtonsoft.Json {typeof(JsonConvert).Assembly.GetName().Version} ({Path.GetFileName(typeof(JsonConvert).Assembly.Location)}), " +
                     $"MegaApiClient {typeof(MegaApiClient).Assembly.GetName().Version}, app key {Options.DefaultApplicationKey}");
            try
            {
                switch (args.FirstOrDefault())
                {
                    case "login":
                        await LoginAsync();
                        break;
                    case "nodes":
                        await NodesAsync();
                        break;
                    case "probe":
                        await ProbeAsync();
                        break;
                    case "speed":
                        await SpeedAsync();
                        break;
                    case "logout":
                        await LogoutAsync();
                        break;
                    default:
                        Console.WriteLine("Usage: MegaSpike login | nodes | probe | speed | logout");
                        return 2;
                }

                Log.Line($"Done. {LoggingWebClient.Requests} request(s) in total, {Retries} retry(ies).");
                return 0;
            }
            catch (Exception e)
            {
                Log.Line("FAILED: " + Describe(e));
                Log.Line(e.ToString());
                return 1;
            }
        }

        // ---- login / logout -----------------------------------------------------------------------------------

        private static async Task LoginAsync()
        {
            if (Console.IsInputRedirected)
            {
                throw new InvalidOperationException("Run 'login' in a terminal: it reads the password without echoing it.");
            }

            Console.Write("MEGA email: ");
            var email = Console.ReadLine()?.Trim();
            var password = ReadSecret("MEGA password (not shown, not stored): ");
            var client = NewClient("A");

            // Two steps, so the two-factor retry doesn't repeat the password derivation.
            var watch = Stopwatch.StartNew();
            var auth = await client.GenerateAuthInfosAsync(email, password);
            password = null;
            Log.Line($"A: pre-login and password derivation took {watch.ElapsedMilliseconds} ms.");

            MegaApiClient.LogonSessionToken token;
            watch.Restart();
            try
            {
                token = await client.LoginAsync(auth);
            }
            catch (ApiException e) when (e.ApiResultCode == ApiResultCode.TwoFactorAuthenticationError)
            {
                Log.Line($"A: MEGA asked for a two-factor code ({Describe(e)}) after {watch.ElapsedMilliseconds} ms.");
                Console.Write("Two-factor code: ");
                var code = Console.ReadLine()?.Trim();
                watch.Restart();
                token = await client.LoginAsync(new MegaApiClient.AuthInfos(auth.Email, auth.Hash, auth.PasswordAesKey, code));
            }

            Log.Line($"A: signed in in {watch.ElapsedMilliseconds} ms.");
            SaveSession(token);
            Log.Line($"Saved the session (not the password), encrypted for this Windows account, to {SessionFile}.");

            var info = await client.GetAccountInformationAsync();
            Log.Line($"Storage: {Size(info.UsedQuota)} used of {Size(info.TotalQuota)}.");
        }

        private static async Task LogoutAsync()
        {
            var token = LoadSession();
            var client = NewClient("A");
            await client.LoginAsync(token);
            await Timed("A: sign out (ends the session on MEGA's side)", async () =>
            {
                await client.LogoutAsync();
                return 0;
            });
            File.Delete(SessionFile);
            Log.Line("Deleted the saved session file.");

            // What Syncer would see on another PC (or after the user ends the session from MEGA's website).
            var stale = NewClient("D");
            try
            {
                await stale.LoginAsync(token);
                var info = await stale.GetAccountInformationAsync();
                Log.Line($"UNEXPECTED: the old session still works after signing out ({Size(info.UsedQuota)} used).");
            }
            catch (Exception e)
            {
                Log.Line("As expected, the old session no longer works: " + Describe(e));
            }
        }

        // ---- nodes ----------------------------------------------------------------------------------------------

        private static async Task NodesAsync()
        {
            var client = await ResumeAsync("A");
            List<INode> all = null;
            for (var i = 1; i <= 3; i++)
            {
                all = await Timed($"A: full fetch {i}", () => FetchAsync(client));
            }

            DescribeTree(all);
            var root = all.Single(n => n.Type == NodeType.Root);
            var children = await Timed("A: GetNodes(Cloud Drive root) (does it fetch everything again?)", async () => (await client.GetNodesAsync(root)).ToList());
            Log.Line($"  {children.Count} item(s) directly under the Cloud Drive root.");
        }

        // ---- speed ----------------------------------------------------------------------------------------------

        /// <summary>Is MEGA's transfer speed per connection, or per account? And does sending a file in one request help?</summary>
        private static async Task SpeedAsync()
        {
            const int size = 5 * 1024 * 1024;
            var a = await ResumeAsync("A");
            var b = await ResumeAsync("B");
            var single = await ResumeAsync("C", chunksPackSize: 8 * 1024 * 1024); // the whole 5 MB in one request

            var root = (await FetchAsync(a)).Single(n => n.Type == NodeType.Root);
            var top = await a.CreateFolderAsync($"PlayniteSaveSync-speed-{DateTime.UtcNow:yyyyMMdd-HHmmss}", root);
            try
            {
                var content = new byte[size];
                new Random(42).NextBytes(content);

                Log.Section("Upload 5 MB, 1 MB per request (library default), twice");
                await Measured("A: upload 5 MB #1", () => UploadAsync(a, top, "default-1.bin", content), size);
                await Measured("A: upload 5 MB #2", () => UploadAsync(a, top, "default-2.bin", content), size);

                Log.Section("Upload 5 MB in one request");
                await Measured("C: upload 5 MB", () => UploadAsync(single, top, "single.bin", content), size);

                Log.Section("Two 5 MB uploads at the same time, on two connections");
                await Measured("A+B: two uploads", () => Task.WhenAll(UploadAsync(a, top, "parallel-a.bin", content), UploadAsync(b, top, "parallel-b.bin", content)), 2 * size);

                var tree = await FetchAsync(b);
                var files = Children(tree, top).Where(n => n.Type == NodeType.File).OrderBy(n => n.Name, StringComparer.Ordinal).ToList();

                Log.Section("Download 5 MB");
                await Measured("B: download default-1.bin", () => DownloadAsync(b, files.Single(n => n.Name == "default-1.bin")), size);

                Log.Section("Two 5 MB downloads at the same time, on two connections");
                var aTree = await FetchAsync(a);
                await Measured("A+B: two downloads", () => Task.WhenAll(
                    DownloadAsync(a, aTree.Single(n => n.Id == files.Single(f => f.Name == "parallel-a.bin").Id)),
                    DownloadAsync(b, files.Single(n => n.Name == "parallel-b.bin"))), 2 * size);
            }
            finally
            {
                Log.Section("Cleanup");
                await Timed("A: move the speed-test folder to the rubbish bin", async () =>
                {
                    await a.DeleteAsync(top, moveToTrash: true);
                    return 0;
                });
            }
        }

        private static async Task Measured<T>(string what, Func<Task<T>> operation, long bytes)
        {
            var watch = Stopwatch.StartNew();
            await Timed(what, operation);
            Log.Line($"  {Speed(bytes, watch.Elapsed)}");
        }

        // ---- probe ----------------------------------------------------------------------------------------------

        private static async Task ProbeAsync()
        {
            var a = await ResumeAsync("A"); // this PC
            var b = await ResumeAsync("B"); // stands in for another PC: its own client, always a fresh fetch

            var info = await a.GetAccountInformationAsync();
            Log.Line($"Storage: {Size(info.UsedQuota)} used of {Size(info.TotalQuota)}.");

            Log.Section("1. Fetching the account's file tree");
            var all = await Timed("A: full fetch", () => FetchAsync(a));
            DescribeTree(all);
            var root = all.Single(n => n.Type == NodeType.Root);

            Log.Section("2. Folder layout");
            var top = await Timed("A: create the test folder", () => a.CreateFolderAsync($"PlayniteSaveSync-spike-{DateTime.UtcNow:yyyyMMdd-HHmmss}", root));
            Log.Line($"  {top.Name} (handle {top.Id})");
            try
            {
                var game = await Timed($"A: create {GameId}", () => a.CreateFolderAsync(GameId, top));
                var snapshots = await Timed("A: create snapshots", () => a.CreateFolderAsync("snapshots", game));
                var sessions = await Timed("A: create sessions", () => a.CreateFolderAsync("sessions", game));
                const string unicodeName = "custom-冥契のルペルカリア";
                await Timed("A: create a folder with a Unicode name", () => a.CreateFolderAsync(unicodeName, top));

                var seen = await Timed("B: full fetch right after", () => FetchAsync(b));
                Log.Line($"  B sees {Children(seen, top).Count()} folder(s) in the test folder: {string.Join(", ", Children(seen, top).Select(n => n.Name).OrderBy(n => n, StringComparer.Ordinal))}");
                Log.Line($"  Unicode name round trip: {(Children(seen, top, unicodeName).Any() ? "OK" : "MISSING")}");

                await StateAsync(a, b, game);
                await SnapshotsAsync(a, b, snapshots);
                await SessionsAsync(a, b, sessions);
                await SimulatedSyncsAsync(a, b, top);
            }
            finally
            {
                Log.Section("7. Cleanup");
                await Timed("A: move the test folder to the rubbish bin", async () =>
                {
                    await a.DeleteAsync(top, moveToTrash: true);
                    return 0;
                });
            }
        }

        /// <summary>state.json: first write, visibility to another PC, and replacing it (MEGA can't overwrite a file).</summary>
        private static async Task StateAsync(MegaApiClient a, MegaApiClient b, INode game)
        {
            Log.Section("3. state.json: write, then replace (upload the new one, delete the old one)");
            var current = await Timed("A: upload state.json r1", () => UploadAsync(a, game, "state.json", StateJson(1, "PC-A")));
            Log.Line($"  handle {current.Id}, created {Stamp(current.CreationDate)}, modified {Stamp(current.ModificationDate)}, fingerprint {(current.Fingerprint == null ? "none" : "yes")}");

            var seen = await Timed("B: full fetch right after", () => FetchAsync(b));
            Log.Line($"  B sees {Children(seen, game, "state.json").Count()} state.json (expected 1).");

            for (var revision = 2; revision <= 6; revision++)
            {
                var next = await Timed($"A: upload state.json r{revision}", () => UploadAsync(a, game, "state.json", StateJson(revision, "PC-A")));

                // The moment between the upload and the delete: another PC sees two state.json files.
                var both = Children(await FetchAsync(b), game, "state.json").ToList();
                var details = new List<string>();
                foreach (var node in both)
                {
                    details.Add($"r{ReadRevision(await DownloadAsync(b, node))} created {Stamp(node.CreationDate)}");
                }

                var newest = both.OrderByDescending(n => n.CreationDate).ThenByDescending(n => n.Id, StringComparer.Ordinal).First();
                var tie = both.Select(n => n.CreationDate).Distinct().Count() < both.Count;
                Log.Line($"  between upload and delete, B sees {both.Count}: {string.Join("; ", details)}. " +
                         $"Newest by creation time is r{ReadRevision(await DownloadAsync(b, newest))}{(tie ? " (TIED creation times)" : string.Empty)}.");

                await Timed($"A: delete state.json r{revision - 1} permanently", async () =>
                {
                    await a.DeleteAsync(current, moveToTrash: false);
                    return 0;
                });
                current = next;

                var after = Children(await FetchAsync(b), game, "state.json").ToList();
                var revisions = new List<long>();
                foreach (var node in after)
                {
                    revisions.Add(ReadRevision(await DownloadAsync(b, node)));
                }

                Log.Line($"  after the delete, B sees {after.Count} state.json: r{string.Join(", r", revisions)} (expected r{revision} only).");
            }
        }

        /// <summary>Snapshot upload and download speed, lookup by handle (SnapshotRef), listing and deleting.</summary>
        private static async Task SnapshotsAsync(MegaApiClient a, MegaApiClient b, INode snapshots)
        {
            Log.Section("4. Snapshots");
            var random = new Random(1245620);
            INode first = null;
            foreach (var megabytes in new[] { 1, 25 })
            {
                var content = new byte[megabytes * 1024 * 1024];
                random.NextBytes(content);
                var name = $"r{megabytes:000000}_{DateTime.UtcNow:yyyyMMdd-HHmmss}Z_PC-A.zip";

                var watch = Stopwatch.StartNew();
                var node = await Timed($"A: upload {megabytes} MB", () => UploadAsync(a, snapshots, name, content));
                Log.Line($"  {Speed(content.Length, watch.Elapsed)}");
                first = first ?? node;

                // Another PC knows the handle from state.json (SnapshotRef) but still needs the tree for the file's key.
                var tree = await Timed("B: full fetch", () => FetchAsync(b));
                var byHandle = tree.SingleOrDefault(n => n.Id == node.Id);
                watch.Restart();
                var downloaded = await Timed($"B: download {megabytes} MB by handle", () => DownloadAsync(b, byHandle));
                Log.Line($"  {Speed(downloaded.Length, watch.Elapsed)}, content {(Sha256(downloaded) == Sha256(content) ? "matches" : "DIFFERS")}");
            }

            var listed = Children(await FetchAsync(b), snapshots).ToList();
            Log.Line($"  B lists {listed.Count} snapshot(s): {string.Join(", ", listed.Select(n => $"{n.Name} ({Size(n.Size)})"))}");

            await Timed("A: delete the 1 MB snapshot permanently", async () =>
            {
                await a.DeleteAsync(first, moveToTrash: false);
                return 0;
            });
            Log.Line($"  B now lists {Children(await FetchAsync(b), snapshots).Count()} snapshot(s) (expected 1).");
        }

        /// <summary>"Playing now" markers: write, read from another PC, delete.</summary>
        private static async Task SessionsAsync(MegaApiClient a, MegaApiClient b, INode sessions)
        {
            Log.Section("5. Session markers");
            var marker = await Timed("A: upload sessions/PC-A.json", () => UploadAsync(a, sessions, "PC-A.json",
                Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new { Machine = "PC-A", StartedUtc = DateTime.UtcNow, GameName = "Spike" }))));
            var listed = Children(await FetchAsync(b), sessions).ToList();
            Log.Line($"  B sees {listed.Count} marker(s): {string.Join(", ", listed.Select(n => n.Name))}");
            await Timed("A: delete the marker permanently", async () =>
            {
                await a.DeleteAsync(marker, moveToTrash: false);
                return 0;
            });
            Log.Line($"  B now sees {Children(await FetchAsync(b), sessions).Count()} marker(s) (expected 0).");
        }

        /// <summary>
        /// The store calls a launch sync and a quit sync make, as Syncer's engine does them, with two PCs taking turns.
        /// Every read of state.json or the markers needs a full fetch first: MEGA has no "list one folder" call.
        /// </summary>
        private static async Task SimulatedSyncsAsync(MegaApiClient a, MegaApiClient b, INode top)
        {
            Log.Section("6. Simulated syncs: launch, then quit, two PCs taking turns");
            var content = new byte[300 * 1024];
            new Random(7).NextBytes(content);
            for (var round = 1; round <= 4; round++)
            {
                var pc = round % 2 == 1 ? "B" : "A";
                var client = pc == "A" ? a : b;

                var launch = Stopwatch.StartNew();
                var before = LoggingWebClient.Requests;
                var revision = (await ReadStateAsync(client, top)).Revision;
                var tree = await FetchAsync(client);
                var game = Children(tree, top, GameId).Single();
                foreach (var marker in Children(tree, Children(tree, game, "sessions").Single()))
                {
                    await DownloadAsync(client, marker);
                }

                Log.Line($"  round {round}, {pc}: launch sync (state.json r{revision} + markers) {launch.ElapsedMilliseconds} ms, {LoggingWebClient.Requests - before} request(s)");

                var quit = Stopwatch.StartNew();
                before = LoggingWebClient.Requests;
                var decided = await ReadStateAsync(client, top); // decide
                var snapshot = await UploadAsync(client, Children(tree, game, "snapshots").Single(), $"r{decided.Revision + 1:000000}_{DateTime.UtcNow:yyyyMMdd-HHmmss}Z_{pc}.zip", content);
                var recheck = await ReadStateAsync(client, top); // re-check before committing
                if (recheck.Revision != decided.Revision)
                {
                    Log.Line("  UNEXPECTED: the revision moved during the quit sync.");
                }

                await UploadAsync(client, game, "state.json", StateJson(decided.Revision + 1, pc, snapshot.Id));
                var commit = quit.ElapsedMilliseconds;
                await client.DeleteAsync(recheck.Node, moveToTrash: false);
                Log.Line($"  round {round}, {pc}: quit sync {commit} ms to the new state.json, {quit.ElapsedMilliseconds} ms with the old one deleted, {LoggingWebClient.Requests - before} request(s)");
            }
        }

        private static async Task<StateRead> ReadStateAsync(MegaApiClient client, INode top)
        {
            var tree = await FetchAsync(client);
            var game = Children(tree, top, GameId).Single();
            var newest = Children(tree, game, "state.json").OrderByDescending(n => n.CreationDate).ThenByDescending(n => n.Id, StringComparer.Ordinal).First();
            return new StateRead { Revision = ReadRevision(await DownloadAsync(client, newest)), Node = newest };
        }

        private sealed class StateRead
        {
            public long Revision;
            public INode Node;
        }

        // ---- MEGA helpers ---------------------------------------------------------------------------------------

        private static MegaApiClient NewClient(string tag, int chunksPackSize = Options.DefaultChunksPackSize)
        {
            // Bounded retries: the library's default is 17 attempts with growing delays, about 3 minutes in total.
            var options = new Options(computeApiRequestRetryWaitDelay: RetryDelay, chunksPackSize: chunksPackSize);
            var client = new MegaApiClient(options, new LoggingWebClient(tag));
            client.ApiRequestFailed += (sender, e) =>
            {
                Interlocked.Increment(ref retries);
                Log.Line($"    {tag}: API request failed, attempt {e.AttemptNum}: {e.ApiResult} ({(int)e.ApiResult}), retrying in {e.RetryDelay.TotalMilliseconds:0} ms" +
                         (e.Exception != null ? $" ({e.Exception.GetType().Name}: {e.Exception.Message})" : string.Empty));
            };
            return client;
        }

        private static int retries;

        private static int Retries => retries;

        private static bool RetryDelay(int attempt, out TimeSpan delay)
        {
            delay = TimeSpan.FromMilliseconds(Math.Min(4000, 250 * Math.Pow(2, attempt)));
            return attempt < 6;
        }

        private static async Task<MegaApiClient> ResumeAsync(string tag, int chunksPackSize = Options.DefaultChunksPackSize)
        {
            var token = LoadSession();
            var client = NewClient(tag, chunksPackSize);
            await Timed($"{tag}: resume the saved session", async () =>
            {
                await client.LoginAsync(token);
                return 0;
            });
            return client;
        }

        private static async Task<List<INode>> FetchAsync(MegaApiClient client) => (await client.GetNodesAsync()).ToList();

        private static IEnumerable<INode> Children(IEnumerable<INode> all, INode parent, string name = null)
        {
            return all.Where(n => n.ParentId == parent.Id && (name == null || n.Name == name));
        }

        private static Task<INode> UploadAsync(MegaApiClient client, INode parent, string name, byte[] content)
        {
            return client.UploadAsync(new MemoryStream(content, false), name, parent);
        }

        private static async Task<byte[]> DownloadAsync(MegaApiClient client, INode node)
        {
            using (var stream = await client.DownloadAsync(node))
            using (var buffer = new MemoryStream())
            {
                await stream.CopyToAsync(buffer);
                return buffer.ToArray();
            }
        }

        private static void DescribeTree(List<INode> all)
        {
            Log.Line($"  {all.Count} nodes: {all.Count(n => n.Type == NodeType.File)} files, {all.Count(n => n.Type == NodeType.Directory)} folders, " +
                     $"{all.Count(n => n.Type == NodeType.Root || n.Type == NodeType.Inbox || n.Type == NodeType.Trash)} special.");
        }

        private static byte[] StateJson(long revision, string machine, string snapshotRef = null)
        {
            return Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
            {
                SchemaVersion = 1,
                Revision = revision,
                SnapshotRef = snapshotRef,
                UploadedUtc = DateTime.UtcNow,
                Machine = machine,
            }));
        }

        private static long ReadRevision(byte[] json) => (long)JObject.Parse(Encoding.UTF8.GetString(json))["Revision"];

        // ---- session file ---------------------------------------------------------------------------------------

        private static void SaveSession(MegaApiClient.LogonSessionToken token)
        {
            var json = JsonConvert.SerializeObject(new { sid = token.SessionId, mk = Convert.ToBase64String(token.MasterKey) });
            File.WriteAllBytes(SessionFile, ProtectedData.Protect(Encoding.UTF8.GetBytes(json), Entropy, DataProtectionScope.CurrentUser));
        }

        private static MegaApiClient.LogonSessionToken LoadSession()
        {
            if (!File.Exists(SessionFile))
            {
                throw new InvalidOperationException("Not signed in: run 'MegaSpike login' first.");
            }

            var json = JObject.Parse(Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(SessionFile), Entropy, DataProtectionScope.CurrentUser)));
            return new MegaApiClient.LogonSessionToken((string)json["sid"], Convert.FromBase64String((string)json["mk"]));
        }

        // ---- small helpers --------------------------------------------------------------------------------------

        private static async Task<T> Timed<T>(string what, Func<Task<T>> operation)
        {
            var before = LoggingWebClient.Requests;
            var watch = Stopwatch.StartNew();
            var result = await operation();
            Log.Line($"  {what}: {watch.ElapsedMilliseconds} ms, {LoggingWebClient.Requests - before} request(s)");
            return result;
        }

        private static string ReadSecret(string prompt)
        {
            Console.Write(prompt);
            var text = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    Console.WriteLine();
                    return text.ToString();
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (text.Length > 0)
                    {
                        text.Length--;
                        Console.Write("\b \b");
                    }

                    continue;
                }

                if (!char.IsControl(key.KeyChar))
                {
                    text.Append(key.KeyChar);
                    Console.Write('*');
                }
            }
        }

        private static string Describe(Exception e)
        {
            while (e is AggregateException && e.InnerException != null)
            {
                e = e.InnerException;
            }

            return e is ApiException api ? $"ApiException {api.ApiResultCode} ({(int)api.ApiResultCode})" : $"{e.GetType().Name}: {e.Message}";
        }

        private static string Stamp(DateTime? time) => time?.ToString("yyyy-MM-dd HH:mm:ss.fff") ?? "none";

        private static string Size(long bytes) => bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB" : $"{bytes / 1024.0:0.0} KB";

        private static string Speed(long bytes, TimeSpan time) => $"{bytes / (double)(1 << 20) / Math.Max(time.TotalSeconds, 0.001):0.0} MB/s";

        private static string Sha256(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                return Convert.ToBase64String(sha.ComputeHash(data));
            }
        }
    }

    /// <summary>Logs one line per HTTP request: the API command names (never bodies), time and response size.</summary>
    internal sealed class LoggingWebClient : IWebClient
    {
        private static int requests;
        private readonly CG.Web.MegaApiClient.WebClient inner;
        private readonly string tag;

        public LoggingWebClient(string tag)
        {
            this.tag = tag;
            inner = new CG.Web.MegaApiClient.WebClient(30000, new ProductInfoHeaderValue("SyncerMegaSpike", "0.1"));
        }

        public static int Requests => requests;

        public int BufferSize
        {
            get => inner.BufferSize;
            set => inner.BufferSize = value;
        }

        public string PostRequestJson(Uri url, string jsonData) => Json(url, jsonData, () => inner.PostRequestJson(url, jsonData));

        public string PostRequestJson(Uri url, string jsonData, string hashcash) => Json(url, jsonData, () => inner.PostRequestJson(url, jsonData, hashcash));

        public string PostRequestRaw(Uri url, Stream dataStream)
        {
            var length = dataStream.CanSeek ? dataStream.Length - dataStream.Position : -1;
            return Run($"upload {(length >= 0 ? length / 1024 + " KB" : "?")} to {url.Host}", () => inner.PostRequestRaw(url, dataStream), r => $"{r?.Length ?? 0} chars");
        }

        public Stream PostRequestRawAsStream(Uri url, Stream dataStream) => Run($"raw post to {url.Host}", () => inner.PostRequestRawAsStream(url, dataStream), _ => "stream");

        public Stream GetRequestRaw(Uri url) => Run($"download from {url.Host}", () => inner.GetRequestRaw(url), _ => "headers received");

        private string Json(Uri url, string jsonData, Func<string> send)
        {
            string commands;
            try
            {
                commands = string.Join("+", JArray.Parse(jsonData).Select(c => (string)c["a"] ?? "?"));
            }
            catch (JsonException)
            {
                commands = "?";
            }

            return Run($"api {commands}", send, response =>
            {
                var trimmed = response?.Trim() ?? string.Empty;
                return trimmed.Length < 12 && trimmed.Contains("-") ? $"result {trimmed}" : $"{trimmed.Length / 1024.0:0.0} KB";
            });
        }

        private T Run<T>(string what, Func<T> send, Func<T, string> describe)
        {
            Interlocked.Increment(ref requests);
            var watch = Stopwatch.StartNew();
            try
            {
                var result = send();
                Log.Line($"    {tag} {what}: {watch.ElapsedMilliseconds} ms, {describe(result)}");
                return result;
            }
            catch (Exception e)
            {
                Log.Line($"    {tag} {what}: FAILED after {watch.ElapsedMilliseconds} ms: {e.GetType().Name}: {e.Message}");
                throw;
            }
        }
    }

    internal static class Log
    {
        private static readonly object Gate = new object();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static StreamWriter file;

        public static void Open(string path)
        {
            file = new StreamWriter(path, append: true, Encoding.UTF8) { AutoFlush = true };
        }

        public static void Section(string title) => Line(Environment.NewLine + "--- " + title);

        public static void Line(string text)
        {
            var line = $"[{Clock.ElapsedMilliseconds,7}] {text}";
            lock (Gate)
            {
                Console.WriteLine(line);
                file?.WriteLine(line);
            }
        }
    }
}
