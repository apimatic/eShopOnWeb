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
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Exercises the endpoints down to the HTTP calls to Maxio, which are answered by a fake.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Never let a developer's own settings lead these tests to a real site.
                services.PostConfigure<MaxioSettings>(settings =>
                {
                    settings.ApiKey = "test-key";
                    settings.Subdomain = null;
                    settings.ProductFamilyHandle = "plans";
                    settings.BaseUrl = "http://maxio.test";
                });
                services.AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient CreateClient(string? token)
    {
        // Over https, because being redirected there would drop the Authorization header.
        var client = _application.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsNotAuthorizedGivenNoToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = Body("""{"planHandle":"pro"}""");
        }

        var response = await CreateClient(token: null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperCanBrowseSubscribeAndSeeSubscription()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var plans = (await client.GetStringAsync("api/subscription-plans")).FromJson<ListSubscriptionPlansResponse>();
        var plan = plans!.SubscriptionPlans.Single();
        Assert.AreEqual(("pro", 299m, "USD"), (plan.Handle, plan.Price, plan.Currency));

        var before = (await client.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(0, before!.Subscriptions.Count);

        var created = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var repeated = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);

        var subscription = (await created.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription;
        Assert.AreEqual(("Pro Plan", 299m, "active"), (subscription.PlanName, subscription.Price, subscription.State));
        Assert.IsNotNull(subscription.NextBillingDate);

        var mine = (await client.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(subscription.Id, mine!.Subscriptions.Single().Id);

        // Another user must not see it.
        var others = (await CreateClient(ApiTokenHelper.GetAdminUserToken()).GetStringAsync("api/my-subscriptions"))
            .FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    public async Task RejectsInvalidRequest(string body, HttpStatusCode expectedStatusCode)
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expectedStatusCode, response.StatusCode);
    }

    [TestMethod]
    public async Task HidesUpstreamDetailsWhenMaxioRefusesCredentials()
    {
        _maxio.Override = new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("secret detail") };

        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("secret") || body.Contains("401"), body);
    }

    private class FakeMaxio : HttpMessageHandler
    {
        private const string Product =
            """{"id":1,"name":"Pro Plan","handle":"pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}""";

        private readonly Dictionary<string, int> _customers = new();
        private readonly List<(int CustomerId, string Json)> _subscriptions = new();

        public HttpResponseMessage? Override { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Override is not null)
            {
                return Override;
            }

            var body = request.Content is null
                ? default
                : JsonDocument.Parse(await request.Content.ReadAsStringAsync(cancellationToken)).RootElement;
            var uri = request.RequestUri!;
            switch ($"{request.Method} {uri.AbsolutePath}")
            {
                case "GET /site.json":
                    return Json("""{"site":{"currency":"USD"}}""");
                case "GET /product_families/handle:plans/products.json":
                    return Json($$$"""[{"product":{{{Product}}}}]""");
                case "GET /customers/lookup.json":
                    return _customers.TryGetValue(uri.Query.Split('=')[1], out var id)
                        ? Json($$$"""{"customer":{"id":{{{id}}}}}""")
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "POST /customers.json":
                    var customerId = _customers.Count + 1;
                    _customers.Add(body.GetProperty("customer").GetProperty("reference").GetString()!, customerId);
                    return Json($$$"""{"customer":{"id":{{{customerId}}}}}""", HttpStatusCode.Created);
                case "POST /subscriptions.json":
                    var subscription = body.GetProperty("subscription");
                    var json = $$$"""
                        {"subscription":{"id":{{{_subscriptions.Count + 100}}},"state":"active","product_price_in_cents":29900,"currency":"USD",
                         "reference":"{{{subscription.GetProperty("reference").GetString()}}}",
                         "next_assessment_at":"2027-01-31T07:44:21+05:00","product":{{{Product}}}}}
                        """;
                    _subscriptions.Add((subscription.GetProperty("customer_id").GetInt32(), json));
                    return Json(json, HttpStatusCode.Created);
                default:
                    var owner = int.Parse(uri.AbsolutePath.Split('/')[2]);
                    return Json($"[{string.Join(",", _subscriptions.Where(s => s.CustomerId == owner).Select(s => s.Json))}]");
            }
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
            new(statusCode) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
