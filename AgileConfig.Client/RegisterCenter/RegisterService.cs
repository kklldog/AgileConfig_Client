using AgileConfig.Client.RegisterCenter.Heartbeats;
using AgileConfig.Client.Utils;
using Microsoft.Extensions.Logging;
using System;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AgileConfig.Client.RegisterCenter
{
    public interface IRegisterService
    {
        bool Registered { get; }
        string UniqueId { get; }

        Task RegisterAsync();
        Task UnRegisterAsync();
    }

    public class RegisterService : IRegisterService
    {
        private IConfigClient _configClient;
        private ILogger _logger;
        private ILoggerFactory _loggerFactory;
        private string _uniqueId = "";
        private CancellationTokenSource _cancellationTokenSource;

        public RegisterService(IConfigClient client, ILoggerFactory loggerFactory)
        {
            _configClient = client;
            _loggerFactory = loggerFactory;
            _logger = _loggerFactory.CreateLogger<RegisterService>();

        }

        public string UniqueId
        {
            get
            {
                return _uniqueId;
            }
        }

        private ConfigClientOptions _options
        {
            get
            {
                return _configClient.Options;
            }
        }

        // Indicates whether the registration succeeded.
        public bool Registered { get; private set; }


        public async Task RegisterAsync()
        {
            var regInfo = _options?.RegisterInfo;
            if (regInfo == null)
            {
                _logger?.LogInformation("NO ServiceRegisterInfo STOP register .");

                return;
            }

            //post registerinfo to server
            await TryRegisterAsync();
        }

        public async Task UnRegisterAsync()
        {
            if (_cancellationTokenSource != null)
            {
                _logger.LogInformation("CANCEL register longtime task .");
                _cancellationTokenSource.Cancel();
            }

            if (!Registered || string.IsNullOrEmpty(_uniqueId))
            {
                _logger.LogInformation("NO service UNIQUEID so do nothing .");

                return;
            }

            var random = new RandomServers(_options.Nodes);
            while (!random.IsComplete)
            {   // Attempt removal on each node in random order.
                var host = random.Next();
                try
                {
                    var api = await _options.ClientApis.GetAsync(host, _options).ConfigureAwait(false);
                    var resp = await api.UnregisterAsync(_options, _uniqueId).ConfigureAwait(false);
                    var content = resp.Content;
                    _logger.LogInformation($"UNREGISTER service info from server:{host} then server response result:{content} status:{resp.StatusCode}");

                    if (api.IsV2
                        ? resp.StatusCode == HttpStatusCode.NoContent || resp.StatusCode == HttpStatusCode.NotFound
                        : resp.StatusCode == HttpStatusCode.OK)
                    {
                        _uniqueId = api.IsV2 ? "" : JsonSerializer.Deserialize<RegisterResult>(content, MsJsonSerializerOption.Default).uniqueId;
                        Registered = false;

                        _logger.LogInformation($"UNREGISTER service info to server {host} success , uniqueId:{_uniqueId} serviceId:{_options.RegisterInfo.ServiceId} serviceName:{_options.RegisterInfo.ServiceName}");
                        return;
                    }
                }
                catch (System.Exception ex)
                {
                    _logger?.LogError(ex, $"try to UNREGISTER service info failed . uniqueId:{_uniqueId} server:{host} , serviceId:{_options.RegisterInfo.ServiceId} serviceName:{_options.RegisterInfo.ServiceName}");
                }
            }

        }

        private Task TryRegisterAsync()
        {
            if (_cancellationTokenSource != null)
            {
                _cancellationTokenSource.Cancel();
            }
            _cancellationTokenSource = new CancellationTokenSource();
            var token = _cancellationTokenSource.Token;

            Task.Factory.StartNew(async () =>
            {
                var data = JsonSerializer.SerializeToUtf8Bytes(_options.RegisterInfo);

                while (!token.IsCancellationRequested)
                {
                    if (!Registered)
                    {
                        var random = new RandomServers(_options.Nodes);
                        while (!random.IsComplete)
                        {   // Attempt registration on each node in random order.
                            var host = random.Next();
                            try
                            {
                                var api = await _options.ClientApis.GetAsync(host, _options).ConfigureAwait(false);
                                var resp = await api.RegisterAsync(_options, data).ConfigureAwait(false);
                                var content = resp.Content;
                                _logger.LogInformation($"REGISTER service info to server:{host} then server response result:{content} status:{resp.StatusCode}");

                                if (resp.StatusCode == HttpStatusCode.OK || (api.IsV2 && resp.StatusCode == HttpStatusCode.Created))
                                {
                                    var result = JsonSerializer.Deserialize<RegisterResult>(content, MsJsonSerializerOption.Default);
                                    var id = api.IsV2 ? result?.id : result?.uniqueId;
                                    if (string.IsNullOrEmpty(id))
                                        throw new FormatException("Registration response did not contain an instance ID.");
                                    _uniqueId = id;
                                    Registered = true;

                                    _logger.LogInformation($"REGISTER service info to server {host} success , uniqueId:{_uniqueId} serviceId:{_options.RegisterInfo.ServiceId} serviceName:{_options.RegisterInfo.ServiceName}");
                                    break;
                                }
                            }
                            catch (System.Exception ex)
                            {
                                _logger?.LogError(ex, $"try to REGISTER service info failed . uniqueId:{_uniqueId} server:{host} , serviceId:{_options.RegisterInfo.ServiceId} serviceName:{_options.RegisterInfo.ServiceName}");
                            }
                        }
                    }
                    else
                    {
                        break;
                    }
                    await Task.Delay(_options.RegisterInfo.ReregisterInterval * 1000);
                }
            }, TaskCreationOptions.LongRunning).ConfigureAwait(false);

            return Task.CompletedTask;
        }

        class RegisterResult
        {
            public string id { get; set; }
            public string uniqueId { get; set; }
        }
    }
}
