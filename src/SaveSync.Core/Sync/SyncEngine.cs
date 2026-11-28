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
            var local = localStates.Load(target.SyncId);
            var manifest = SaveScanner.Scan(target.Roots, options.Limits, cancel);

            CloudState remote;
            IReadOnlyList<SessionInfo> sessions;
            try
            {
                remote = await Cloud(() => cloud.GetStateAsync(target.SyncId, cancel)).ConfigureAwait(false);
                sessions = await Cloud(() => cloud.ListSessionsAsync(target.SyncId, cancel)).ConfigureAwait(false);
            }
            catch (CloudUnavailableException e)
            {
                return await PlayOfflineOrCancelAsync(target, prompts, local, e).ConfigureAwait(false);
            }

            var now = options.UtcNow();
            var otherPcs = sessions
                .Where(s => !string.Equals(s.Machine, options.MachineName, StringComparison.OrdinalIgnoreCase)
                            && now - s.StartedUtc < options.SessionStaleAfter)
                .ToList();
            if (otherPcs.Count > 0 && !await prompts.ConfirmPlayWhileActiveElsewhereAsync(target, otherPcs).ConfigureAwait(false))
            {
                return new LaunchResult { Outcome = LaunchOutcome.Cancelled, Remote = remote };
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
                        result.BackupPath = await DownloadAsync(target, remote, local, cancel).ConfigureAwait(false);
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

                        if (choice == LaunchConflictChoice.CancelLaunch)
                        {
                            return new LaunchResult { Outcome = LaunchOutcome.Cancelled, Remote = remote };
                        }

                        if (choice == LaunchConflictChoice.UseCloud)
                        {
                            result.BackupPath = await DownloadAsync(target, remote, local, cancel).ConfigureAwait(false);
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
                return await PlayOfflineOrCancelAsync(target, prompts, local, e).ConfigureAwait(false);
            }

            await BeginSessionAsync(target, local, cancel).ConfigureAwait(false);
            return result;
        }

        public async Task<ExitResult> AfterExitAsync(SyncTarget target, ISyncPrompts prompts, CancellationToken cancel)
        {
            var local = localStates.Load(target.SyncId);
            var manifest = SaveScanner.Scan(target.Roots, options.Limits, cancel);

            try
            {
                for (var attempt = 1; ; attempt++)
                {
                    var remote = await Cloud(() => cloud.GetStateAsync(target.SyncId, cancel)).ConfigureAwait(false);
                    var verdict = SyncDecisions.AfterExit(manifest, local, remote);

                    if (verdict.Decision == ExitDecision.NoChanges)
                    {
                        if (remote != null && manifest.ContentHash == remote.ContentHash)
                        {
                            SetBase(local, remote);
                        }

                        local.PendingUpload = false;
                        await EndSessionAsync(target, local, cancel).ConfigureAwait(false);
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

                        if (choice == ExitConflictChoice.DecideLater)
                        {
                            local.PendingUpload = true;
                            await EndSessionAsync(target, local, cancel).ConfigureAwait(false);
                            return new ExitResult { Outcome = ExitOutcome.Deferred };
                        }

                        if (choice == ExitConflictChoice.TakeCloud)
                        {
                            var backup = await DownloadAsync(target, remote, local, cancel).ConfigureAwait(false);
                            await EndSessionAsync(target, local, cancel).ConfigureAwait(false);
                            return new ExitResult { Outcome = ExitOutcome.TookCloud, BackupPath = backup };
                        }

                        // UploadMine: upload on top of the cloud's current revision.
                    }

                    try
                    {
                        var uploaded = await UploadAsync(target, remote, local, cancel).ConfigureAwait(false);
                        await EndSessionAsync(target, local, cancel).ConfigureAwait(false);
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
                        await EndSessionAsync(target, local, cancel).ConfigureAwait(false);
                        return new ExitResult { Outcome = ExitOutcome.Deferred, Error = e };
                    }
                }
            }
            catch (CloudUnavailableException e)
            {
                local.PendingUpload = manifest.ContentHash != local.BaseHash;
                await EndSessionAsync(target, local, cancel).ConfigureAwait(false);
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
            var local = localStates.Load(target.SyncId);
            var remote = await Cloud(() => cloud.GetStateAsync(target.SyncId, cancel)).ConfigureAwait(false);
            if (remote == null)
            {
                return new DownloadResult { NothingInCloud = true };
            }

            var manifest = SaveScanner.Scan(target.Roots, options.Limits, cancel);
            if (manifest.ContentHash == remote.ContentHash)
            {
                SetBase(local, remote);
                return new DownloadResult { Remote = remote, AlreadyUpToDate = true };
            }

            var backup = await DownloadAsync(target, remote, local, cancel).ConfigureAwait(false);
            return new DownloadResult { Remote = remote, BackupPath = backup };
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
        private async Task<string> DownloadAsync(SyncTarget target, CloudState remote, LocalSyncState local, CancellationToken cancel)
        {
            Directory.CreateDirectory(options.TempDirectory);
            var zipPath = Path.Combine(options.TempDirectory, "download-" + Guid.NewGuid().ToString("N") + ".zip");
            try
            {
                using (var file = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await Cloud(() => cloud.DownloadSnapshotAsync(target.SyncId, remote.Snapshot, remote.SnapshotRef, file, cancel)).ConfigureAwait(false);
                }

                var backup = backups.Backup(target.SyncId, target.Roots, "before-download", options.UtcNow(), options.Limits, cancel);

                using (var file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    SnapshotArchive.Restore(file, target.Roots, remote.ContentHash, options.TempDirectory, cancel);
                }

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
        private async Task<CloudState> UploadAsync(SyncTarget target, CloudState parent, LocalSyncState local, CancellationToken cancel)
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

                string reference;
                using (var file = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    reference = await Cloud(() => cloud.UploadSnapshotAsync(target.SyncId, name, file, cancel)).ConfigureAwait(false);
                }

                var current = await Cloud(() => cloud.GetStateAsync(target.SyncId, cancel)).ConfigureAwait(false);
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
                    ContentHash = manifest.ContentHash,
                    FileCount = manifest.Files.Count,
                    TotalBytes = manifest.TotalBytes,
                    UploadedUtc = now,
                    Machine = options.MachineName,
                };
                await Cloud(() => cloud.PutStateAsync(target.SyncId, state, cancel)).ConfigureAwait(false);

                local.BaseRevision = revision;
                local.BaseHash = manifest.ContentHash;
                local.PendingUpload = false;
                local.LastSyncUtc = now;
                localStates.Save(local);

                await PruneSnapshotsAsync(target.SyncId, name, cancel).ConfigureAwait(false);
                return state;
            }
            finally
            {
                AtomicFile.TryDelete(zipPath);
            }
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

        private Task BeginSessionAsync(SyncTarget target, LocalSyncState local, CancellationToken cancel)
        {
            local.SessionOpen = true;
            localStates.Save(local);
            var session = new SessionInfo { Machine = options.MachineName, StartedUtc = options.UtcNow(), GameName = target.GameName };
            return BestEffort(() => cloud.PutSessionAsync(target.SyncId, session, cancel));
        }

        private Task EndSessionAsync(SyncTarget target, LocalSyncState local, CancellationToken cancel)
        {
            local.SessionOpen = false;
            localStates.Save(local);
            return BestEffort(() => cloud.DeleteSessionAsync(target.SyncId, options.MachineName, cancel));
        }

        internal static long ParseRevision(string snapshotName)
        {
            var match = RevisionPattern.Match(snapshotName ?? string.Empty);
            return match.Success && long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var revision)
                ? revision
                : -1;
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
