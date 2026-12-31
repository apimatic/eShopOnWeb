using System.Linq;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTest
{
    [DataTestMethod]
    [DataRow("key", "site", "family", null, null)]
    [DataRow("key", null, "family", "https://billing.example.com", null)]
    [DataRow(" ", "site", "family", null, "Maxio:ApiKey")]
    [DataRow("key", "site", "", null, "Maxio:ProductFamilyHandle")]
    [DataRow("key", null, "family", " ", "Maxio:Subdomain")]
    [DataRow("key", "site", "family", "billing.example.com", "Maxio:BaseUrl")]
    public void NamesTheSettingThatIsMissingOrWrong(string? apiKey, string? subdomain, string? family, string? baseUrl, string? invalidKey)
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = apiKey,
            Subdomain = subdomain,
            ProductFamilyHandle = family,
            BaseUrl = baseUrl
        });

        Assert.AreEqual(invalidKey is null, result.Succeeded);
        if (invalidKey is not null)
        {
            StringAssert.StartsWith(result.Failures!.Single(), invalidKey + " ");
        }
    }
}
