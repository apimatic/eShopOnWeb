using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTests
{
    [TestMethod]
    public async Task AuthenticationAllowlistConcurrencyAndAccountIsolation()
    {
        using var provider = new ProviderStub { HoldSubscription = true };
        using var factory = new BillingFactory(provider);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SignUp(client)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        await Login(client, "demouser@microsoft.com");
        var plans = await client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        Assert.AreEqual("fixture-plan", plans.GetProperty("plans")[0].GetProperty("planHandle").GetString());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await SignUp(client, "not-offered")).StatusCode);
        Assert.AreEqual(0, provider.CustomerCreates);

        var first = SignUp(client);
        try
        {
            await provider.SubscriptionArrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
            using var duplicate = await SignUp(client);
            Assert.AreEqual(HttpStatusCode.Accepted, duplicate.StatusCode);
        }
        finally { provider.ReleaseSubscription.TrySetResult(); }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        using var replay = await SignUp(client);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var confirmation = await replay.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(22, confirmation.GetProperty("id").GetInt32());
        Assert.AreEqual(2900, confirmation.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("active", confirmation.GetProperty("state").GetString());
        Assert.IsNotNull(confirmation.GetProperty("nextBillingAt").GetString());
        Assert.AreEqual(1, provider.CustomerCreates);
        Assert.AreEqual(1, provider.SubscriptionCreates);
        var account = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(1, account.GetProperty("subscriptions").GetArrayLength());
        using var other = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await Login(other, "admin@microsoft.com");
        account = await other.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, account.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task ConcurrentCustomerCreationClaimsBeforeSending()
    {
        using var provider = new ProviderStub { HoldCustomer = true };
        using var factory = new BillingFactory(provider);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await Login(client, "demouser@microsoft.com");
        var first = SignUp(client);
        try
        {
            await provider.CustomerArrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
            using var duplicate = await SignUp(client);
            Assert.AreEqual(HttpStatusCode.Accepted, duplicate.StatusCode);
            var pending = await duplicate.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("customer", pending.GetProperty("phase").GetString());
        }
        finally { provider.ReleaseCustomer.TrySetResult(); }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(1, provider.CustomerCreates);
        Assert.AreEqual(1, provider.SubscriptionCreates);
    }

    [TestMethod]
    public async Task CappedCatalogCannotAuthorizeSignup()
    {
        using var provider = new ProviderStub { FillCatalog = true };
        using var factory = new BillingFactory(provider);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await Login(client, "demouser@microsoft.com");
        var plans = await client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        Assert.IsTrue(plans.GetProperty("isPartial").GetBoolean());
        Assert.AreEqual(1000, plans.GetProperty("plans").GetArrayLength());
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SignUp(client)).StatusCode);
        Assert.AreEqual(0, provider.CustomerCreates);
    }

    [DataTestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task CommittedWriteWithLostResponseIsRecoveredWithoutResending(string phase)
    {
        using var provider = new ProviderStub { DropAfterCommit = phase };
        using var factory = new BillingFactory(provider);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await Login(client, "demouser@microsoft.com");
        using var signup = await SignUp(client);
        Assert.AreEqual(phase == "customer" ? HttpStatusCode.Created : HttpStatusCode.OK, signup.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SignUp(client)).StatusCode);
        Assert.AreEqual(1, provider.CustomerCreates);
        Assert.AreEqual(1, provider.SubscriptionCreates);
    }

    [TestMethod]
    public async Task UnknownWriteRemainsPendingUntilVisibleAndIsNeverResent()
    {
        using var provider = new ProviderStub { DropAfterCommit = "subscription", HideSubscription = true };
        using var factory = new BillingFactory(provider);
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await Login(client, "demouser@microsoft.com");
        Assert.AreEqual(HttpStatusCode.Accepted, (await SignUp(client)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await SignUp(client)).StatusCode);
        Assert.AreEqual(1, provider.SubscriptionCreates);
        var account = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual("fixture-plan", account.GetProperty("pending")[0].GetString());
        provider.HideSubscription = false;
        Assert.AreEqual(HttpStatusCode.OK, (await SignUp(client)).StatusCode);
        Assert.AreEqual(1, provider.SubscriptionCreates);
    }

    private static Task<HttpResponseMessage> SignUp(HttpClient client, string plan = "fixture-plan") =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private static async Task Login(HttpClient client, string username)
    {
        using var result = await client.PostAsJsonAsync("api/authenticate", new { username, password = "Pass@word1" });
        result.EnsureSuccessStatusCode();
        var body = await result.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(body.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new("Bearer", body.GetProperty("token").GetString());
    }

    private sealed class BillingFactory(ProviderStub stub) : WebApplicationFactory<Program>
    {
        private readonly string _database = Guid.NewGuid().ToString("N");

        protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.UseEnvironment("Testing")
            .ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.RemoveAll<CatalogContext>();
                services.RemoveAll<AppIdentityDbContext>();
                services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase("Catalog-" + _database));
                services.AddDbContext<AppIdentityDbContext>(o => o.UseInMemoryDatabase("Identity-" + _database));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => stub);
            });
    }

    private sealed class ProviderStub : HttpMessageHandler
    {
        public string? DropAfterCommit { get; init; }
        public bool HoldSubscription { get; init; }
        public bool HoldCustomer { get; init; }
        public bool FillCatalog { get; init; }
        public TaskCompletionSource CustomerArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCustomer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool HideSubscription;
        public TaskCompletionSource SubscriptionArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSubscription { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CustomerCreates;
        public int SubscriptionCreates;
        private volatile string? _customer;
        private volatile string? _subscription;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual("fixture-key-not-a-secret:x", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
            Assert.IsTrue(path.StartsWith("/gateway/", StringComparison.Ordinal), path);
            var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split('&').SingleOrDefault(q => q.StartsWith("?reference="))?.Split('=', 2)[1] ?? "");
            if (FillCatalog && path.StartsWith("/gateway/product_families/", StringComparison.Ordinal))
            {
                var page = int.Parse(request.RequestUri.Query.TrimStart('?').Split('&').Single(q => q.StartsWith("page=")).Split('=')[1]);
                return Reply(200, JsonSerializer.Serialize(Enumerable.Range((page - 1) * 100, 100).Select(i => new
                {
                    product = new { handle = $"plan-{i}", name = "Fixture plan", price_in_cents = 2900, interval = 1, interval_unit = "month", require_credit_card = false }
                })));
            }
            var customer = _customer;
            var subscription = _subscription;
            var (status, body) = (path[8..], request.Method.Method) switch
            {
                ("/site.json", "GET") => (200, """{"site":{"subdomain":"fixture-billing","test":true,"currency":"USD","relationship_invoicing_enabled":true}}"""),
                ("/product_families/handle:fixture-family/products.json", "GET") => (200, """[{"product":{"handle":"fixture-plan","name":"Fixture plan","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false}}]"""),
                ("/customers/lookup.json", "GET") => customer is not null && reference == customer ? (200, Customer(customer)) : (404, ""),
                ("/subscriptions/lookup.json", "GET") => !HideSubscription && subscription is not null && reference == subscription
                    ? (200, Subscription(subscription, customer!)) : (404, ""),
                ("/customers/11/subscriptions.json", "GET") => !HideSubscription && subscription is not null
                    ? (200, "[" + Subscription(subscription, customer!) + "]") : (200, "[]"),
                (_, "POST") => (0, ""),
                _ => throw new AssertFailedException($"Unexpected provider operation: {request.Method} {path}")
            };
            if (status != 0) return Reply(status, body);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            if (path == "/gateway/customers.json")
            {
                Interlocked.Increment(ref CustomerCreates);
                var input = doc.RootElement.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", input.GetProperty("email").GetString());
                if (HoldCustomer)
                {
                    CustomerArrived.TrySetResult();
                    await ReleaseCustomer.Task.WaitAsync(ct);
                }
                _customer = input.GetProperty("reference").GetString()!;
                if (DropAfterCommit == "customer") throw new HttpRequestException("Customer response lost");
                return Reply(201, Customer(_customer));
            }
            Assert.AreEqual("/gateway/subscriptions.json", path);
            Interlocked.Increment(ref SubscriptionCreates);
            var signup = doc.RootElement.GetProperty("subscription");
            Assert.AreEqual("fixture-plan", signup.GetProperty("product_handle").GetString());
            Assert.AreEqual(11, signup.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
            if (HoldSubscription)
            {
                SubscriptionArrived.TrySetResult();
                await ReleaseSubscription.Task.WaitAsync(ct);
            }
            _subscription = signup.GetProperty("reference").GetString()!;
            if (DropAfterCommit == "subscription") throw new HttpRequestException("Subscription response lost");
            return Reply(201, Subscription(_subscription, _customer!));
        }

        private static string Customer(string reference) => $$"""{"customer":{"id":11,"reference":"{{reference}}"} }""";
        private static string Subscription(string reference, string customer) => $$"""
            {"subscription":{"id":22,"reference":"{{reference}}","customer":{"id":11,"reference":"{{customer}}"},"product":{"handle":"fixture-plan","name":"Fixture plan"},"state":"active","product_price_in_cents":2900,"currency":"USD","next_assessment_at":"2030-05-01T00:00:00Z"} }
            """;
        private static HttpResponseMessage Reply(int status, string body) => new((HttpStatusCode)status)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
