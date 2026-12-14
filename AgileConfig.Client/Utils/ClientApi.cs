using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AgileConfig.Client.Utils
{
    internal sealed class ClientApiResolver
    {
        private readonly IHttpTransport _transport;
        private readonly ConcurrentDictionary<string, (ClientApi Api, DateTime Until)> _nodes =
            new ConcurrentDictionary<string, (ClientApi, DateTime)>();

        public ClientApiResolver(IHttpTransport transport)
        {
            _transport = transport;
        }

        public async Task<ClientApi> GetAsync(string node, ConfigClientOptions options, int? timeout = null,
            bool configRead = false)
        {
            var root = node.TrimEnd('/') + "/";
            if (_nodes.TryGetValue(root, out var cached) && cached.Until > DateTime.UtcNow)
                return cached.Api;

            var info = await _transport.SendAsync(HttpMethod.Get, root + "home/sys", null, null, timeout, null,
                CancellationToken.None).ConfigureAwait(false);
            Version version = null;
            if (info.StatusCode == HttpStatusCode.OK)
            {
                // A reverse proxy can serve its login page for an unavailable admin route.
                if (info.GetHeader("Content-Type")?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) != true)
                {
                    var sys = JsonSerializer.Deserialize<ServerInfo>(info.Content, MsJsonSerializerOption.Default);
                    Version.TryParse(sys?.AppVer, out version);
                }
            }
            else if (info.StatusCode != HttpStatusCode.NotFound && info.StatusCode != HttpStatusCode.Forbidden &&
                     info.StatusCode != HttpStatusCode.MethodNotAllowed && info.StatusCode != HttpStatusCode.Unauthorized &&
                     info.StatusCode != HttpStatusCode.ServiceUnavailable)
            {
                throw new HttpRequestException($"Server version request at {root} returned HTTP {(int)info.StatusCode}.");
            }

            var v2 = version?.Major >= 2;
            if (version == null)
            {
                var detected = await ProbeRegistryAsync(root, options, timeout).ConfigureAwait(false);
                if (!detected.HasValue)
                {
                    // A service node may have a configuration snapshot before its registry replica is ready.
                    // Allow the read without guessing a protocol for writes or caching an outage.
                    if (configRead) return new ClientApi(root, true, _transport);
                    throw new HttpRequestException($"Client API probe at {root} returned HTTP 503.");
                }
                v2 = detected.Value;
            }

            var api = new ClientApi(root, v2, _transport);
            _nodes[root] = (api, DateTime.UtcNow.AddMinutes(5));
            return api;
        }

        private async Task<bool?> ProbeRegistryAsync(string root, ConfigClientOptions options, int? timeout)
        {
            // Dedicated client ports do not expose home/sys. Probe a collection, never a write or an instance.
            var headers = BasicAuthorization.Headers(options);
            headers.Add("If-None-Match", "*");
            var probe = await _transport.SendAsync(HttpMethod.Get, root + ClientApi.V2Instances, headers, null,
                timeout, null, CancellationToken.None).ConfigureAwait(false);
            switch (probe.StatusCode)
            {
                case HttpStatusCode.NotModified: return true;
                case HttpStatusCode.OK:
                    ValidateServiceList(probe);
                    return !string.IsNullOrEmpty(probe.GetHeader("ETag"));
                case HttpStatusCode.NotFound:
                case HttpStatusCode.MethodNotAllowed: return false;
                case HttpStatusCode.ServiceUnavailable: return null;
                case HttpStatusCode.Forbidden:
                    // Some 1.x releases expose an admin-only v2 list. Confirm the legacy client API accepts
                    // these credentials before selecting it; a forbidden business request is never replayed.
                    var legacy = await _transport.SendAsync(HttpMethod.Get, root + "api/registercenter/services",
                        BasicAuthorization.Headers(options), null, timeout, null, CancellationToken.None).ConfigureAwait(false);
                    if (legacy.StatusCode == HttpStatusCode.OK)
                    {
                        ValidateServiceList(legacy);
                        return false;
                    }
                    break;
            }
            throw new HttpRequestException($"Client API probe at {root} returned HTTP {(int)probe.StatusCode}.");
        }

        private static void ValidateServiceList(HttpResult result)
        {
            using (var list = JsonDocument.Parse(result.Content))
            {
                if (list.RootElement.ValueKind != JsonValueKind.Array)
                    throw new FormatException("Expected a service list when probing the client API.");
            }
        }

        private sealed class ServerInfo
        {
            public string AppVer { get; set; }
        }
    }

    internal sealed class ClientApi
    {
        internal const string V2Instances = "api/v2/service-instances";
        private readonly string _root;
        private readonly IHttpTransport _transport;

        public ClientApi(string root, bool v2, IHttpTransport transport)
        {
            _root = root;
            IsV2 = v2;
            _transport = transport;
        }

        public bool IsV2 { get; }
        private string Instances => IsV2 ? V2Instances : "api/registercenter";

        public Task<HttpResult> GetConfigsAsync(ConfigClientOptions options, int timeout)
        {
            var appId = Uri.EscapeDataString(options.AppId);
            var env = Uri.EscapeDataString(options.ENV ?? "");
            var path = IsV2
                ? $"api/v2/applications/{appId}/environments/{(env.Length == 0 ? "DEV" : env)}/published-configurations"
                : $"api/config/app/{appId}?env={env}";
            var headers = BasicAuthorization.Headers(options);
            headers.Add("appid", System.Web.HttpUtility.UrlEncode(options.AppId));
            return SendAsync(HttpMethod.Get, path, headers, timeout: timeout);
        }

        public Task<HttpResult> GetServicesAsync(ConfigClientOptions options) =>
            SendAsync(HttpMethod.Get, IsV2 ? Instances : Instances + "/services", BasicAuthorization.Headers(options));

        public Task<HttpResult> RegisterAsync(ConfigClientOptions options, byte[] body) =>
            SendAsync(HttpMethod.Post, Instances, BasicAuthorization.Headers(options), body);

        public Task<HttpResult> UnregisterAsync(ConfigClientOptions options, string id) =>
            SendAsync(HttpMethod.Delete, Instances + "/" + Uri.EscapeDataString(id), BasicAuthorization.Headers(options),
                IsV2 ? null : JsonSerializer.SerializeToUtf8Bytes(new
                {
                    serviceId = options.RegisterInfo.ServiceId,
                    serviceName = options.RegisterInfo.ServiceName
                }));

        public Task<HttpResult> HeartbeatAsync(ConfigClientOptions options, string id) =>
            SendAsync(IsV2 ? HttpMethod.Put : HttpMethod.Post,
                IsV2 ? $"{Instances}/{Uri.EscapeDataString(id)}/heartbeat" : Instances + "/heartbeat",
                BasicAuthorization.Headers(options), IsV2 ? null : JsonSerializer.SerializeToUtf8Bytes(new { uniqueId = id }));

        private Task<HttpResult> SendAsync(HttpMethod method, string path, Dictionary<string, string> headers,
            byte[] body = null, int? timeout = null) =>
            _transport.SendAsync(method, _root + path, headers, body, timeout, body == null ? null : "application/json",
                CancellationToken.None);
    }
}
