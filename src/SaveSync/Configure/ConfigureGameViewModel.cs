using Playnite.SDK;
using Playnite.SDK.Models;
using SaveSync.Common;
using SaveSync.Core;
using SaveSync.Core.Model;
using SaveSync.Core.Paths;
using SaveSync.Core.Snapshots;
using SaveSync.Providers;
using SaveSync.Services;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace SaveSync.Configure
{
    public sealed class SaveRootRow : ObservableObject
    {
        private string folder = string.Empty;
        private string include = string.Empty;
        private string exclude = string.Empty;

        /// <summary>Portable path, e.g. %APPDATA%\Studio\Game\Saves.</summary>
        public string Folder { get => folder; set => SetValue(ref folder, value); }

        /// <summary>Globs separated by ';'. Empty = every file.</summary>
        public string Include { get => include; set => SetValue(ref include, value); }

        public string Exclude { get => exclude; set => SetValue(ref exclude, value); }
    }

    // Public so WPF data binding can reach it; constructed only inside this assembly.
    public sealed class ConfigureGameViewModel : ObservableObject
    {
        private static readonly char[] GlobSeparators = { ';', ',' };

        private readonly IPlayniteAPI api;
        private readonly SyncCoordinator coordinator;
        private readonly CloudProvider provider;
        private readonly Game game;
        private readonly PathContext context;
        private readonly bool isNew;
        private string syncId;
        private string status;
        private string preview = string.Empty;

        internal ConfigureGameViewModel(IPlayniteAPI api, SyncCoordinator coordinator, Game game, GameLink existing)
        {
            this.api = api;
            this.coordinator = coordinator;
            provider = coordinator.Provider;
            this.game = game;
            context = coordinator.PathContextFor(game);

            if (existing != null && existing.IsActive)
            {
                syncId = existing.SyncId;
                Load(existing.Config);
                status = "This game's saves are synced. Changes here apply to every PC that syncs it.";
            }
            else
            {
                isNew = true;
                syncId = SyncCoordinator.DefaultSyncId(game);
                status = "Add the folder where this game keeps its saves. Its saves are uploaded the next time you quit the game.";
            }

            PickFromCloudCommand = new DelegateCommand(PickFromCloud);
            AddFolderCommand = new DelegateCommand(AddFolder);
            RemoveFolderCommand = new DelegateCommand(row => Roots.Remove(row as SaveRootRow));
            PreviewCommand = new DelegateCommand(PreviewFiles);
            SaveCommand = new DelegateCommand(Save);
            CancelCommand = new DelegateCommand(() => Close?.Invoke(false));
        }

        public string GameName => game.Name;

        public string SyncId { get => syncId; set => SetValue(ref syncId, value); }

        public string Status { get => status; set => SetValue(ref status, value); }

        public string Preview { get => preview; set => SetValue(ref preview, value); }

        public ObservableCollection<SaveRootRow> Roots { get; } = new ObservableCollection<SaveRootRow>();

        public string PickFromCloudText => $"Pick from {provider.Name}…";

        public ICommand PickFromCloudCommand { get; }

        public ICommand AddFolderCommand { get; }

        public ICommand RemoveFolderCommand { get; }

        public ICommand PreviewCommand { get; }

        public ICommand SaveCommand { get; }

        public ICommand CancelCommand { get; }

        public Action<bool> Close { get; set; }

        public bool Saved { get; private set; }

        /// <summary>For a game not set up on this PC yet: if another PC already saved its setup under the default ID, load it.</summary>
        public void LoadFromCloudIfAvailable()
        {
            if (isNew && Roots.Count == 0)
            {
                LoadFromCloud(SyncId, quietIfMissing: true);
            }
        }

        private void PickFromCloud()
        {
            var outcome = coordinator.RunSignedIn($"Syncer: listing the games in {provider.Name}…", true,
                coordinator.NotSignedIn($"it can't list the games in {provider.Name}."),
                cancel => provider.Store.ListGameIdsAsync(cancel));
            if (outcome.Canceled)
            {
                return;
            }

            if (outcome.Error != null)
            {
                Status = $"Couldn't list the games in {provider.Name}: " + provider.Describe(outcome.Error);
                return;
            }

            if (outcome.Value.Count == 0)
            {
                Status = $"{Ui.Sentence(provider.Name)} has no synced games yet. Set this game up here first; other PCs can then pick it.";
                return;
            }

            var items = outcome.Value.Select(id => new GenericItemOption(id, null)).ToList();
            var chosen = api.Dialogs.ChooseItemWithSearch(
                items,
                search => items.Where(i => string.IsNullOrWhiteSpace(search) || i.Name.IndexOf(search.Trim(), StringComparison.OrdinalIgnoreCase) >= 0).ToList(),
                null,
                $"Pick the game as it's called in {provider.Name}");
            if (chosen != null)
            {
                LoadFromCloud(chosen.Name, quietIfMissing: false);
            }
        }

        private void LoadFromCloud(string id, bool quietIfMissing)
        {
            if (!SyncIds.IsValid(id))
            {
                return;
            }

            // Opening the window checks the cloud quietly; don't ask to sign in before the user has done anything.
            Func<CancellationToken, Task<GameSyncConfig>> work = cancel => provider.Store.GetConfigAsync(id, cancel);
            var text = $"Syncer: looking for this game in {provider.Name}…";
            var outcome = quietIfMissing
                ? Ui.Run(api, text, true, work)
                : coordinator.RunSignedIn(text, true, coordinator.NotSignedIn($"it can't read this game's setup from {provider.Name}."), work);
            if (outcome.Canceled)
            {
                return;
            }

            if (outcome.Error != null)
            {
                Status = quietIfMissing && provider.IsSignInProblem(outcome.Error)
                    ? $"{provider.NotSignedIn}. Saving asks you to {provider.SignInVerb}."
                    : $"Couldn't check {provider.Name}: " + provider.Describe(outcome.Error);
                return;
            }

            if (outcome.Value == null || outcome.Value.Roots.Count == 0)
            {
                if (!quietIfMissing)
                {
                    Status = $"{Ui.Sentence(provider.Name)} has no setup for '{id}' yet.";
                }

                return;
            }

            SyncId = id;
            Load(outcome.Value);
            Status = $"Loaded the setup another PC saved to {provider.Name}" +
                     (string.IsNullOrEmpty(outcome.Value.DisplayName) ? "" : $" (for {outcome.Value.DisplayName})") +
                     ". Check that the save folders are right on this PC, then save.";
        }

        private void AddFolder()
        {
            var folder = api.Dialogs.SelectFolder();
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            Roots.Add(new SaveRootRow { Folder = PathTokens.Collapse(folder, context) });
            Preview = string.Empty;
        }

        private void PreviewFiles()
        {
            if (!TryBuildConfig(out var config, out var error))
            {
                Status = error;
                return;
            }

            var roots = config.Resolve(context);
            var outcome = Ui.Run(api, "Syncer: looking at the save files…", true,
                cancel => Task.FromResult(SaveScanner.Scan(roots, ScanLimits.Default, cancel)));
            if (outcome.Canceled)
            {
                return;
            }

            if (outcome.Error != null)
            {
                Preview = Ui.Describe(outcome.Error);
                return;
            }

            var manifest = outcome.Value;
            var text = new StringBuilder();
            for (var i = 0; i < roots.Count; i++)
            {
                var files = manifest.Files.Where(f => f.Root == i).ToList();
                text.AppendLine(config.Roots[i].Path);
                text.AppendLine("  = " + roots[i].Directory);
                text.AppendLine(Directory.Exists(roots[i].Directory)
                    ? $"  {files.Count} file(s), {Ui.Size(files.Sum(f => f.Size))}"
                    : "  This folder doesn't exist on this PC yet. That's fine if the game hasn't saved here yet.");
                foreach (var file in files.Take(20))
                {
                    text.AppendLine("    " + file.Path + "   " + Ui.Size(file.Size));
                }

                if (files.Count > 20)
                {
                    text.AppendLine($"    … and {files.Count - 20} more");
                }

                text.AppendLine();
            }

            text.Append($"Total: {manifest.Files.Count} file(s), {Ui.Size(manifest.TotalBytes)}.");
            Preview = text.ToString();
        }

        private void Save()
        {
            if (!TryBuildConfig(out var config, out var error))
            {
                Status = error;
                return;
            }

            var outcome = coordinator.RunSignedIn($"Syncer: saving the setup to {provider.Name}…", true,
                coordinator.NotSignedIn($"it can't save this game's setup to {provider.Name}."), async cancel =>
            {
                await provider.Store.PutConfigAsync(config, cancel).ConfigureAwait(false);
                return true;
            });
            if (outcome.Canceled)
            {
                return;
            }

            if (outcome.Error != null)
            {
                Status = $"Couldn't save the setup to {provider.Name}: " + provider.Describe(outcome.Error);
                return;
            }

            coordinator.Links.Save(new GameLink
            {
                GameKey = SyncCoordinator.GameKey(game),
                GameName = game.Name,
                SyncId = config.SyncId,
                Config = config,
            });
            coordinator.RememberCloudGame(config.SyncId);
            Saved = true;
            Close?.Invoke(true);
        }

        private bool TryBuildConfig(out GameSyncConfig config, out string error)
        {
            config = null;
            var id = SyncId?.Trim();
            if (!SyncIds.IsValid(id))
            {
                error = "The sync ID can only use letters, digits, '.', '_' and '-', and must start with a letter or digit.";
                return false;
            }

            var rows = Roots.Where(r => !string.IsNullOrWhiteSpace(r.Folder)).ToList();
            if (rows.Count == 0)
            {
                error = "Add at least one save folder.";
                return false;
            }

            foreach (var row in rows)
            {
                try
                {
                    PathTokens.Expand(row.Folder.Trim(), context);
                }
                catch (PathTokenException e)
                {
                    error = e.Message;
                    return false;
                }
            }

            config = new GameSyncConfig
            {
                SyncId = id,
                DisplayName = game.Name,
                Roots = rows.Select(r => new SaveRootConfig
                {
                    Path = r.Folder.Trim(),
                    Include = SplitGlobs(r.Include, "**"),
                    Exclude = SplitGlobs(r.Exclude, null),
                }).ToList(),
            };
            error = null;
            return true;
        }

        private void Load(GameSyncConfig config)
        {
            Roots.Clear();
            foreach (var root in config.Roots)
            {
                var include = root.Include ?? new List<string>();
                Roots.Add(new SaveRootRow
                {
                    Folder = root.Path,
                    Include = include.Count == 1 && include[0] == "**" ? string.Empty : string.Join("; ", include),
                    Exclude = string.Join("; ", root.Exclude ?? new List<string>()),
                });
            }

            Preview = string.Empty;
        }

        private static List<string> SplitGlobs(string text, string whenEmpty)
        {
            var globs = (text ?? string.Empty).Split(GlobSeparators, StringSplitOptions.RemoveEmptyEntries)
                .Select(g => g.Trim())
                .Where(g => g.Length > 0)
                .ToList();
            if (globs.Count == 0 && whenEmpty != null)
            {
                globs.Add(whenEmpty);
            }

            return globs;
        }
    }
}
