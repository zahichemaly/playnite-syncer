using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SaveSync.Core.Paths
{
    /// <summary>
    /// Turns portable save paths such as <c>%APPDATA%\Studio\Game</c> into absolute paths on this PC,
    /// and absolute paths back into the portable form.
    /// </summary>
    public static class PathTokens
    {
        private static readonly Regex TokenPattern = new Regex(@"%[A-Za-z_]+%|\{[A-Za-z]+\}", RegexOptions.CultureInvariant);

        public static string Expand(string template, PathContext context)
        {
            if (string.IsNullOrWhiteSpace(template))
            {
                throw new PathTokenException("The save path is empty.");
            }

            var expanded = TokenPattern.Replace(template.Trim(), match =>
            {
                if (!context.TryGet(match.Value, out var value))
                {
                    throw new PathTokenException(
                        $"The placeholder {match.Value} in '{template}' isn't known or has no value on this PC. " +
                        $"Known placeholders: {string.Join(", ", PathContext.AllTokens)}.");
                }

                return TrimTrailingSeparator(value);
            });

            expanded = expanded.Replace('/', '\\');
            if (!IsAbsolute(expanded))
            {
                throw new PathTokenException($"'{template}' doesn't resolve to an absolute path (got '{expanded}').");
            }

            return Normalize(expanded);
        }

        /// <summary>True for C:\... and \\server\share\...; false for relative, \rooted and C:relative paths.</summary>
        private static bool IsAbsolute(string path)
        {
            if (path.StartsWith("\\\\", StringComparison.Ordinal))
            {
                return true;
            }

            return path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\';
        }

        /// <summary>
        /// Replaces the longest matching folder with its placeholder, e.g. C:\Users\Me\AppData\Roaming\Foo → %APPDATA%\Foo.
        /// A path outside every known folder is returned unchanged (absolute).
        /// </summary>
        public static string Collapse(string absolutePath, PathContext context)
        {
            var path = Normalize(absolutePath);
            string bestToken = null;
            string bestRoot = null;

            foreach (var pair in context.Values.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var root = Normalize(pair.Value);
                if (IsSameOrUnder(path, root) && (bestRoot == null || root.Length > bestRoot.Length))
                {
                    bestToken = pair.Key;
                    bestRoot = root;
                }
            }

            if (bestToken == null)
            {
                return path;
            }

            var rest = path.Substring(bestRoot.Length).TrimStart('\\');
            return rest.Length == 0 ? bestToken : bestToken + "\\" + rest;
        }

        public static bool IsSameOrUnder(string path, string root)
        {
            if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var prefix = root.EndsWith("\\", StringComparison.Ordinal) ? root : root + "\\";
            return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalize(string path)
        {
            return TrimTrailingSeparator(Path.GetFullPath(path.Trim().Replace('/', '\\')));
        }

        /// <summary>Removes a trailing separator, except from a drive root such as C:\.</summary>
        private static string TrimTrailingSeparator(string path)
        {
            var trimmed = path.TrimEnd('\\', '/');
            return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + "\\" : trimmed;
        }
    }
}
