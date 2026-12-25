using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task AllSubscriptionRoutesRequireJwt()
    {
        using var provider = new MaxioStub();
        using var app = CreateApp(provider);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"))).StatusCode);
        Assert.AreEqual(0, provider.TotalCalls);
    }

    [TestMethod]
    public async Task ShopperCanEnrollReplayAndOnlySeeTheirOwnSubscription()
    {
        using var provider = new MaxioStub();
        using var app = CreateApp(provider);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await AuthenticateAsync(client, "demouser@microsoft.com");

        var plans = await client.GetFromJsonAsync<SubscriptionPlan[]>("/api/subscription-plans");
        var plan = plans!.Single();
        Assert.AreEqual("test-plan", plan.Handle);
        Assert.AreEqual(725L, plan.PriceInCents);
        Assert.AreEqual("CAD", plan.Currency);
        Assert.AreEqual(0, (await client.GetFromJsonAsync<ShopperSubscription[]>("/api/my-subscriptions"))!.Length);

        var missing = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("not-in-family"));
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.AreEqual(0, provider.CustomerCreates);

        var created = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var subscription = (await created.Content.ReadFromJsonAsync<ShopperSubscription>())!;
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(625L, subscription.Plan.PriceInCents); // subscribed price, not catalog price
        Assert.AreEqual(DateTimeOffset.Parse("2030-07-10T08:00:00-04:00"), subscription.NextBillingAt);

        var replay = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(subscription, await replay.Content.ReadFromJsonAsync<ShopperSubscription>());
        Assert.AreEqual(subscription, (await client.GetFromJsonAsync<ShopperSubscription[]>("/api/my-subscriptions"))!.Single());
        Assert.AreEqual(1, provider.CustomerCreates);
        Assert.AreEqual(1, provider.SubscriptionCreates);

        await AuthenticateAsync(client, "admin@microsoft.com");
        Assert.AreEqual(0, (await client.GetFromJsonAsync<ShopperSubscription[]>("/api/my-subscriptions"))!.Length);
    }

    [TestMethod]
    public async Task DuplicateProviderResponseIsReconciledByReference()
    {
        using var provider = new MaxioStub { ReturnConflictAfterCreate = true };
        using var app = CreateApp(provider);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await AuthenticateAsync(client, "demouser@microsoft.com");

        var response = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var subscription = await response.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.AreEqual(81L, subscription!.Id);
        Assert.AreEqual(1, provider.CustomerCreates);
        Assert.AreEqual(1, provider.SubscriptionCreates);
    }

    [TestMethod]
    public async Task MaxioRejectionDoesNotLeakResponseBody()
    {
        using var provider = new MaxioStub { RejectSubscription = true };
        using var app = CreateApp(provider);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await AuthenticateAsync(client, "demouser@microsoft.com");

        var response = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("upstream-private-details"));
        Assert.AreEqual(0, (await client.GetFromJsonAsync<ShopperSubscription[]>("/api/my-subscriptions"))!.Length);
    }

    private static WebApplicationFactory<Program> CreateApp(MaxioStub provider) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-placeholder-not-a-credential",
                    ["Maxio:Subdomain"] = "must-not-be-used",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:BaseUrl"] = "https://maxio.invalid/custom-api"
                }));
            builder.ConfigureServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => provider));
        });

    private static async Task AuthenticateAsync(HttpClient client, string user)
    {
        using var signIn = await client.PostAsJsonAsync("/api/authenticate",
            new { username = user, password = AuthorizationConstants.DEFAULT_PASSWORD });
        signIn.EnsureSuccessStatusCode();
        var result = await signIn.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(result!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.Token);
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private const string Prefix = "/custom-api/";
        private static readonly object Product = new
        {
            handle = "test-plan", name = "Test Plan", interval = 1, interval_unit = "month",
            price_in_cents = 725, require_credit_card = false
        };
        private string? _customerReference;
        private string? _subscriptionReference;

        public int TotalCalls { get; private set; }
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }
        public bool ReturnConflictAfterCreate { get; init; }
        public bool RejectSubscription { get; init; }

        private object Customer => new { id = 42, reference = _customerReference };
        private object SubscriptionRow => new
        {
            subscription = new
            {
                id = 81, reference = _subscriptionReference, state = "active", currency = "CAD", product = Product,
                product_price_in_cents = 625, next_assessment_at = "2030-07-10T08:00:00-04:00", customer = Customer
            }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            TotalCalls++;
            Assert.AreEqual("maxio.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = request.RequestUri.AbsolutePath;
            Assert.IsTrue(path.StartsWith(Prefix, StringComparison.Ordinal));
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            switch (request.Method.Method, path[Prefix.Length..])
            {
                case ("GET", "product_families/handle:test-family/products.json"):
                    return query["page"].ToString() switch
                    {
                        "1" => Json(new[] { new { product = new { handle = "archived", archived_at = "2024-01-01T00:00:00Z" } } }),
                        "2" => Json(new[] { new { product = Product } }),
                        "3" => Json(Array.Empty<object>()),
                        _ => throw new InvalidOperationException("Unexpected catalog page.")
                    };
                case ("GET", "site.json"):
                    return Json(new { site = new { currency = "CAD" } });
                case ("GET", "customers/lookup.json"):
                    return _customerReference is not null && _customerReference == query["reference"].ToString()
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("GET", "subscriptions/lookup.json"):
                    return _subscriptionReference is not null && _subscriptionReference == query["reference"].ToString()
                        ? Json(SubscriptionRow) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case ("GET", "subscriptions.json"):
                    Assert.AreEqual("42", query["customer_id"].ToString());
                    return Json(_subscriptionReference is null || query["page"].ToString() != "1"
                        ? Array.Empty<object>() : new[] { SubscriptionRow });
                case ("POST", "customers.json"):
                    CustomerCreates++;
                    var customerRequest = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                    var customer = customerRequest.GetProperty("customer");
                    _customerReference = customer.GetProperty("reference").GetString();
                    Assert.AreEqual(_customerReference, customerRequest.GetProperty("uniqueness_token").GetString());
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    return Json(new { customer = Customer }, HttpStatusCode.Created);
                case ("POST", "subscriptions.json"):
                    SubscriptionCreates++;
                    var requestBody = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
                    var subscription = requestBody.GetProperty("subscription");
                    Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("test-plan", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    if (RejectSubscription)
                    {
                        return Json(new { errors = new[] { "upstream-private-details" } }, HttpStatusCode.UnprocessableEntity);
                    }
                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    Assert.AreEqual(_subscriptionReference, requestBody.GetProperty("uniqueness_token").GetString());
                    return ReturnConflictAfterCreate ? new HttpResponseMessage(HttpStatusCode.Conflict)
                        : Json(SubscriptionRow, HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected request to Maxio test double.");
            }
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
