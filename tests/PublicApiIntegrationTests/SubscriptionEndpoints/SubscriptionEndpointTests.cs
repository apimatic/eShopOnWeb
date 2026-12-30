using System;
using System.Collections.Generic;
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
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOneCustomerAndSubscription()
    {
        using var maxio = new SandboxTransport(holdWrites: true);
        using var factory = CreateFactory(maxio);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var anonymous = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await SignInAsync(client, "demouser@microsoft.com");

        using var plans = await client.GetFromJsonAsync<JsonDocument>("/api/subscription-plans");
        Assert.AreEqual(1, plans!.RootElement.GetProperty("plans").GetArrayLength());
        using var unavailable = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "other-plan" });
        Assert.AreEqual(HttpStatusCode.NotFound, unavailable.StatusCode);

        var first = SubscribeAsync(client);
        try
        {
            await maxio.CustomerWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var duringCustomer = await SubscribeAsync(client);
            Assert.AreEqual(HttpStatusCode.Accepted, duringCustomer.StatusCode);
            maxio.AllowCustomerWrite.TrySetResult();

            await maxio.SubscriptionWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var duringSubscription = await SubscribeAsync(client);
            Assert.AreEqual(HttpStatusCode.Accepted, duringSubscription.StatusCode);
        }
        finally
        {
            maxio.AllowCustomerWrite.TrySetResult();
            maxio.AllowSubscriptionWrite.TrySetResult();
        }

        using var created = await first;
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        using var replay = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
        using var account = await client.GetFromJsonAsync<JsonDocument>("/api/my-subscriptions");
        Assert.AreEqual(61, account!.RootElement.GetProperty("subscriptions")[0].GetProperty("id").GetInt32());

        await SignInAsync(client, "admin@microsoft.com");
        using var otherAccount = await client.GetFromJsonAsync<JsonDocument>("/api/my-subscriptions");
        Assert.AreEqual(0, otherAccount!.RootElement.GetProperty("subscriptions").GetArrayLength());
    }

    [DataTestMethod]
    [DataRow("/provider/customers.json", 201)]
    [DataRow("/provider/subscriptions.json", 200)]
    public async Task EnrollmentRecoversWhenACommittedWriteLosesItsResponse(string dropAfter, int expectedStatus)
    {
        using var maxio = new SandboxTransport(dropAfter: dropAfter);
        using var factory = CreateFactory(maxio);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await SignInAsync(client, "demouser@microsoft.com");
        using var enrollment = await SubscribeAsync(client);
        Assert.AreEqual(expectedStatus, (int)enrollment.StatusCode);
        var subscription = await enrollment.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual(61, subscription!.Id);
        Assert.AreEqual(1900L, subscription.PriceInCents);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingAt);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> CreateFactory(SandboxTransport maxio) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(host =>
        {
            host.UseEnvironment("Testing");
            host.ConfigureTestServices(services =>
            {
                var run = Guid.NewGuid();
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase($"BillingCatalog-{run}"));
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase($"BillingIdentity-{run}"));
                services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = Guid.NewGuid().ToString(),
                    ["Maxio:ProductFamilyHandle"] = "offered-family",
                    ["Maxio:Subdomain"] = "unused-subdomain",
                    ["Maxio:BaseUrl"] = "https://billing.test.invalid/provider"
                }).Build());
                services.AddHttpClient(nameof(MaxioAdvancedBillingClient)).ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
        });

    private static async Task SignInAsync(HttpClient client, string username)
    {
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        using var login = await response.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.IsTrue(login!.RootElement.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.RootElement.GetProperty("token").GetString());
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "test-plan" });

    private sealed class SandboxTransport(bool holdWrites = false, string? dropAfter = null) : HttpMessageHandler
    {
        private volatile string? _customerReference;
        private volatile string? _subscriptionReference;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public readonly TaskCompletionSource CustomerWriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SubscriptionWriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowCustomerWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource AllowSubscriptionWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.test.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = request.RequestUri.AbsolutePath;
            switch (path)
            {
                case "/provider/site.json":
                    return Json(new { site = new { id = 9, test = true, currency = "USD" } });
                case "/provider/products.json":
                    return Json(new[] { new { product = Product("test-plan", "offered-family") },
                        new { product = Product("other-plan", "unrelated-family") } });
                case "/provider/customers/lookup.json":
                    return IsReference(request.RequestUri, _customerReference) ? Customer() : new(HttpStatusCode.NotFound);
                case "/provider/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    CustomerWriteStarted.TrySetResult();
                    if (holdWrites)
                    {
                        await AllowCustomerWrite.Task.WaitAsync(cancellationToken);
                    }
                    using (var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken))
                    {
                        var customer = body!.RootElement.GetProperty("customer");
                        Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                        _customerReference = customer.GetProperty("reference").GetString();
                    }
                    return path == dropAfter ? throw new HttpRequestException("Dropped after commit") : Customer();
                case "/provider/subscriptions/lookup.json":
                    return IsReference(request.RequestUri, _subscriptionReference) ? Json(Subscription()) : new(HttpStatusCode.NotFound);
                case "/provider/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionWrites);
                    SubscriptionWriteStarted.TrySetResult();
                    if (holdWrites)
                    {
                        await AllowSubscriptionWrite.Task.WaitAsync(cancellationToken);
                    }
                    using (var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken))
                    {
                        var subscription = body!.RootElement.GetProperty("subscription");
                        Assert.AreEqual(31, subscription.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual("test-plan", subscription.GetProperty("product_handle").GetString());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        _subscriptionReference = subscription.GetProperty("reference").GetString();
                    }
                    return path == dropAfter ? throw new HttpRequestException("Dropped after commit") : Json(Subscription());
                case "/provider/customers/31/subscriptions.json":
                    return Json(new[] { Subscription() });
                default:
                    throw new InvalidOperationException($"Unexpected Maxio route {path}");
            }
        }

        private static bool IsReference(Uri uri, string? reference) =>
            reference is not null && uri.Query == "?reference=" + reference;

        private HttpResponseMessage Customer() => Json(new { customer = new { id = 31, reference = _customerReference } });

        private object Subscription() => new
        {
            subscription = new
            {
                id = 61, reference = _subscriptionReference, customer = new { id = 31 },
                product = Product("test-plan", "offered-family"), product_price_in_cents = 1900,
                currency = "USD", state = "active", next_assessment_at = "2030-04-01T00:00:00Z"
            }
        };

        private static object Product(string handle, string family) => new
        {
            handle, name = "Test plan", price_in_cents = 1900, interval = 1, interval_unit = "month",
            require_credit_card = false, product_family = new { handle = family }
        };

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
