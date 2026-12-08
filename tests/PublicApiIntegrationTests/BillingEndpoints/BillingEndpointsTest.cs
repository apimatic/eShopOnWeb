using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

[TestClass]
public class BillingEndpointsTest
{
    private static readonly (string Method, string Path)[] ShopperRoutes =
    {
        ("GET", "api/plans"),
        ("POST", "api/subscriptions"),
        ("GET", "api/subscriptions/1"),
        ("POST", "api/subscriptions/1/pause"),
        ("POST", "api/subscriptions/1/resume"),
        ("POST", "api/subscriptions/1/cancel"),
        ("POST", "api/subscriptions/1/restart"),
        ("POST", "api/subscriptions/1/switch"),
        ("GET", "api/subscriptions/1/usage?date=2026-01-01"),
    };

    private static readonly (string Method, string Path)[] AdminRoutes =
    {
        ("POST", "api/admin/plans"),
        ("POST", "api/admin/plans/1/currency-prices"),
        ("PUT", "api/admin/subscriptions/1/next-billing-date"),
    };

    private static Task<HttpResponseMessage> Send(HttpClient client, (string Method, string Path) route)
    {
        var request = new HttpRequestMessage(new HttpMethod(route.Method), route.Path);
        if (route.Method != "GET")
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        return client.SendAsync(request);
    }

    [TestMethod]
    public async Task EveryBillingRouteRequiresAToken()
    {
        var client = ProgramTest.NewClient;
        foreach (var route in ShopperRoutes)
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(client, route)).StatusCode, route.Path);
        foreach (var route in AdminRoutes)
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(client, route)).StatusCode, route.Path);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenForAShopper()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        foreach (var route in AdminRoutes)
            Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(client, route)).StatusCode, route.Path);
    }

    [TestMethod]
    public void MissingApiKeyOrSubdomainFailsFast()
    {
        var empty = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        Assert.ThrowsException<InvalidOperationException>(() => MaxioSettings.Load(empty));

        var blankKey = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = " ",
            ["Maxio:Subdomain"] = "site",
        }).Build();
        Assert.ThrowsException<InvalidOperationException>(() => MaxioSettings.Load(blankKey));

        var badEnvironment = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "k",
            ["Maxio:Subdomain"] = "site",
            ["Maxio:Environment"] = "moon",
        }).Build();
        Assert.ThrowsException<InvalidOperationException>(() => MaxioSettings.Load(badEnvironment));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> Uris { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uris.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"site\":{\"id\":1,\"name\":\"s\"}}", Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static async Task<Uri> FirstRequestUri(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var handler = new RecordingHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(configuration);
        services.AddHttpClient(nameof(MaxioAdvancedBillingClient)).ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<MaxioAdvancedBillingClient>();
        try { await client.Sites.ReadSite(); } catch (Exception) { /* only the address matters here */ }
        return handler.Uris[0];
    }

    [TestMethod]
    public async Task BaseAddressComesFromTheSubdomainUnlessBaseUrlIsSet()
    {
        var derived = await FirstRequestUri(new() { ["Maxio:ApiKey"] = "k", ["Maxio:Subdomain"] = "mysite", ["Maxio:Environment"] = "US" });
        Assert.AreEqual("mysite.chargify.com", derived.Host);

        var overridden = await FirstRequestUri(new()
        {
            ["Maxio:ApiKey"] = "k",
            ["Maxio:Subdomain"] = "mysite",
            ["Maxio:Environment"] = "US",
            ["Maxio:BaseUrl"] = "https://override.example.test",
        });
        Assert.AreEqual("override.example.test", overridden.Host);
    }
}
