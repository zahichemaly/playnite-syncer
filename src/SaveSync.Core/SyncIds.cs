using System;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SaveSync.Core
{
    /// <summary>
    /// Sync IDs name a game's folder in the cloud and link the same game across PCs.
    /// Letters (any script), digits, '.', '_' and '-'; up to 100 characters.
    /// </summary>
    public static class SyncIds
    {
        private const int MaxSlugLength = 80;

        private static readonly Regex ValidPattern = new Regex(@"^[\p{L}\p{N}][\p{L}\p{N}._-]{0,99}$", RegexOptions.CultureInvariant);

        public static bool IsValid(string syncId) => syncId != null && ValidPattern.IsMatch(syncId);

        public static void Validate(string syncId)
        {
            if (!IsValid(syncId))
            {
                throw new ArgumentException($"'{syncId}' isn't a valid sync ID (letters, digits, '.', '_' and '-', starting with a letter or digit).");
            }
        }

        /// <summary>For games imported by a library plugin, e.g. ("Steam", "1245620") → "steam-1245620". Stable across PCs.</summary>
        public static string ForLibraryGame(string sourceName, string gameId)
        {
            return Slug(string.IsNullOrWhiteSpace(sourceName) ? "library" : sourceName) + "-" + Slug(gameId);
        }

        /// <summary>For games added by hand: "custom-" plus the name, e.g. "custom-hollow-knight".</summary>
        public static string ForCustomGame(string name)
        {
            return "custom-" + Slug(name);
        }

        public static string Slug(string value)
        {
            var builder = new StringBuilder();
            var lastWasDash = false;
            foreach (var c in (value ?? string.Empty).Normalize(NormalizationForm.FormKC).ToLower(CultureInfo.InvariantCulture))
            {
                if (char.IsLetterOrDigit(c) || c == '.' || c == '_')
                {
                    builder.Append(c);
                    lastWasDash = false;
                }
                else if (!lastWasDash)
                {
                    builder.Append('-');
                    lastWasDash = true;
                }
            }

            var slug = builder.ToString().Trim('-', '.', '_');
            if (slug.Length > MaxSlugLength)
            {
                slug = slug.Substring(0, MaxSlugLength).TrimEnd('-', '.', '_');
            }

            return slug.Length == 0 ? "game" : slug;
        }
    }
}
