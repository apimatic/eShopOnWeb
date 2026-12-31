using System.Collections.Generic;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class BillingConfigurationTest
{
    [TestMethod]
    [DataRow("Maxio:ApiKey", "")]
    [DataRow("Maxio:ProductFamilyHandle", " ")]
    [DataRow("Maxio:BaseUrl", "not-a-url")]
    public void HostRefusesToStartWithBadSettings(string key, string value)
    {
        using var api = new BillingApi(new Dictionary<string, string?> { [key] = value });

        var exception = Assert.ThrowsException<OptionsValidationException>(() => api.AnonymousClient());

        StringAssert.Contains(exception.Message, key);
    }
}
