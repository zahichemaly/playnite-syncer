using SaveSync.Core.Cloud;
using SaveSync.Core.IO;
using SaveSync.Core.Model;
using SaveSync.Core.Snapshots;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SaveSync.Core.Sync
{
    /// <summary>
    /// Runs the sync around a game session: <see cref="BeforeLaunchAsync"/> when the game is about to start and
    /// <see cref="AfterExitAsync"/> when it has exited. Decisions come from <see cref="SyncDecisions"/>; questions go
    /// to <see cref="ISyncPrompts"/>. Local saves are backed up before anything overwrites them.
    /// </summary>
    public sealed class SyncEngine
    {
        private const int MaxCommitAttempts = 3;

        private static readonly Regex RevisionPattern = new Regex(@"^r(\d+)_", RegexOptions.CultureInvariant);
        private static readonly Regex UnsafeMachineChars = new Regex(@"[^A-Za-z0-9-]", RegexOptions.CultureInvariant);

        private readonly ICloudStore cloud;
        private readonly LocalStateStore localStates;
        private readonly BackupStore backups;
        private readonly SyncOptions options;

        public SyncEngine(ICloudStore cloud, LocalStateStore localStates, BackupStore backups, SyncOptions options = null)
        {
            this.cloud = cloud;
            this.localStates = localStates;
            this.backups = backups;
            this.options = options ?? new SyncOptions();
        }

        public async Task<LaunchResult> BeforeLaunchAsync(SyncTarget target, ISyncPrompts prompts, CancellationToken cancel)
        {
            var timer = new StepTimer();
            try
            {
                return await BeforeLaunchCoreAsync(target, prompts, timer, cancel).ConfigureAwait(false);
            }
            finally
            {
                Log($"{target.SyncId}: launch sync steps: {timer}");
            }
        }

        private async Task<LaunchResult> BeforeLaunchCoreAsync(SyncTarget target, ISyncPrompts prompts, StepTimer timer, CancellationToken cancel)
        {
            var local = localStates.Load(target.SyncId);
            var manifest = SaveScanner.Scan(target.Roots, options.Limits, cancel);
            timer.Done($"scan ({manifest.Files.Count} files)");

            CloudState remote;
            IReadOnlyList<SessionInfo> sessions;
            try
            {
                // Independent reads, so both requests go out at once.
                var remoteRead = Cloud(() => cloud.GetStateAsync(target.SyncId, cancel));
                var sessionsRead = Cloud(() => cloud.ListSessionsAsync(target.SyncId, cancel));
                await Task.WhenAll(remoteRead, sessionsRead).ConfigureAwait(false);
                remote = remoteRead.Result;
                sessions = sessionsRead.Result;
                timer.Done("cloud state and other PCs' markers");
            }
            catch (CloudUnavailableException e)
            {
                timer.Done("cloud failed");
                var offline = await PlayOfflineOrCancelAsync(target, prompts, local, e).ConfigureAwait(false);
                timer.Done("offline dialog");
                return offline;
            }

            var now = options.UtcNow();
            var otherPcs = sessions
                .Where(s => !string.Equals(s.Machine, options.MachineName, StringComparison.OrdinalIgnoreCase)
                            && now - s.StartedUtc < options.SessionStaleAfter)
                .ToList();
            if (otherPcs.Count > 0)
            {
                var playAnyway = await prompts.ConfirmPlayWhileActiveElsewhereAsync(target, otherPcs).ConfigureAwait(false);
                timer.Done("other-PC dialog");
                if (!playAnyway)
                {
                    return new LaunchResult { Outcome = LaunchOutcome.Cancelled, Remote = remote };
                }
            }

            var result = new LaunchResult { Remote = remote };
            var verdict = SyncDecisions.BeforeLaunch(manifest, local, remote);
            try
            {
                switch (verdict.Decision)
                {
                    case LaunchDecision.NoCloudCopy:
                        local.PendingUpload = !manifest.IsEmpty;
                        result.Outcome = LaunchOutcome.NoCloudCopy;
                        break;

                    case LaunchDecision.UpToDate:
                        SetBase(local, remote);
                        result.Outcome = LaunchOutcome.UpToDate;
                        break;

                    case LaunchDecision.LocalNewer:
                        local.PendingUpload = true;
                        result.Outcome = LaunchOutcome.LocalNewer;
                        break;

                    case LaunchDecision.Download:
                        result.BackupPath = await DownloadAsync(target, remote, local, timer, cancel).ConfigureAwait(false);
                        result.Outcome = LaunchOutcome.Downloaded;
                        break;

                    case LaunchDecision.Conflict:
                        var choice = await prompts.ResolveLaunchConflictAsync(new SyncConflict
                        {
                            Target = target,
                            Reason = verdict.Reason ?? ConflictReason.BothChanged,
                            Local = manifest,
                            Remote = remote,
                            Base = local,
                        }).ConfigureAwait(false);
                        timer.Done("conflict dialog");

                        if (choice == LaunchConflictChoice.CancelLaunch)
                        {
                            return new LaunchResult { Outcome = LaunchOutcome.Cancelled, Remote = remote };
                        }

                        if (choice == LaunchConflictChoice.UseCloud)
                        {
                            result.BackupPath = await DownloadAsync(target, remote, local, timer, cancel).ConfigureAwait(false);
                            result.Outcome = LaunchOutcome.Downloaded;
                        }
                        else
                        {
                            // Accept the cloud's revision as the base without taking its content: on exit the local
                            // saves differ from the base while the cloud doesn't, so they get uploaded over it.
                            local.BaseRevision = remote.Revision;
                            local.BaseHash = remote.ContentHash;
                            local.PendingUpload = true;
                            result.Outcome = LaunchOutcome.KeptLocal;
                        }

                        break;
                }
            }
            catch (CloudUnavailableException e)
            {
                // Only reachable while downloading, which leaves the local saves untouched until the download is complete.
                timer.Done("download failed");
                var offline = await PlayOfflineOrCancelAsync(target, prompts, local, e).ConfigureAwait(false);
                timer.Done("offline dialog");
                return offline;
            }

            BeginSession(target, local);
            timer.Done("start writing this PC's marker");
            return result;
        }

        public async Task<ExitResult> AfterExitAsync(SyncTarget target, ISyncPrompts prompts, CancellationToken cancel)
        {
            var timer = new StepTimer();
            try
            {
                return await AfterExitCoreAsync(target, prompts, timer, cancel).ConfigureAwait(false);
            }
            finally
            {
                Log($"{target.SyncId}: quit sync steps: {timer}");
            }
        }

        private async Task<ExitResult> AfterExitCoreAsync(SyncTarget target, ISyncPrompts prompts, StepTimer timer, CancellationToken cancel)
        {
            // The launch's marker write must land before this sync removes the marker, and the previous quit's
            // clean-up should be done before this one starts its own. Usually long finished.
            if (!await options.BackgroundWrites.WaitAsync(target.SyncId).ConfigureAwait(false))
            {
                Log($"{target.SyncId}: earlier background writes were still running; going on without them.");
            }

            timer.Done("wait for background writes");
            var local = localStates.Load(target.SyncId);
            var manifest = SaveScanner.Scan(target.Roots, options.Limits, cancel);
            timer.Done($"scan ({manifest.Files.Count} files)");

            try
            {
                for (var attempt = 1; ; attempt++)
                {
                    var remote = await Cloud(() => cloud.GetStateAsync(target.SyncId, cancel)).ConfigureAwait(false);
                    timer.Done("cloud state");
                    var verdict = SyncDecisions.AfterExit(manifest, local, remote);

                    if (verdict.Decision == ExitDecision.NoChanges)
                    {
                        if (remote != null && manifest.ContentHash == remote.ContentHash)
                        {
                            SetBase(local, remote);
                        }

                        local.PendingUpload = false;
                        EndSession(target, local);
                        timer.Done("start removing this PC's marker");
                        return new ExitResult { Outcome = ExitOutcome.NoChanges };
                    }

                    if (verdict.Decision == ExitDecision.Conflict)
                    {
                        var choice = await prompts.ResolveExitConflictAsync(new SyncConflict
                        {
                            Target = target,
                            Reason = verdict.Reason ?? ConflictReason.BothChanged,
                            Local = manifest,
                            Remote = remote,
                            Base = local,
                        }).ConfigureAwait(false);
                        timer.Done("conflict dialog");

                        if (choice == ExitConflictChoice.DecideLater)
                        {
                            local.PendingUpload = true;
                            EndSession(target, local);
                            timer.Done("start removing this PC's marker");
                            return new ExitResult { Outcome = ExitOutcome.Deferred };
                        }

                        if (choice == ExitConflictChoice.TakeCloud)
                        {
                            var backup = await DownloadAsync(target, remote, local, timer, cancel).ConfigureAwait(false);
                            EndSession(target, local);
                            timer.Done("start removing this PC's marker");
                            return new ExitResult { Outcome = ExitOutcome.TookCloud, BackupPath = backup };
                        }

                        // UploadMine: upload on top of the cloud's current revision.
                    }

                    try
                    {
                        var uploaded = await UploadAsync(target, remote, local, timer, cancel).ConfigureAwait(false);
                        EndSession(target, local);
                        timer.Done("start removing this PC's marker");
                        return new ExitResult { Outcome = ExitOutcome.Uploaded, Uploaded = uploaded };
                    }
                    catch (RemoteChangedException e)
                    {
                        if (attempt < MaxCommitAttempts)
                        {
                            // Another PC uploaded meanwhile: decide again against its revision (normally a conflict now).
                            continue;
                        }

                        local.PendingUpload = true;
                        EndSession(target, local);
                        return new ExitResult { Outcome = ExitOutcome.Deferred, Error = e };
                    }
                }
            }
            catch (CloudUnavailableException e)
            {
                timer.Done("cloud failed");
                local.PendingUpload = manifest.ContentHash != local.BaseHash;
                EndSession(target, local);
                timer.Done("start removing this PC's marker");
                return new ExitResult { Outcome = ExitOutcome.CloudUnavailable, Error = e };
            }
        }

        /// <summary>
        /// "Download now": replaces the local saves with the cloud's current revision (backing them up first),
        /// whatever their state. The caller confirms with the user beforehand. Cloud failures throw
        /// <see cref="CloudUnavailableException"/>.
        /// </summary>
        public async Task<DownloadResult> DownloadLatestAsync(SyncTarget target, CancellationToken cancel)
        {
            var timer = new StepTimer();
            try
            {
                var local = localStates.Load(target.SyncId);
                var remote = await Cloud(() => cloud.GetStateAsync(target.SyncId, cancel)).ConfigureAwait(false);
                timer.Done("cloud state");
                if (remote == null)
                {
                    return new DownloadResult { NothingInCloud = true };
                }

                var manifest = SaveScanner.Scan(target.Roots, options.Limits, cancel);
                timer.Done($"scan ({manifest.Files.Count} files)");
                if (manifest.ContentHash == remote.ContentHash)
                {
                    SetBase(local, remote);
                    return new DownloadResult { Remote = remote, AlreadyUpToDate = true };
                }

                var backup = await DownloadAsync(target, remote, local, timer, cancel).ConfigureAwait(false);
                return new DownloadResult { Remote = remote, BackupPath = backup };
            }
            finally
            {
                Log($"{target.SyncId}: download steps: {timer}");
            }
        }

        private async Task<LaunchResult> PlayOfflineOrCancelAsync(SyncTarget target, ISyncPrompts prompts, LocalSyncState local, Exception error)
        {
            if (!await prompts.ConfirmPlayOfflineAsync(target, error).ConfigureAwait(false))
            {
                return new LaunchResult { Outcome = LaunchOutcome.Cancelled, Error = error };
            }

            local.SessionOpen = true;
            local.PendingUpload = true;
            localStates.Save(local);
            return new LaunchResult { Outcome = LaunchOutcome.PlayingOffline, Error = error };
        }

        /// <summary>Downloads the whole snapshot first, then backs up and replaces the local saves. Returns the backup path.</summary>
        private async Task<string> DownloadAsync(SyncTarget target, CloudState remote, LocalSyncState local, StepTimer timer, CancellationToken cancel)
        {
            Directory.CreateDirectory(options.TempDirectory);
            var zipPath = Path.Combine(options.TempDirectory, "download-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                using (var file = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var counted = Counted(file, uploading: false, remote.SnapshotBytes);
                    await Cloud(() => cloud.DownloadSnapshotAsync(target.SyncId, remote.Snapshot, remote.SnapshotRef, counted, cancel)).ConfigureAwait(false);
                    timer.Done($"download ({file.Length} bytes)");
                }

                var backup = backups.Backup(target.SyncId, target.Roots, "before-download", options.UtcNow(), options.Limits, cancel);
                timer.Done("backup");

                using (var file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    SnapshotArchive.Restore(file, target.Roots, remote.ContentHash, options.TempDirectory, cancel);
                }

                timer.Done("restore");
                SetBase(local, remote);
                return backup;
            }
            finally
            {
                AtomicFile.TryDelete(zipPath);
            }
        }

        /// <summary>
        /// Zips and uploads the local saves as revision parent+1. state.json is written last, and only if no other PC
        /// committed since <paramref name="parent"/> was read; otherwise <see cref="RemoteChangedException"/>.
        /// </summary>
        private async Task<CloudState> UploadAsync(SyncTarget target, CloudState parent, LocalSyncState local, StepTimer timer, CancellationToken cancel)
        {
            var now = options.UtcNow();
            var revision = (parent?.Revision ?? 0) + 1;
            var name = string.Format(
                CultureInfo.InvariantCulture,
                "r{0:D6}_{1:yyyyMMdd-HHmmss}Z_{2}.zip",
                revision,
                now,
                UnsafeMachineChars.Replace(options.MachineName ?? "pc", "-"));

            Directory.CreateDirectory(options.TempDirectory);
            var zipPath = Path.Combine(options.TempDirectory, "upload-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                SaveManifest manifest;
                using (var file = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    manifest = SnapshotArchive.Create(target.Roots, options.Limits, file, cancel);
                }

                timer.Done("zip");
                string reference;
                long snapshotBytes;
                using (var file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    snapshotBytes = file.Length;
                    var counted = Counted(file, uploading: true, snapshotBytes);
                    reference = await Cloud(() => cloud.UploadSnapshotAsync(target.SyncId, name, counted, cancel)).ConfigureAwait(false);
                    timer.Done($"upload ({snapshotBytes} bytes)");
                }

                var current = await Cloud(() => cloud.GetStateAsync(target.SyncId, cancel)).ConfigureAwait(false);
                timer.Done("re-check cloud state");
                if ((current?.Revision ?? 0) != (parent?.Revision ?? 0))
                {
                    await BestEffort(() => cloud.DeleteSnapshotAsync(target.SyncId, name, cancel)).ConfigureAwait(false);
                    throw new RemoteChangedException(
                        $"{current?.Machine ?? "Another PC"} uploaded revision {current?.Revision} while this PC was uploading.");
                }

                var state = new CloudState
                {
                    Revision = revision,
                    Snapshot = name,
                    SnapshotRef = reference,
                    SnapshotBytes = snapshotBytes,
                    ContentHash = manifest.ContentHash,
                    FileCount = manifest.Files.Count,
                    TotalBytes = manifest.TotalBytes,
                    UploadedUtc = now,
                    Machine = options.MachineName,
                };
                try
                {
                    await Cloud(() => cloud.PutStateAsync(target.SyncId, state, cancel)).ConfigureAwait(false);
                }
                catch (CloudUnavailableException e) when (e.InnerException is CloudStateChangedException changed)
                {
                    // The store's own check (a conditional write) found that another PC wrote the state since the
                    // re-check above. Same as the re-check failing: drop this upload and decide again.
                    await BestEffort(() => cloud.DeleteSnapshotAsync(target.SyncId, name, cancel)).ConfigureAwait(false);
                    throw new RemoteChangedException(changed.Message);
                }

                timer.Done("write cloud state");

                local.BaseRevision = revision;
                local.BaseHash = manifest.ContentHash;
                local.PendingUpload = false;
                local.LastSyncUtc = now;
                localStates.Save(local);

                // Deleting old versions is clean-up nothing waits for: run it after this sync returns.
                options.BackgroundWrites.Run(target.SyncId, () => PruneSnapshotsAsync(target.SyncId, name, CancellationToken.None));
                timer.Done("start deleting old versions");
                return state;
            }
            finally
            {
                AtomicFile.TryDelete(zipPath);
            }
        }

        /// <summary>The stream itself if nobody wants progress; otherwise one that reports it as the store reads or writes.</summary>
        private Stream Counted(Stream file, bool uploading, long? totalBytes)
        {
            var transfer = options.Transfer;
            return transfer == null ? file : new ProgressStream(file, bytes => transfer(new TransferProgress(uploading, bytes, totalBytes)));
        }

        /// <summary>Keeps the newest snapshots (and always the current one). Best effort: a failure is retried on the next upload.</summary>
        private Task PruneSnapshotsAsync(string syncId, string current, CancellationToken cancel)
        {
            return BestEffort(async () =>
            {
                var all = await cloud.ListSnapshotsAsync(syncId, cancel).ConfigureAwait(false);
                var keep = new HashSet<string>(
                    all.OrderByDescending(s => ParseRevision(s.Name))
                       .ThenByDescending(s => s.Name, StringComparer.Ordinal)
                       .Take(Math.Max(1, options.SnapshotsToKeep))
                       .Select(s => s.Name),
                    StringComparer.Ordinal) { current };

                foreach (var snapshot in all.Where(s => !keep.Contains(s.Name)))
                {
                    await cloud.DeleteSnapshotAsync(syncId, snapshot.Name, cancel).ConfigureAwait(false);
                }
            });
        }

        private void SetBase(LocalSyncState local, CloudState remote)
        {
            local.BaseRevision = remote.Revision;
            local.BaseHash = remote.ContentHash;
            local.PendingUpload = false;
            local.LastSyncUtc = options.UtcNow();
            localStates.Save(local);
        }

        /// <summary>
        /// Marks the session open locally, and starts writing this PC's "playing now" marker without waiting for it:
        /// the game doesn't need it, and creating a file in Google Drive takes over a second. The quit sync waits for
        /// the write (see <see cref="BackgroundWrites"/>) before it removes the marker.
        /// </summary>
        private void BeginSession(SyncTarget target, LocalSyncState local)
        {
            local.SessionOpen = true;
            localStates.Save(local);
            var session = new SessionInfo { Machine = options.MachineName, StartedUtc = options.UtcNow(), GameName = target.GameName };

            // Not the launch's cancellation token: the launch has finished by the time this write completes.
            options.BackgroundWrites.Run(target.SyncId, () => BestEffort(() => cloud.PutSessionAsync(target.SyncId, session, CancellationToken.None)));
        }

        /// <summary>
        /// Marks the session closed locally, and removes this PC's "playing now" marker in the background: nothing
        /// waits for it. It runs after this game's earlier background writes, and before the next launch's marker.
        /// </summary>
        private void EndSession(SyncTarget target, LocalSyncState local)
        {
            local.SessionOpen = false;
            localStates.Save(local);
            options.BackgroundWrites.Run(target.SyncId, () => BestEffort(() => cloud.DeleteSessionAsync(target.SyncId, options.MachineName, CancellationToken.None)));
        }

        internal static long ParseRevision(string snapshotName)
        {
            var match = RevisionPattern.Match(snapshotName ?? string.Empty);
            return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
                ? revision
                : -1;
        }

        private void Log(string message)
        {
            try
            {
                options.Log?.Invoke(message);
            }
            catch (Exception)
            {
                // Logging must never fail a sync.
            }
        }

        private static async Task<T> Cloud<T>(Func<Task<T>> call)
        {
            try
            {
                return await call().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                throw new CloudUnavailableException(e.Message, e);
            }
        }

        private static async Task Cloud(Func<Task> call)
        {
            try
            {
                await call().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                throw new CloudUnavailableException(e.Message, e);
            }
        }

        private static async Task BestEffort(Func<Task> call)
        {
            try
            {
                await call().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Markers and pruning are conveniences; never fail a sync because of them.
            }
        }
    }
}
