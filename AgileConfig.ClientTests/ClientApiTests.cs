using AgileConfig.Client.RegisterCenter;
using AgileConfig.Client.RegisterCenter.Heartbeats;
using AgileConfig.Client.Utils;
using AgileConfig.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AgileConfig.Client.Tests
{
    [TestClass]
    public class ClientApiTests
    {
        private const string Root = "http://localhost/base/";
        // The subprotocol token the AgileConfig server selects (docs/api-v2.md, "Adapting the client SDK"). Spelled out
        // here so that changing the SDK constant does not silently drift from the server.
        private const string ServerSubProtocol = "agileconfig.v2";
        private const string V1ConfigPath = "api/config/app/app%20id?env=";
        private const string V2ConfigPath = "api/v2/applications/app%20id/environments/DEV/published-configurations";

        [DataTestMethod]
        [DataRow(true, V2ConfigPath, "X-Publish-Timeline-Id")]
        [DataRow(false, V1ConfigPath, "publish-time-line-id")]
        public async Task HandshakeResultSelectsTheApiOfTheConnectedNode(bool selected, string path, string timelineHeader)
        {
            using (var server = new WebSocketServer(selected ? ServerSubProtocol : null))
            {
                var requests = new List<string>();
                var options = Options((method, url, headers, body) =>
                {
                    requests.Add(url);
                    return new HttpResult(HttpStatusCode.OK, "[{\"group\":\"group\",\"key\":\"key\",\"value\":\"value\"}]",
                        new Dictionary<string, string> { { timelineHeader, "timeline-1" } });
                }, server.Node);
                var client = new ConfigClient(options);
                try
                {
                    Assert.IsTrue(await client.ConnectAsync());

                    Assert.AreEqual(ServerSubProtocol, server.OfferedProtocols);
                    Assert.AreEqual(selected ? ServerSubProtocol : "", client.WebSocket.SubProtocol ?? "");
                    // No probe request: the first HTTP request already uses the negotiated API.
                    CollectionAssert.AreEqual(new[] { server.Node + "/" + path }, requests);
                    Assert.AreEqual("value", client["group:key"]);
                    Assert.AreEqual("timeline-1", client.CurrentPublishTimeLineId);
                }
                finally
                {
                    try
                    {
                        await client.DisconnectAsync();
                    }
                    catch (WebSocketException)
                    {
                        // The Windows HttpListener server rejects the SDK's empty close status; only teardown is affected.
                    }
                }
            }
        }

        [TestMethod]
        public async Task WithoutAHandshakeUsesV1()
        {
            var requests = new List<string>();
            var options = Options((method, url, headers, body) =>
            {
                requests.Add(url);
                return Response(HttpStatusCode.OK, "[]");
            });

            Assert.IsTrue(await new ConfigClient(options).Load());
            CollectionAssert.AreEqual(new[] { Root + V1ConfigPath }, requests);
        }

        [TestMethod]
        public void HandshakeResultAppliesToEveryNodeAndIsUpdatedOnReconnect()
        {
            var resolver = new ClientApiResolver(null);
            Assert.IsFalse(resolver.Get("http://a:5000").IsV2);

            resolver.Record(ServerSubProtocol);
            Assert.IsTrue(resolver.Get("http://a:5000").IsV2);
            Assert.IsTrue(resolver.Get("http://b:5000/").IsV2);

            resolver.Record(null);
            Assert.IsFalse(resolver.Get("http://a:5000").IsV2);
            resolver.Record(ServerSubProtocol);
            resolver.Record("");
            Assert.IsFalse(resolver.Get("http://b:5000").IsV2);
            resolver.Record(ServerSubProtocol);
            resolver.Record("agileconfig.v3");
            Assert.IsFalse(resolver.Get("http://a:5000").IsV2);
        }

        [TestMethod]
        public async Task MissingConfigurationOnV2NodeDoesNotRetryV1()
        {
            var requests = new List<string>();
            var options = Options((method, url, headers, body) =>
            {
                requests.Add(url);
                return Response(HttpStatusCode.NotFound);
            });
            options.ClientApis.Record(ServerSubProtocol);

            Assert.IsFalse(await new ConfigClient(options).Load());
            CollectionAssert.AreEqual(new[] { Root + V2ConfigPath }, requests);
        }

        [DataTestMethod]
        [DataRow(false, HttpStatusCode.OK, HttpStatusCode.OK)]
        [DataRow(true, HttpStatusCode.Created, HttpStatusCode.NoContent)]
        [DataRow(true, HttpStatusCode.OK, HttpStatusCode.NotFound)]
        public async Task RegistryLifecycleUsesNegotiatedContract(bool v2, HttpStatusCode registered, HttpStatusCode deleted)
        {
            var collection = Root + (v2 ? "api/v2/service-instances" : "api/registercenter");
            var requests = new List<string>();
            var options = Options((method, url, headers, body) =>
            {
                requests.Add(method + " " + url);
                Assert.AreEqual(BasicAuthorization.Create("app id", "secret"), headers["Authorization"]);
                if (method == HttpMethod.Post && url == collection)
                {
                    var service = JsonSerializer.Deserialize<ServiceRegisterInfo>(Encoding.UTF8.GetString(body));
                    Assert.AreEqual("svc", service.ServiceId);
                    return Response(registered, v2 ? "{\"id\":\"inst\"}" : "{\"uniqueId\":\"inst\"}");
                }
                if (method == HttpMethod.Get) return Response(HttpStatusCode.OK, "[]");
                if (method == HttpMethod.Delete)
                {
                    if (v2) Assert.IsNull(body);
                    else StringAssert.Contains(Encoding.UTF8.GetString(body), "\"serviceId\":\"svc\"");
                    return Response(deleted, v2 ? "" : "{\"uniqueId\":\"inst\"}");
                }
                if (v2) Assert.IsNull(body);
                else Assert.AreEqual("{\"uniqueId\":\"inst\"}", Encoding.UTF8.GetString(body));
                return Response(HttpStatusCode.OK, v2
                    ? "{\"id\":\"inst\",\"servicesVersion\":\"rev\"}"
                    : "{\"module\":\"r\",\"action\":\"ping\",\"data\":\"rev\"}");
            });
            options.ClientApis.Record(v2 ? ServerSubProtocol : null);
            options.RegisterInfo = new ServiceRegisterInfo { ServiceId = "svc", ServiceName = "service" };
            var service = new RegisterService(new ConfigClient(options), NullLoggerFactory.Instance);
            ActionMessage message = null;
            void Receive(string json) => message = JsonSerializer.Deserialize<ActionMessage>(json, MsJsonSerializerOption.Default);
            MessageCenter.Subscribe += Receive;
            try
            {
                await service.RegisterAsync();
                Assert.IsTrue(SpinWait.SpinUntil(() => service.Registered, TimeSpan.FromSeconds(3)));
                Assert.AreEqual("inst", service.UniqueId);
                await options.ClientApis.Get(Root).GetServicesAsync(options);
                await new HttpChannel(options, NullLogger.Instance).SendAsync(service.UniqueId);
                Assert.AreEqual("r", message?.Module);
                Assert.AreEqual("ping", message.Action);
                Assert.AreEqual("rev", message.Data);
            }
            finally
            {
                MessageCenter.Subscribe -= Receive;
                await service.UnRegisterAsync();
            }

            Assert.IsFalse(service.Registered);
            Assert.AreEqual("inst", service.UniqueId);
            CollectionAssert.AreEqual(new[]
            {
                "POST " + collection,
                "GET " + collection + (v2 ? "" : "/services"),
                (v2 ? "PUT " + collection + "/inst" : "POST " + collection) + "/heartbeat",
                "DELETE " + collection + "/inst"
            }, requests);
        }

        private static ConfigClientOptions Options(
            Func<HttpMethod, string, Dictionary<string, string>, byte[], HttpResult> send, string nodes = Root) =>
            new ConfigClientOptions
            {
                AppId = "app id", Secret = "secret", Nodes = nodes, CacheEnabled = false,
                Logger = NullLogger.Instance, ClientApis = new ClientApiResolver(new Transport(send))
            };

        private static HttpResult Response(HttpStatusCode status, string content = "") =>
            new HttpResult(status, content, new Dictionary<string, string>());

        private sealed class Transport : IHttpTransport
        {
            private readonly Func<HttpMethod, string, Dictionary<string, string>, byte[], HttpResult> _send;

            public Transport(Func<HttpMethod, string, Dictionary<string, string>, byte[], HttpResult> send) => _send = send;

            public Task<HttpResult> SendAsync(HttpMethod method, string url, Dictionary<string, string> headers, byte[] body,
                int? timeout, string contentType, CancellationToken cancellationToken) =>
                Task.FromResult(_send(method, url, headers, body));
        }

        /// <summary>
        /// A real WebSocket endpoint that selects the given subprotocol, or none, like the server does.
        /// </summary>
        private sealed class WebSocketServer : IDisposable
        {
            private readonly HttpListener _listener = new HttpListener();

            public WebSocketServer(string selectedSubProtocol)
            {
                var tcp = new TcpListener(IPAddress.Loopback, 0);
                tcp.Start();
                var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
                tcp.Stop();

                Node = $"http://127.0.0.1:{port}";
                _listener.Prefixes.Add(Node + "/");
                _listener.Start();
                Task.Run(async () =>
                {
                    try
                    {
                        var context = await _listener.GetContextAsync();
                        OfferedProtocols = context.Request.Headers["Sec-WebSocket-Protocol"];
                        var socket = (await context.AcceptWebSocketAsync(selectedSubProtocol)).WebSocket;
                        var buffer = new byte[256];
                        while (socket.State == WebSocketState.Open)
                        {
                            var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                            if (received.MessageType == WebSocketMessageType.Close)
                            {
                                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None);
                            }
                        }
                    }
                    catch (Exception)
                    {
                        // The listener is stopped when the test ends.
                    }
                });
            }

            public string Node { get; }

            public string OfferedProtocols { get; private set; }

            public void Dispose() => _listener.Close();
        }
    }
}
