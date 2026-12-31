using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTest
{
    [TestMethod]
    [DataRow("key", "site", "family", "", null)]
    [DataRow("key", "", "family", "https://example.test", null)]
    [DataRow(" ", "site", "family", null, "Maxio:ApiKey")]
    [DataRow("key", "site", null, null, "Maxio:ProductFamilyHandle")]
    [DataRow("key", null, "family", " ", "Maxio:Subdomain")]
    [DataRow("key", "site", "family", "example.test", "Maxio:BaseUrl")]
    public void NamesTheSettingToFix(string? apiKey, string? subdomain, string? family, string? baseUrl, string? expectedInMessage)
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = apiKey,
            Subdomain = subdomain,
            ProductFamilyHandle = family,
            BaseUrl = baseUrl
        });

        Assert.AreEqual(expectedInMessage is null, result.Succeeded);
        if (expectedInMessage is not null)
        {
            StringAssert.Contains(result.FailureMessage, expectedInMessage);
        }
    }

    [TestMethod]
    [DataRow(null, "https://some-site.chargify.com/site.json")]
    [DataRow("http://localhost:1234/maxio", "http://localhost:1234/maxio/site.json")]
    public async Task BuildsTheAddressFromTheSubdomainUnlessABaseUrlIsSet(string? baseUrl, string expected)
    {
        var maxio = new FakeMaxio { Before = _ => FakeMaxio.Json(System.Net.HttpStatusCode.OK, """{"site":{}}""") };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "some-key",
            ["Maxio:Subdomain"] = "some-site",
            ["Maxio:ProductFamilyHandle"] = "some-family",
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();
        var services = new ServiceCollection();
        services.AddMaxioSubscriptionBilling(configuration);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => maxio);

        await using var provider = services.BuildServiceProvider();
        await provider.GetRequiredService<MaxioAdvancedBillingClient>().Sites.ReadSite();

        Assert.AreEqual(expected, maxio.Requests.Single().Uri.ToString());
    }
}
