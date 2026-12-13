using AgileConfig.Client.RegisterCenter.Heartbeats;
using AgileConfig.Client.Utils;
using Microsoft.Extensions.Logging;
using System.Text;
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

            var json = JsonSerializer.Serialize(new
            {
                serviceId = _options.RegisterInfo.ServiceId,
                serviceName = _options.RegisterInfo.ServiceName
            });
            var data = Encoding.UTF8.GetBytes(json);
            var random = new RandomServers(_options.Nodes);
            while (!random.IsComplete)
            {   // Attempt removal on each node in random order.
                var host = random.Next();
                var postUrl = host + (host.EndsWith("/") ? "" : "/") + $"api/registercenter/{_uniqueId}";
                try
                {
                    var resp = await HttpUtil.DeleteAsync(postUrl, BasicAuthorization.Headers(_options), data, null, "application/json").ConfigureAwait(false);
                    var content = resp.Content;
                    _logger.LogInformation($"UNREGISTER service info from server:{host} then server response result:{content} status:{resp.StatusCode}");

                    if (resp.StatusCode == System.Net.HttpStatusCode.OK)
                    {
                        Registered = false;
                        _uniqueId = JsonSerializer.Deserialize<RegisterResult>(content, MsJsonSerializerOption.Default).uniqueId;

                        _logger.LogInformation($"UNREGISTER service info to server {host} success , uniqueId:{_uniqueId} serviceId:{_options.RegisterInfo.ServiceId} serviceName:{_options.RegisterInfo.ServiceName}");
                        return;
                    }
                }
                catch (System.Exception ex)
                {
                    _logger?.LogError(ex, $"try to UNREGISTER service info failed . uniqueId:{_uniqueId} url:{postUrl} , serviceId:{_options.RegisterInfo.ServiceId} serviceName:{_options.RegisterInfo.ServiceName}");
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
                var json = JsonSerializer.Serialize(_options.RegisterInfo);
                var data = Encoding.UTF8.GetBytes(json);

                while (!token.IsCancellationRequested)
                {
                    if (!Registered)
                    {
                        var random = new RandomServers(_options.Nodes);
                        while (!random.IsComplete)
                        {   // Attempt registration on each node in random order.
                            var host = random.Next();
                            var postUrl = host + (host.EndsWith("/") ? "" : "/") + $"api/registercenter";
                            try
                            {
                                var resp = await HttpUtil.PostAsync(postUrl, BasicAuthorization.Headers(_options), data, null, "application/json").ConfigureAwait(false);
                                var content = resp.Content;
                                _logger.LogInformation($"REGISTER service info to server:{host} then server response result:{content} status:{resp.StatusCode}");

                                if (resp.StatusCode == System.Net.HttpStatusCode.OK)
                                {
                                    Registered = true;
                                    _uniqueId = JsonSerializer.Deserialize<RegisterResult>(content, MsJsonSerializerOption.Default).uniqueId;

                                    _logger.LogInformation($"REGISTER service info to server {host} success , uniqueId:{_uniqueId} serviceId:{_options.RegisterInfo.ServiceId} serviceName:{_options.RegisterInfo.ServiceName}");
                                    break;
                                }
                            }
                            catch (System.Exception ex)
                            {
                                _logger?.LogError(ex, $"try to REGISTER service info failed . uniqueId:{_uniqueId} url:{postUrl} , serviceId:{_options.RegisterInfo.ServiceId} serviceName:{_options.RegisterInfo.ServiceName}");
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
            public string uniqueId { get; set; }
        }
    }
}
