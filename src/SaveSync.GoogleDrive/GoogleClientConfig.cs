using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.IO;

namespace SaveSync.GoogleDrive
{
    /// <summary>
    /// The app's Google OAuth client, read from the JSON file the Cloud console downloads
    /// ("Desktop app" client type). It ships next to the plugin DLL. It identifies the app,
    /// not a user: each user still signs in with their own Google account.
    /// </summary>
    public sealed class GoogleClientConfig
    {
        public const string FileName = "google-client.json";

        private GoogleClientConfig(string clientId, string clientSecret, string projectId)
        {
            ClientId = clientId;
            ClientSecret = clientSecret;
            ProjectId = projectId;
        }

        public string ClientId { get; }
        public string ClientSecret { get; }
        public string ProjectId { get; }

        /// <summary>Path of the client file inside the plugin's install folder.</summary>
        public static string DefaultPath =>
            Path.Combine(Path.GetDirectoryName(typeof(GoogleClientConfig).Assembly.Location) ?? string.Empty, FileName);

        public static GoogleClientConfig Load(string path)
        {
            if (!File.Exists(path))
            {
                throw new GoogleAuthException(
                    $"{FileName} is missing next to SaveSync.dll ({path}). Download the Desktop app OAuth client JSON from the Google Cloud console and rebuild.");
            }

            JObject root;
            try
            {
                root = JObject.Parse(File.ReadAllText(path));
            }
            catch (JsonException e)
            {
                throw new GoogleAuthException($"{FileName} isn't valid JSON: {e.Message}");
            }

            if (root["installed"] is JObject installed)
            {
                var clientId = (string)installed["client_id"];
                var clientSecret = (string)installed["client_secret"];
                if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                {
                    throw new GoogleAuthException($"{FileName} has no client_id or client_secret.");
                }

                return new GoogleClientConfig(clientId.Trim(), clientSecret.Trim(), (string)installed["project_id"]);
            }

            if (root["web"] != null)
            {
                throw new GoogleAuthException(
                    $"{FileName} is for a 'Web application' client. Create a 'Desktop app' client in the Google Cloud console instead.");
            }

            throw new GoogleAuthException($"{FileName} isn't an OAuth client file from the Google Cloud console (no 'installed' section).");
        }

        /// <summary>One-line status for the settings page; never throws.</summary>
        public static string Describe(string path)
        {
            try
            {
                var config = Load(path);
                return $"Google client: loaded from {FileName} (project {config.ProjectId ?? "unknown"}).";
            }
            catch (Exception e)
            {
                return "Google client: " + e.Message;
            }
        }
    }
}
