using AgileConfig.Client.Utils;
using AgileConfig.Protocol;
using Microsoft.Extensions.Logging;
using System;
using System.Text.Json;
using System.Threading.Tasks;

namespace AgileConfig.Client.RegisterCenter.Heartbeats
{
    class HttpChannel : IChannel
    {
        private ConfigClientOptions _options;
        private ILogger _logger;

        public HttpChannel(ConfigClientOptions options, ILogger logger)
        {
            _options = options;
            _logger = logger;
        }
        public async Task SendAsync(string serviceUniqueId)
        {
            var random = new RandomServers(_options.Nodes);
            while (!random.IsComplete)
            {   // Try removing one random node at a time.
                var host = random.Next();
                try
                {
                    var api = await _options.ClientApis.GetAsync(host, _options).ConfigureAwait(false);
                    var resp = await api.HeartbeatAsync(_options, serviceUniqueId).ConfigureAwait(false);

                    if (resp.StatusCode == System.Net.HttpStatusCode.OK)
                    {
                        _logger.LogTrace($"HttpChannel sent a heartbeat to {host}.");

                        var content = resp.Content;
                        if (api.IsV2)
                        {
                            var heartbeat = JsonSerializer.Deserialize<HeartbeatResult>(content, MsJsonSerializerOption.Default);
                            if (heartbeat?.ServicesVersion == null)
                                throw new FormatException("Heartbeat response did not contain servicesVersion.");
                            content = JsonSerializer.Serialize(new ActionMessage
                            {
                                Module = ActionModule.RegisterCenter,
                                Action = ActionConst.Ping,
                                Data = heartbeat.ServicesVersion
                            });
                        }
                        MessageCenter.Receive(content);
                    }
                    else
                    {
                        _logger.LogTrace($"HttpChannel heartbeat to {host} failed, status code {resp.StatusCode}.");
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, $"HttpChannel heartbeat to {host} failed.");
                }
            }
        }

        private sealed class HeartbeatResult
        {
            public string ServicesVersion { get; set; }
        }
    }
}
