using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AgileConfig.Client.Utils
{
    /// <summary>
    /// Remembers whether the server selected the v2 subprotocol in the latest /ws handshake. The nodes of one deployment
    /// run the same version, so the result applies to every node. Until a handshake has completed, the 1.x endpoints are
    /// used, which every server version keeps.
    /// </summary>
    internal sealed class ClientApiResolver
    {
        private readonly IHttpTransport _transport;
        private volatile bool _v2;

        public ClientApiResolver(IHttpTransport transport)
        {
            _transport = transport;
        }

        public void Record(string selectedSubProtocol)
        {
            _v2 = selectedSubProtocol == ClientApi.SubProtocol;
        }

        public ClientApi Get(string node) => new ClientApi(node.TrimEnd('/') + "/", _v2, _transport);
    }

    internal sealed class ClientApi
    {
        internal const string SubProtocol = "agileconfig.v2";
        private const string V2Instances = "api/v2/service-instances";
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
