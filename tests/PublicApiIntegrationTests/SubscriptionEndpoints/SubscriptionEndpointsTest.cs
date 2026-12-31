using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs the endpoints against an in-memory stand-in for Maxio, so no credentials or network are needed.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.Configure<MaxioOptions>(options =>
            {
                options.ApiKey = "test-key";
                options.ProductFamilyHandle = "test-family";
                options.BaseUrl = "http://maxio.test";
            });
            services.AddHttpClient<IBillingGateway, MaxioBillingGateway>().ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient NewClient(string? token)
    {
        var client = _application.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string? planHandle)
        => client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var client = NewClient(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync(client, "gold")).StatusCode);
    }

    [TestMethod]
    public async Task ShopperCanBrowseSubscribeAndSeeSubscription()
    {
        var client = NewClient(ApiTokenHelper.GetNormalUserToken());

        var plans = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var plan = plans!.SubscriptionPlans.Single();
        Assert.AreEqual("gold", plan.Handle);
        Assert.AreEqual(12.50m, plan.Price);
        Assert.AreEqual("USD", plan.Currency);

        var response = await SubscribeAsync(client, plan.Handle);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsFalse(created!.AlreadySubscribed);
        Assert.AreEqual("Gold Plan", created.Subscription.PlanName);
        Assert.AreEqual(12.50m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.IsNotNull(created.Subscription.NextBillingDate);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.Id, mine!.Subscriptions.Single().Id);

        var others = await NewClient(ApiTokenHelper.GetAdminUserToken()).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RepeatedClicksCreateOneCustomerAndOneSubscription()
    {
        var client = NewClient(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SubscribeAsync(client, "gold")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ReportsBadRequests()
    {
        var client = NewClient(ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(client, null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(client, "no-such-plan")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await client.PostAsync("api/subscriptions", new StringContent("{", MediaTypeHeaderValue.Parse("application/json")))).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task ReportsServiceUnavailableWhenMaxioRefusesUs()
    {
        _maxio.Failure = HttpStatusCode.Unauthorized;

        var response = await NewClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private class FakeMaxio : HttpMessageHandler
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, JsonObject> _customers = new();
        private readonly Dictionary<string, JsonObject> _subscriptions = new();

        public HttpStatusCode? Failure { get; set; }
        public int CustomerCount => _customers.Count;
        public int SubscriptionCount => _subscriptions.Count;

        // Tests share one fake across handler scopes, so it must outlive them.
        protected override void Dispose(bool disposing) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            await Task.Delay(10, cancellationToken);
            lock (_lock)
            {
                return Failure is { } failure ? new HttpResponseMessage(failure) : Handle(request, body);
            }
        }

        private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
        {
            var reference = HttpUtility.ParseQueryString(request.RequestUri!.Query)["reference"];
            switch ($"{request.Method} {request.RequestUri.AbsolutePath}")
            {
                case "GET /site.json":
                    return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD" } });
                case "GET /product_families/handle:test-family/products.json":
                    return Json(HttpStatusCode.OK, new JsonArray(new JsonObject { ["product"] = GoldPlan() }));
                case "GET /customers/lookup.json":
                    return Find(_customers, reference!);
                case "POST /customers.json":
                    return Add(_customers, "customer", new JsonObject
                    {
                        ["id"] = 1000 + _customers.Count,
                        ["reference"] = body!["customer"]!["reference"]!.GetValue<string>()
                    });
                case "GET /subscriptions/lookup.json":
                    return Find(_subscriptions, reference!);
                case "POST /subscriptions.json":
                    return Add(_subscriptions, "subscription", new JsonObject
                    {
                        ["id"] = 1 + _subscriptions.Count,
                        ["customer_id"] = body!["subscription"]!["customer_id"]!.GetValue<long>(),
                        ["reference"] = body["subscription"]!["reference"]!.GetValue<string>(),
                        ["state"] = "active",
                        ["currency"] = "USD",
                        ["product_price_in_cents"] = 1250,
                        ["next_assessment_at"] = DateTimeOffset.UtcNow.AddMonths(1).ToString("O"),
                        ["product"] = GoldPlan()
                    });
                case var path when path.StartsWith("GET /customers/") && path.EndsWith("/subscriptions.json"):
                    var customerId = long.Parse(path.Split('/')[2]);
                    return Json(HttpStatusCode.OK, new JsonArray(_subscriptions.Values
                        .Where(s => s["subscription"]!["customer_id"]!.GetValue<long>() == customerId)
                        .Select(s => (JsonNode)s.DeepClone()).ToArray()));
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static JsonObject GoldPlan() => new()
        {
            ["handle"] = "gold",
            ["name"] = "Gold Plan",
            ["price_in_cents"] = 1250,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = false
        };

        private static HttpResponseMessage Find(Dictionary<string, JsonObject> records, string reference)
            => records.TryGetValue(reference, out var record)
                ? Json(HttpStatusCode.OK, record)
                : new HttpResponseMessage(HttpStatusCode.NotFound);

        private static HttpResponseMessage Add(Dictionary<string, JsonObject> records, string type, JsonObject record)
        {
            var envelope = new JsonObject { [type] = record };
            return records.TryAdd(record["reference"]!.GetValue<string>(), envelope)
                ? Json(HttpStatusCode.Created, envelope)
                : Json(HttpStatusCode.UnprocessableEntity, new JsonObject
                {
                    ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.")
                });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, JsonNode content)
            => new(status) { Content = new StringContent(content.ToJsonString(), MediaTypeHeaderValue.Parse("application/json")) };
    }
}
