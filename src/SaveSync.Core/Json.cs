using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System.Text;

namespace SaveSync.Core
{
    /// <summary>JSON settings for every file Save Sync writes (game.json, state.json, local state, manifests).</summary>
    public static class Json
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static readonly JsonSerializerSettings Settings = new JsonSerializerSettings
        {
            ContractResolver = new CamelCasePropertyNamesContractResolver(),
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Ignore,
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            MissingMemberHandling = MissingMemberHandling.Ignore,
            // Replace (not append to) lists that a constructor pre-fills, e.g. default include globs.
            ObjectCreationHandling = ObjectCreationHandling.Replace,
        };

        public static string Serialize(object value) => JsonConvert.SerializeObject(value, Settings);

        public static T Deserialize<T>(string json) => JsonConvert.DeserializeObject<T>(json, Settings);

        public static byte[] ToBytes(object value) => Utf8NoBom.GetBytes(Serialize(value));

        public static T FromBytes<T>(byte[] bytes) => Deserialize<T>(Encoding.UTF8.GetString(bytes).TrimStart('﻿'));
    }
}
