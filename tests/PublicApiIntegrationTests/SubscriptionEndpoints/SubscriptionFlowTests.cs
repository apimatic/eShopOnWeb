using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOneCustomerAndSubscription()
    {
        using var maxio = new MaxioStub();
        using var app = AppWith(maxio);
        using var shopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        foreach (var path in new[] { "api/subscription-plans", "api/my-subscriptions" })
        {
            using var anonymous = await shopper.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }

        using var anonymousPost = await SubscribeAsync(shopper, "pro");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousPost.StatusCode);
        await SignInAsync(shopper, "demouser@microsoft.com");

        var plans = await shopper.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        Assert.AreEqual(new SubscriptionPlanDto("pro", "Pro", null, 29900, "USD", 1, "month"), plans!.Plans.Single());

        using var invalidPlan = await SubscribeAsync(shopper, "outside-family");
        Assert.AreEqual(HttpStatusCode.NotFound, invalidPlan.StatusCode);
        Assert.AreEqual(0, maxio.CustomerWrites);

        var pending = await Task.WhenAll(SubscribeAsync(shopper, "pro"), SubscribeAsync(shopper, "pro"));
        using var first = pending[0];
        using var second = pending[1];
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, new[] { first.StatusCode, second.StatusCode });
        var confirmation = await first.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual(confirmation, await second.Content.ReadFromJsonAsync<SubscriptionDto>());
        Assert.AreEqual("active", confirmation!.State);
        Assert.AreEqual(29900L, confirmation.PriceInCents);
        Assert.IsNotNull(confirmation.NextBillingAt);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);

        var mine = await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(confirmation, mine!.Subscriptions.Single());
        await SignInAsync(shopper, "admin@microsoft.com");
        var otherAccount = await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, otherAccount!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RecoversBothWritesWhenConnectionsDropAfterCommit()
    {
        using var maxio = new MaxioStub { DropAfterCommit = true };
        using var app = AppWith(maxio);
        using var shopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignInAsync(shopper, "demouser@microsoft.com");

        using var response = await SubscribeAsync(shopper, "pro");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var confirmation = await response.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual("active", confirmation!.State);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);

        using var replay = await SubscribeAsync(shopper, "pro");
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(confirmation, await replay.Content.ReadFromJsonAsync<SubscriptionDto>());
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoesNotResendWriteWhileItsOutcomeIsUnknown()
    {
        using var maxio = new MaxioStub { HideCommittedSubscription = true, DropAfterCommit = true };
        using var app = AppWith(maxio);
        using var shopper = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignInAsync(shopper, "demouser@microsoft.com");

        using var response = await SubscribeAsync(shopper, "pro");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsNotNull(response.Headers.RetryAfter);

        using var unresolved = await SubscribeAsync(shopper, "pro");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, unresolved.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);

        maxio.HideCommittedSubscription = false;
        using var recovered = await SubscribeAsync(shopper, "pro");
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> AppWith(MaxioStub maxio)
    {
        var databaseName = Guid.NewGuid().ToString("N");
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Testing");
            host.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "unused",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://billing.example.test/proxy"
            }));
            host.ConfigureTestServices(services =>
            {
                services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>()
                    .UseInMemoryDatabase(databaseName).Options);
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(databaseName).Options);
                services.AddHttpClient(typeof(MaxioAdvancedBillingClient).Name)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
        });
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string plan) =>
        client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest { PlanHandle = plan });

    private static async Task SignInAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate",
            new AuthenticateRequest { Username = username, Password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, object> _customers = new();
        private readonly ConcurrentDictionary<string, object> _subscriptions = new();
        private readonly object _product = new
        {
            handle = "pro", name = "Pro", price_in_cents = 29900, interval = 1, interval_unit = "month", require_credit_card = false
        };

        internal int CustomerWrites;
        internal int SubscriptionWrites;
        internal bool DropAfterCommit { get; init; }
        internal volatile bool HideCommittedSubscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);

            switch (Uri.UnescapeDataString(uri.AbsolutePath))
            {
                case "/proxy/site.json":
                    return Json(new { site = new { id = 1, currency = "USD", relationship_invoicing_enabled = true } });
                case "/proxy/product_families/handle:test-family/products.json":
                    return Json(new[] { new { product = _product } });
                case "/proxy/customers/lookup.json":
                    return _customers.TryGetValue(query["reference"].ToString(), out var customer) ? Json(customer) : NotFound();
                case "/proxy/customers.json":
                {
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    var id = Interlocked.Increment(ref CustomerWrites);
                    using var body = await ReadBodyAsync(request, cancellationToken);
                    var input = body.RootElement.GetProperty("customer");
                    var reference = input.GetProperty("reference").GetString()!;
                    Assert.AreEqual("demouser@microsoft.com", input.GetProperty("email").GetString());
                    await Task.Delay(150, cancellationToken);
                    var created = new { customer = new { id, reference } };
                    Assert.IsTrue(_customers.TryAdd(reference, created));
                    return AfterCommit(created);
                }
                case "/proxy/subscriptions/lookup.json":
                    return !HideCommittedSubscription && _subscriptions.TryGetValue(query["reference"].ToString(), out var subscription)
                        ? Json(subscription) : NotFound();
                case "/proxy/subscriptions.json":
                {
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    var id = Interlocked.Increment(ref SubscriptionWrites);
                    using var body = await ReadBodyAsync(request, cancellationToken);
                    var input = body.RootElement.GetProperty("subscription");
                    var reference = input.GetProperty("reference").GetString()!;
                    var customerId = input.GetProperty("customer_id").GetInt32();
                    Assert.AreEqual("pro", input.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", input.GetProperty("payment_collection_method").GetString());
                    await Task.Delay(150, cancellationToken);
                    var created = new
                    {
                        subscription = new
                        {
                            id, reference, customer = new { id = customerId }, product = _product,
                            state = "active", product_price_in_cents = 29900, currency = "USD",
                            next_assessment_at = "2027-02-01T00:00:00Z"
                        }
                    };
                    Assert.IsTrue(_subscriptions.TryAdd(reference, created));
                    return AfterCommit(created);
                }
                case "/proxy/customers/1/subscriptions.json":
                    return Json(_subscriptions.Values.ToArray());
                default:
                    throw new AssertFailedException($"Unexpected Maxio request path: {uri.AbsolutePath}");
            }
        }

        private HttpResponseMessage AfterCommit(object value) =>
            DropAfterCommit ? throw new HttpRequestException("Simulated lost provider response.") : Json(value);

        private static async Task<JsonDocument> ReadBodyAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };

        private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
    }
}
