using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace SaveSync.Core.Paths
{
    /// <summary>The values of the save-path placeholders on one PC, for one game.</summary>
    public sealed class PathContext
    {
        public const string UserProfile = "%USERPROFILE%";
        public const string AppData = "%APPDATA%";
        public const string LocalAppData = "%LOCALAPPDATA%";
        public const string Public = "%PUBLIC%";
        public const string ProgramData = "%PROGRAMDATA%";
        public const string Documents = "{Documents}";
        public const string SavedGames = "{SavedGames}";
        public const string LocalLow = "{LocalLow}";
        public const string InstallDir = "{InstallDir}";

        public static readonly IReadOnlyList<string> AllTokens = new[]
        {
            UserProfile, AppData, LocalAppData, Public, ProgramData, Documents, SavedGames, LocalLow, InstallDir,
        };

        private static readonly Guid FolderIdSavedGames = new Guid("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4");
        private static readonly Guid FolderIdLocalAppDataLow = new Guid("A520A1A4-1780-4FF6-BD18-167343C5AF16");

        private readonly Dictionary<string, string> values;

        public PathContext(IDictionary<string, string> values)
        {
            this.values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in values)
            {
                if (!string.IsNullOrWhiteSpace(pair.Value))
                {
                    this.values[pair.Key] = pair.Value;
                }
            }
        }

        /// <summary>Placeholder → absolute folder. Placeholders without a value on this PC are left out.</summary>
        public IReadOnlyDictionary<string, string> Values => values;

        public bool TryGet(string token, out string value) => values.TryGetValue(token, out value);

        /// <summary>The current Windows user's folders, plus the game's install folder if it has one.</summary>
        public static PathContext ForCurrentUser(string installDirectory = null)
        {
            return new PathContext(new Dictionary<string, string>
            {
                [UserProfile] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                [AppData] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                [LocalAppData] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                [Public] = Environment.GetEnvironmentVariable("PUBLIC"),
                [ProgramData] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                // GetFolderPath follows redirection, e.g. Documents moved into OneDrive.
                [Documents] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                [SavedGames] = GetKnownFolder(FolderIdSavedGames),
                [LocalLow] = GetKnownFolder(FolderIdLocalAppDataLow),
                [InstallDir] = installDirectory,
            });
        }

        public PathContext WithInstallDirectory(string installDirectory)
        {
            var copy = new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase)
            {
                [InstallDir] = installDirectory,
            };
            return new PathContext(copy);
        }

        private static string GetKnownFolder(Guid folderId)
        {
            try
            {
                if (SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out var pointer) != 0)
                {
                    return null;
                }

                try
                {
                    return Marshal.PtrToStringUni(pointer);
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pointer);
                }
            }
            catch (DllNotFoundException)
            {
                return null;
            }
            catch (EntryPointNotFoundException)
            {
                return null;
            }
        }

        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);
    }
}
