using System;
using System.Collections.Concurrent;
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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOneCustomerAndOneSubscriptionAndScopesAccountReads()
    {
        var maxio = new MaxioStub();
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client)).StatusCode);

        await SignIn(client);
        var catalog = (await client.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans"))!;
        Assert.AreEqual("plan-from-maxio", catalog.Plans.Single().Handle);
        Assert.AreEqual(4900L, catalog.Plans.Single().PriceInCents);
        Assert.AreEqual("CAD", catalog.Plans.Single().Currency);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(client, "plan-needing-card")).StatusCode);
        Assert.AreEqual(0, maxio.CustomerCount);
        Assert.AreEqual(0, (await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!.Subscriptions.Count);

        var enrollments = await Task.WhenAll(Subscribe(client), Subscribe(client));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.OK, HttpStatusCode.Created }, enrollments.Select(r => r.StatusCode).ToArray());
        var subscription = (await enrollments[0].Content.ReadFromJsonAsync<ShopperSubscription>())!;
        Assert.AreEqual(subscription, await enrollments[1].Content.ReadFromJsonAsync<ShopperSubscription>());
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-08-01T00:00:00Z"), subscription.NextBillingAt);
        Assert.AreEqual(1, maxio.CustomerCount);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
        Assert.AreEqual(subscription, (await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!.Subscriptions.Single());
        await SignIn(client, "admin@microsoft.com");
        Assert.AreEqual(0, (await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task LostResponseIsReconciledWithoutASecondWrite()
    {
        var maxio = new MaxioStub { FailAfterCommit = true };
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignIn(client);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnresolvedWriteKeepsReservationAndDoesNotRedispatch()
    {
        var maxio = new MaxioStub { FailBeforeCommit = true };
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignIn(client);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe(client)).StatusCode);
        maxio.FailBeforeCommit = false;
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConfirmedRejectionAllowsANewAttemptWithoutLeakingProviderError()
    {
        var maxio = new MaxioStub { Reject = true };
        using var app = CreateApp(maxio);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await SignIn(client);
        var result = await Subscribe(client);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private vendor validation"));
        maxio.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, maxio.CustomerCount);
        Assert.AreEqual(2, maxio.SubscriptionWrites);
        Assert.AreEqual(2, maxio.TokenCount);
    }

    private static WebApplicationFactory<Microsoft.eShopWeb.PublicApi.AuthEndpoints.AuthenticateEndpoint> CreateApp(MaxioStub maxio) =>
        new WebApplicationFactory<Microsoft.eShopWeb.PublicApi.AuthEndpoints.AuthenticateEndpoint>()
            .WithWebHostBuilder(builder => builder
                .UseEnvironment("Testing")
                .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:BaseUrl"] = "http://127.0.0.1:1/billing-proxy",
                    ["Maxio:Subdomain"] = "must-not-be-used",
                    ["Maxio:ApiKey"] = "fake-key",
                    ["Maxio:ProductFamilyHandle"] = "configured-family"
                }))
                .ConfigureServices(services =>
                {
                    var database = Guid.NewGuid().ToString();
                    services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                    services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(database).Options);
                    services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(() => maxio);
                }));

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string handle = "plan-from-maxio") =>
        client.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle, customerId = 999, email = "ignored@example.invalid" });

    private static async Task SignIn(HttpClient client, string username = "demouser@microsoft.com")
    {
        var result = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = (await result.Content.ReadFromJsonAsync<AuthenticateResponse>())!;
        Assert.IsTrue(auth.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private const int CustomerId = 27;
        private const int ProductId = 630913;
        private readonly ConcurrentDictionary<string, object> _customers = new();
        private readonly ConcurrentDictionary<string, object> _subscriptions = new();
        private readonly ConcurrentDictionary<string, byte> _tokens = new();
        private int _subscriptionWrites;
        public int CustomerCount => _customers.Count;
        public int SubscriptionWrites => _subscriptionWrites;
        public int TokenCount => _tokens.Count;
        public bool FailBeforeCommit { get; set; }
        public bool FailAfterCommit { get; init; }
        public bool Reject { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("127.0.0.1", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual("fake-key:X", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            var query = QueryHelpers.ParseQuery(uri.Query);
            switch (request.Method.Method + " " + uri.AbsolutePath)
            {
                case "GET /billing-proxy/site.json":
                    return Json(HttpStatusCode.OK, new { site = new { id = 73, currency = "CAD", test = true, relationship_invoicing_enabled = true } });
                case "GET /billing-proxy/product_families/handle:configured-family.json":
                    return Json(HttpStatusCode.OK, new { product_family = new { id = 8315, handle = "configured-family" } });
                case "GET /billing-proxy/product_families/8315/products.json":
                    return Json(HttpStatusCode.OK, new[] { new { product = Product() }, new { product = Product(true) } });
                case "GET /billing-proxy/customers/lookup.json":
                    return _customers.TryGetValue(query["reference"].ToString(), out var customer)
                        ? Json(HttpStatusCode.OK, new { customer }) : Json(HttpStatusCode.NotFound, new { });
                case "POST /billing-proxy/customers.json":
                    using (var create = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var submitted = create.RootElement.GetProperty("customer");
                        Assert.AreEqual("demouser@microsoft.com", submitted.GetProperty("email").GetString());
                        var reference = submitted.GetProperty("reference").GetString()!;
                        var model = new { id = CustomerId, reference };
                        return _customers.TryAdd(reference, model) ? Json(HttpStatusCode.Created, new { customer = model })
                            : Json(HttpStatusCode.UnprocessableEntity, new { });
                    }
                case "GET /billing-proxy/subscriptions/lookup.json":
                    return _subscriptions.TryGetValue(query["reference"].ToString(), out var subscription)
                        ? Json(HttpStatusCode.OK, subscription) : Json(HttpStatusCode.NotFound, new { });
                case "GET /billing-proxy/subscriptions.json":
                    Assert.AreEqual(CustomerId.ToString(), query["customer_id"].ToString());
                    Assert.AreEqual("1", query["page"].ToString());
                    return Json(HttpStatusCode.OK, _subscriptions.Values.ToArray());
                case "POST /billing-proxy/subscriptions.json":
                    Interlocked.Increment(ref _subscriptionWrites);
                    using (var create = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        Assert.IsTrue(Guid.TryParse(create.RootElement.GetProperty("uniqueness_token").GetString(), out _));
                        Assert.IsTrue(_tokens.TryAdd(create.RootElement.GetProperty("uniqueness_token").GetString()!, 0));
                        var submitted = create.RootElement.GetProperty("subscription");
                        Assert.AreEqual(CustomerId, submitted.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual(ProductId, submitted.GetProperty("product_id").GetInt32());
                        Assert.AreEqual("remittance", submitted.GetProperty("payment_collection_method").GetString());
                        Assert.IsFalse(submitted.TryGetProperty("payment_profile_attributes", out _));
                        if (Reject)
                            return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "private vendor validation" } });
                        if (FailBeforeCommit)
                            return Json(HttpStatusCode.ServiceUnavailable, new { });
                        await Task.Delay(30, ct);
                        var reference = submitted.GetProperty("reference").GetString()!;
                        var result = new { subscription = new { id = 651, state = "active", reference,
                            product_price_in_cents = 4900, currency = "CAD", next_assessment_at = "2030-08-01T00:00:00Z",
                            product = Product(), customer = new { id = CustomerId } } };
                        Assert.IsTrue(_subscriptions.TryAdd(reference, result));
                        return FailAfterCommit ? Json(HttpStatusCode.ServiceUnavailable, new { }) : Json(HttpStatusCode.Created, result);
                    }
                default:
                    Assert.Fail("Unexpected Maxio request: " + request.Method + " " + uri.AbsolutePath);
                    return Json(HttpStatusCode.NotFound, new { });
            }
        }

        private static object Product(bool cardRequired = false) => new { id = cardRequired ? 29 : ProductId,
            handle = cardRequired ? "plan-needing-card" : "plan-from-maxio", name = "A Plan", require_credit_card = cardRequired,
            price_in_cents = 4900, interval = 1, interval_unit = "month" };

        private static HttpResponseMessage Json(HttpStatusCode code, object value) => new(code)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }
}
