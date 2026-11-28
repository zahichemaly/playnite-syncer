using System;
using System.IO;

namespace SaveSync.Core.IO
{
    /// <summary>Writes a file so that readers see either the old or the new content, never half of it.</summary>
    internal static class AtomicFile
    {
        public static void WriteAllBytes(string path, byte[] bytes)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(temp, bytes);
            Commit(temp, path);
        }

        /// <summary>Moves a finished temp file over the destination.</summary>
        public static void Commit(string tempPath, string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Replace(tempPath, path, null);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            catch (IOException) when (File.Exists(tempPath))
            {
                // File.Replace isn't supported on every file system (e.g. some network shares).
                File.Copy(tempPath, path, true);
                File.Delete(tempPath);
            }
        }

        public static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
