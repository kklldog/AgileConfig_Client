using AgileConfig.Client.Utils;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace AgileConfig.Client.Tests
{
    [TestClass]
    public class BasicAuthorizationTests
    {
        [TestMethod]
        public void Headers_ContainBasicAuthorizationOfAppIdAndSecret()
        {
            var headers = BasicAuthorization.Headers(new ConfigClientOptions { AppId = "应用", Secret = "s:1" });

            Assert.AreEqual(1, headers.Count);
            // base64(UTF-8("应用:s:1"))
            Assert.AreEqual("Basic 5bqU55SoOnM6MQ==", headers["Authorization"]);
        }
    }
}
