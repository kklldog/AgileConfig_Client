using System;
using System.Collections.Generic;
using System.Text;

namespace AgileConfig.Client.Utils
{
    /// <summary>
    /// HTTP Basic authentication with the appId and secret of the application.
    /// </summary>
    internal static class BasicAuthorization
    {
        public const string HeaderName = "Authorization";

        public static string Create(string appId, string secret)
        {
            var data = Encoding.UTF8.GetBytes($"{appId}:{secret}");
            return "Basic " + Convert.ToBase64String(data);
        }

        public static Dictionary<string, string> Headers(ConfigClientOptions options)
        {
            return new Dictionary<string, string>
            {
                { HeaderName, Create(options.AppId, options.Secret) }
            };
        }
    }
}
