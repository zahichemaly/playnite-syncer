using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SaveSync.Core.Paths
{
    /// <summary>
    /// Include/exclude globs for files inside a save folder, matched against the path relative to that folder
    /// with forward slashes. <c>*</c> and <c>?</c> stay within one folder; <c>**</c> spans folders. Case-insensitive.
    /// </summary>
    public sealed class PathFilter
    {
        private readonly Regex[] include;
        private readonly Regex[] exclude;

        public PathFilter(IEnumerable<string> include, IEnumerable<string> exclude)
        {
            var includeList = (include ?? Enumerable.Empty<string>()).Where(g => !string.IsNullOrWhiteSpace(g)).ToList();
            this.include = (includeList.Count == 0 ? new List<string> { "**" } : includeList).Select(ToRegex).ToArray();
            this.exclude = (exclude ?? Enumerable.Empty<string>()).Where(g => !string.IsNullOrWhiteSpace(g)).Select(ToRegex).ToArray();
        }

        public static PathFilter All { get; } = new PathFilter(null, null);

        public bool IsMatch(string relativePath)
        {
            var path = relativePath.Replace('\\', '/');
            return include.Any(r => r.IsMatch(path)) && !exclude.Any(r => r.IsMatch(path));
        }

        internal static Regex ToRegex(string glob)
        {
            var pattern = glob.Trim().Replace('\\', '/').TrimStart('/');
            var regex = new StringBuilder("^");
            for (var i = 0; i < pattern.Length; i++)
            {
                var c = pattern[i];
                if (c == '*')
                {
                    var isDouble = i + 1 < pattern.Length && pattern[i + 1] == '*';
                    if (!isDouble)
                    {
                        regex.Append("[^/]*");
                    }
                    else if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                    {
                        // "**/" matches zero or more whole folders.
                        regex.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        regex.Append(".*");
                        i += 1;
                    }
                }
                else if (c == '?')
                {
                    regex.Append("[^/]");
                }
                else
                {
                    regex.Append(Regex.Escape(c.ToString()));
                }
            }

            regex.Append('$');
            return new Regex(regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
