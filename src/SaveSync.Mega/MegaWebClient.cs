using CG.Web.MegaApiClient;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;

namespace SaveSync.Mega
{
    /// <summary>
    /// MegaApiClient's web client with separate timeouts for API calls and transfers, and an optional trace line per
    /// request: the API command names, time and response size. Never request bodies, URLs' query strings or secrets.
    /// </summary>
    internal sealed class MegaWebClient : IWebClient
    {
        // API answers are small: give up on a stuck one quickly. A transfer request carries up to 1 MB, and the
        // spike saw storage servers as slow as 60 KB/s, so it gets far longer.
        private const int ApiTimeoutMs = 20000;
        private const int TransferTimeoutMs = 120000;

        private readonly WebClient api;
        private readonly WebClient transfer;
        private readonly Action<string> trace;

        public MegaWebClient(ProductInfoHeaderValue userAgent, Action<string> trace)
        {
            api = new WebClient(ApiTimeoutMs, userAgent);
            transfer = new WebClient(TransferTimeoutMs, userAgent);
            this.trace = trace;
        }

        public int BufferSize
        {
            get => transfer.BufferSize;
            set
            {
                api.BufferSize = value;
                transfer.BufferSize = value;
            }
        }

        public string PostRequestJson(Uri url, string jsonData) => Json(jsonData, () => api.PostRequestJson(url, jsonData));

        public string PostRequestJson(Uri url, string jsonData, string hashcash) => Json(jsonData, () => api.PostRequestJson(url, jsonData, hashcash));

        public string PostRequestRaw(Uri url, Stream dataStream)
        {
            var length = dataStream.CanSeek ? dataStream.Length - dataStream.Position : -1;
            return Run($"upload {(length >= 0 ? length / 1024 + " KB" : "")} to {url.Host}", () => transfer.PostRequestRaw(url, dataStream), _ => "done");
        }

        public Stream PostRequestRawAsStream(Uri url, Stream dataStream) => Run($"post to {url.Host}", () => transfer.PostRequestRawAsStream(url, dataStream), _ => "answered");

        public Stream GetRequestRaw(Uri url) => Run($"download from {url.Host}", () => transfer.GetRequestRaw(url), _ => "started");

        private string Json(string jsonData, Func<string> send)
        {
            if (trace == null)
            {
                return send();
            }

            string commands;
            try
            {
                commands = string.Join("+", JArray.Parse(jsonData).Select(c => (string)c["a"] ?? "?"));
            }
            catch (JsonException)
            {
                commands = "?";
            }

            return Run($"api {commands}", send, response =>
            {
                var trimmed = response?.Trim() ?? string.Empty;
                return trimmed.Length < 12 && trimmed.Contains("-") ? "error " + trimmed : $"{trimmed.Length / 1024.0:0.0} KB";
            });
        }

        private T Run<T>(string what, Func<T> send, Func<T, string> describe)
        {
            if (trace == null)
            {
                return send();
            }

            var watch = Stopwatch.StartNew();
            try
            {
                var result = send();
                trace($"MEGA: {what} → {describe(result)} in {watch.ElapsedMilliseconds} ms");
                return result;
            }
            catch (Exception e)
            {
                trace($"MEGA: {what} failed after {watch.ElapsedMilliseconds} ms: {e.GetType().Name}: {e.Message}");
                throw;
            }
        }
    }
}
