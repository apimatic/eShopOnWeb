using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Exercises the endpoints through the real pipeline and Maxio adapter. Only the Maxio server is replaced.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task ReturnsUnauthorizedWithoutAToken(string method, string path)
    {
        using var client = CreateClient(new FakeMaxio(), authenticated: false);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "pro" }) : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndListsTheSubscription()
    {
        var maxio = new FakeMaxio();
        using var client = CreateClient(maxio);

        var plans = await ReadAsync(await client.GetAsync("api/subscription-plans"));
        Assert.AreEqual(299m, plans.GetProperty("plans")[0].GetProperty("price").GetDecimal());

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await ReadAsync(second)).GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual(1, maxio.CustomersCreated);
        Assert.AreEqual(1, maxio.SubscriptionsCreated);

        var mine = (await ReadAsync(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions");
        var subscription = mine.EnumerateArray().Single();
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-23T00:00:00Z"), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
    }

    [TestMethod]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{not json""", HttpStatusCode.BadRequest)]
    public async Task RejectsABadSubscribeRequest(string body, HttpStatusCode expected)
    {
        var maxio = new FakeMaxio();
        using var client = CreateClient(maxio);

        var response = await client.PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, maxio.CustomersCreated);
    }

    [TestMethod]
    public async Task ReportsServiceUnavailableWhenBillingIsNotConfigured()
    {
        using var client = CreateClient(new FakeMaxio(), configure: options => options.ApiKey = null);

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private static HttpClient CreateClient(FakeMaxio maxio, bool authenticated = true, Action<MaxioOptions>? configure = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Overrides whatever the developer has in user-secrets, so no test reaches a real site.
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "test-key";
                options.Subdomain = null;
                options.ProductFamilyHandle = "family";
                options.BaseUrl = "https://maxio.test";
                configure?.Invoke(options);
            });
            services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>()
                .ConfigurePrimaryHttpMessageHandler(() => maxio);
        }));

        // An https base address avoids a redirect, which would drop the Authorization header.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    private class FakeMaxio : HttpMessageHandler
    {
        private readonly List<string> _subscriptions = new();
        private bool _hasCustomer;

        public int CustomersCreated { get; private set; }
        public int SubscriptionsCreated => _subscriptions.Count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, body) = (request.Method.Method, request.RequestUri!.AbsolutePath) switch
            {
                ("GET", "/site.json") => (HttpStatusCode.OK, """{"site":{"currency":"USD"}}"""),
                ("GET", "/product_families/handle:family/products.json") => (HttpStatusCode.OK,
                    """[{"product":{"name":"Pro","handle":"pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]"""),
                ("GET", "/customers/lookup.json") => _hasCustomer
                    ? (HttpStatusCode.OK, """{"customer":{"id":7,"reference":"c"}}""")
                    : (HttpStatusCode.NotFound, ""),
                ("POST", "/customers.json") => CreateCustomer(),
                ("GET", "/customers/7/subscriptions.json") => (HttpStatusCode.OK, $"[{string.Join(',', _subscriptions)}]"),
                ("POST", "/subscriptions.json") => CreateSubscription(),
                _ => (HttpStatusCode.NotFound, "")
            };

            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }

        private (HttpStatusCode, string) CreateCustomer()
        {
            _hasCustomer = true;
            CustomersCreated++;
            return (HttpStatusCode.Created, """{"customer":{"id":7,"reference":"c"}}""");
        }

        private (HttpStatusCode, string) CreateSubscription()
        {
            var subscription = """
                {"subscription":{"id":42,"state":"active","product_price_in_cents":29900,"currency":"USD",
                 "next_assessment_at":"2027-01-23T00:00:00Z","customer":{"id":7},
                 "product":{"name":"Pro","handle":"pro","interval":1,"interval_unit":"month"}}}
                """;
            _subscriptions.Add(subscription);
            return (HttpStatusCode.Created, subscription);
        }
    }
}
