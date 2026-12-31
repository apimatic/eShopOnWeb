using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs the whole API against a stand-in for Maxio, so no network or credentials are needed.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static async Task<HttpClient> NewClient(FakeMaxio maxio, bool signedIn = true)
    {
        var client = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            {
                services.Configure<MaxioSettings>(settings =>
                {
                    settings.ApiKey = "test-key";
                    settings.ProductFamilyHandle = "family";
                    settings.BaseUrl = "https://maxio.test";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => maxio);
            }))
            // https from the start: a redirect from http would drop the Authorization header.
            .CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        if (signedIn)
        {
            var login = await client.PostAsync("api/authenticate",
                Body($$"""{"username":"demouser@microsoft.com","password":"{{AuthorizationConstants.DEFAULT_PASSWORD}}"}"""));
            var token = JsonDocument.Parse(await login.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = Body("""{"planHandle":"pro"}""") };

        var client = await NewClient(new FakeMaxio(), signedIn: false);

        var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var maxio = new FakeMaxio();
        var client = await NewClient(maxio);

        var first = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        var mine = JsonDocument.Parse(await client.GetStringAsync("api/my-subscriptions")).RootElement;

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(1, maxio.CustomersCreated);
        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(JsonValueKind.String, subscription.GetProperty("nextBillingDate").ValueKind);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string json, HttpStatusCode expected)
    {
        var client = await NewClient(new FakeMaxio());

        var response = await client.PostAsync("api/subscriptions", Body(json));

        Assert.AreEqual(expected, response.StatusCode);
    }

    private class FakeMaxio : HttpMessageHandler
    {
        private const string Product =
            """{"handle":"pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}""";

        private readonly List<string> _subscriptions = new();

        public int CustomersCreated { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var (status, body) = (request.Method.Method, path) switch
            {
                ("GET", "/product_families/handle:family/products.json") => (200, $$$"""[{"product":{{{Product}}}}]"""),
                ("GET", "/customers/lookup.json") => CustomersCreated == 0 ? (404, "") : (200, """{"customer":{"id":1}}"""),
                ("POST", "/customers.json") => CreateCustomer(),
                ("GET", "/customers/1/subscriptions.json") => (200, "[" + string.Join(",", _subscriptions) + "]"),
                ("POST", "/subscriptions.json") => CreateSubscription(),
                _ => (500, "")
            };

            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Content = new StringContent(body),
                RequestMessage = request
            });
        }

        private (int, string) CreateCustomer()
        {
            CustomersCreated++;
            return (201, """{"customer":{"id":1}}""");
        }

        private (int, string) CreateSubscription()
        {
            var subscription = $$$$"""
                {"subscription":{"id":10,"state":"active","currency":"USD","product_price_in_cents":29900,
                 "next_assessment_at":"2027-01-31T00:00:00Z","product":{{{{Product}}}},"customer":{"id":1}}}
                """;
            _subscriptions.Add(subscription);
            return (201, subscription);
        }
    }
}
