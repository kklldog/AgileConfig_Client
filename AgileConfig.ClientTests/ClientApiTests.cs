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
        private const string ProbeUrl = Root + "api/v2/service-instances";

        [DataTestMethod]
        [DataRow(HttpStatusCode.NotFound, "api/config/app/app%20id?env=", "publish-time-line-id")]
        [DataRow(HttpStatusCode.OK, "api/v2/applications/app%20id/environments/DEV/published-configurations", "X-Publish-Timeline-Id")]
        public async Task LoadUsesProbedApiAndReadsTimeline(HttpStatusCode probeStatus, string path, string timelineHeader)
        {
            var requests = new List<string>();
            var options = Options((method, url, headers, body) =>
            {
                requests.Add(url);
                if (url == ProbeUrl)
                    return Response(probeStatus);
                Assert.AreEqual(HttpMethod.Get, method);
                Assert.AreEqual("app+id", headers["appid"]);
                Assert.AreEqual(BasicAuthorization.Create("app id", "secret"), headers["Authorization"]);
                return new HttpResult(HttpStatusCode.OK, "[{\"group\":\"group\",\"key\":\"key\",\"value\":\"value\"}]",
                    new Dictionary<string, string> { { timelineHeader, "timeline-1" } });
            });
            var client = new ConfigClient(options);

            Assert.IsTrue(await client.Load());
            Assert.IsTrue(await client.Load());
            Assert.AreEqual("value", client["group:key"]);
            Assert.AreEqual("timeline-1", client.CurrentPublishTimeLineId);
            CollectionAssert.AreEqual(new[] { ProbeUrl, Root + path, Root + path }, requests);
        }

        [TestMethod]
        public async Task NegotiatesIndependentlyForLegacyAndClientOnlyNodes()
        {
            var options = Options((method, url, headers, body) =>
            {
                if (url == ProbeUrl) return Response(HttpStatusCode.NotFound);
                Assert.AreEqual("http://client/api/v2/service-instances", url);
                Assert.AreEqual(HttpMethod.Get, method);
                Assert.AreEqual("*", headers["If-None-Match"]);
                Assert.AreEqual(BasicAuthorization.Create("app id", "secret"), headers["Authorization"]);
                return Response(HttpStatusCode.NotModified);
            });

            Assert.IsFalse((await options.ClientApis.GetAsync(Root, options)).IsV2);
            Assert.IsTrue((await options.ClientApis.GetAsync("http://client", options)).IsV2);
            Assert.IsFalse((await options.ClientApis.GetAsync(Root.TrimEnd('/'), options)).IsV2);
        }

        [TestMethod]
        public async Task ConfigSnapshotRemainsReadableWhenRegistryIsUnavailable()
        {
            var requests = new List<string>();
            var options = Options((method, url, headers, body) =>
            {
                requests.Add(url);
                return url.EndsWith("published-configurations")
                    ? Response(HttpStatusCode.OK, "[{\"key\":\"k\",\"value\":\"snapshot\"}]")
                    : Response(HttpStatusCode.ServiceUnavailable);
            });
            options.ENV = "staging";
            var client = new ConfigClient(options);

            Assert.IsTrue(await client.Load());
            Assert.AreEqual("snapshot", client["k"]);
            CollectionAssert.AreEqual(new[]
            {
                ProbeUrl, Root + "api/v2/applications/app%20id/environments/STAGING/published-configurations"
            }, requests);
        }

        [TestMethod]
        public async Task MissingConfigurationOnKnownV2NodeDoesNotRetryV1()
        {
            var requests = new List<string>();
            var options = Options((method, url, headers, body) =>
            {
                requests.Add(url);
                return Response(url == ProbeUrl ? HttpStatusCode.NotModified : HttpStatusCode.NotFound);
            });
            var client = new ConfigClient(options);

            Assert.IsFalse(await client.Load());
            CollectionAssert.AreEqual(new[]
            {
                ProbeUrl, Root + "api/v2/applications/app%20id/environments/DEV/published-configurations"
            }, requests);
        }

        [DataTestMethod]
        [DataRow(HttpStatusCode.Forbidden)]
        [DataRow(HttpStatusCode.MethodNotAllowed)]
        [DataRow(HttpStatusCode.ServiceUnavailable)]
        public async Task Non404ErrorsUseV2WithoutCaching(HttpStatusCode status)
        {
            var probeStatus = status;
            var options = Options((method, url, headers, body) =>
            {
                Assert.AreEqual(ProbeUrl, url);
                return Response(probeStatus);
            });

            Assert.IsTrue((await options.ClientApis.GetAsync(Root, options)).IsV2);
            probeStatus = HttpStatusCode.NotFound;
            Assert.IsFalse((await options.ClientApis.GetAsync(Root, options)).IsV2);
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
                if (method == HttpMethod.Get && url == ProbeUrl && headers.ContainsKey("If-None-Match"))
                    return Response(v2 ? HttpStatusCode.NotModified : HttpStatusCode.NotFound);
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
                var api = await options.ClientApis.GetAsync(Root, options);
                await api.GetServicesAsync(options);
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
            CollectionAssert.AreEqual(new[]
            {
                "GET " + ProbeUrl, "POST " + collection,
                "GET " + collection + (v2 ? "" : "/services"),
                (v2 ? "PUT " + collection + "/inst" : "POST " + collection) + "/heartbeat",
                "DELETE " + collection + "/inst"
            }, requests);
        }

        private static ConfigClientOptions Options(Func<HttpMethod, string, Dictionary<string, string>, byte[], HttpResult> send) =>
            new ConfigClientOptions
            {
                AppId = "app id", Secret = "secret", Nodes = Root, CacheEnabled = false,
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
    }
}
