using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTest
{
    [DataTestMethod]
    [DataRow("some-site", "", "https://some-site.chargify.com/site.json")]
    [DataRow("some-site", "http://127.0.0.1:9/maxio", "http://127.0.0.1:9/maxio/site.json")]
    [DataRow("", "https://billing.example.com/", "https://billing.example.com/site.json")]
    public async Task CallsConfiguredSite(string subdomain, string baseUrl, string expected)
    {
        var maxio = new FakeMaxio { Before = _ => FakeMaxio.Json(System.Net.HttpStatusCode.OK, "[]") };
        using var factory = Factory(maxio, ("Maxio:Subdomain", subdomain), ("Maxio:BaseUrl", baseUrl), ("Maxio:ProductFamilyHandle", "another-family"));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        (await client.GetAsync("api/subscription-plans")).EnsureSuccessStatusCode();

        var urls = maxio.Requests.Select(r => Uri.UnescapeDataString(r.Uri.GetLeftPart(UriPartial.Path))).ToList();
        CollectionAssert.Contains(urls, expected);
        CollectionAssert.Contains(urls, expected.Replace("site.json", "product_families/handle:another-family/products.json"));
    }

    [DataTestMethod]
    [DataRow("Maxio:ApiKey", " ")]
    [DataRow("Maxio:ProductFamilyHandle", "")]
    [DataRow("Maxio:BaseUrl", "not-a-url")]
    public void RefusesToStartOnIncompleteSettings(string key, string value)
    {
        using var factory = Factory(new FakeMaxio(), (key, value));

        var exception = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());

        StringAssert.Contains(exception.Message, key);
    }

    [TestMethod]
    public void RefusesToStartWithNeitherSubdomainNorBaseUrl()
    {
        using var factory = Factory(new FakeMaxio(), ("Maxio:Subdomain", ""), ("Maxio:BaseUrl", ""));

        var exception = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());

        StringAssert.Contains(exception.Message, "Maxio:Subdomain");
    }

    private static WebApplicationFactory<Program> Factory(HttpMessageHandler maxio, params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => (string?)s.Value)));
            builder.ConfigureTestServices(services => services
                .AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
}
