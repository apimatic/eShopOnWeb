using System;
using System.Collections.Concurrent;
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
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public sealed class SubscriptionEndpointsTests
{
    [TestMethod]
    public async Task AuthenticatedShopperCanBrowseAndSubscribe_WithoutExposingAnotherAccount()
    {
        var maxio = new MaxioStub();
        using var app = CreateApp(maxio);
        using var anonymous = NewClient(app);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Enroll(anonymous)).StatusCode);

        using var shopper = await Authenticate(app, "demouser@microsoft.com");
        var catalog = await shopper.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        Assert.IsTrue(catalog!.IsComplete);
        Assert.AreEqual("sample-plan", catalog.Plans.Single().PlanHandle);
        Assert.AreEqual(1234L, catalog.Plans.Single().PriceInCents);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Enroll(shopper, "archived-plan")).StatusCode);
        Assert.AreEqual(0, maxio.CustomerWrites);
        Assert.AreEqual(0, maxio.SubscriptionWrites);

        var created = await Enroll(shopper);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        Assert.AreEqual("/api/my-subscriptions", created.Headers.Location?.AbsolutePath);
        var subscription = (await created.Content.ReadFromJsonAsync<BillingSubscription>())!;
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(1234L, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingDate);
        Assert.AreEqual(HttpStatusCode.OK, (await Enroll(shopper)).StatusCode);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);

        var mine = await shopper.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(subscription.Id, mine!.Subscriptions.Single().Id);
        using var other = await Authenticate(app, "admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ConcurrentEnrollmentsCannotSendTheSameWriteTwice(bool blockCustomer)
    {
        var maxio = new MaxioStub { BeforeCustomer = blockCustomer ? new Gate() : null, BeforeSubscription = blockCustomer ? null : new Gate() };
        var gate = maxio.BeforeCustomer ?? maxio.BeforeSubscription!;
        using var app = CreateApp(maxio);
        using var shopper = await Authenticate(app, "demouser@microsoft.com");
        var first = Enroll(shopper);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var second = await Enroll(shopper);
            Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
            Assert.AreEqual("pending_confirmation", (await second.Content.ReadFromJsonAsync<PendingSubscription>())!.Status);
        }
        finally { gate.Release.TrySetResult(); }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Enroll(shopper)).StatusCode);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task LossAfterCommitIsReconciledByLookup_WithoutResending(string operation)
    {
        var maxio = new MaxioStub { DropAfterCommit = operation };
        using var app = CreateApp(maxio);
        using var shopper = await Authenticate(app, "demouser@microsoft.com");
        var response = await Enroll(shopper);
        Assert.AreEqual(operation == "customer" ? HttpStatusCode.Created : HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("active", (await response.Content.ReadFromJsonAsync<BillingSubscription>())!.State);
        Assert.AreEqual(HttpStatusCode.OK, (await Enroll(shopper)).StatusCode);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task AnUnresolvedWriteIsNotRetriedOnASeparateRequest()
    {
        var maxio = new MaxioStub { DropBeforeCommit = true };
        using var app = CreateApp(maxio);
        using var shopper = await Authenticate(app, "demouser@microsoft.com");
        Assert.AreEqual(HttpStatusCode.Accepted, (await Enroll(shopper)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Enroll(shopper)).StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> CreateApp(MaxioStub maxio) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.UseEnvironment("Development")
            .UseSetting("UseOnlyInMemoryDatabase", "true")
            .UseSetting("Maxio:ApiKey", "fixture-key")
            .UseSetting("Maxio:Subdomain", "unused-subdomain")
            .UseSetting("Maxio:ProductFamilyHandle", "fixture-family")
            .UseSetting("Maxio:BaseUrl", "https://billing.example.test/forwarder")
            .ConfigureServices(services =>
            {
                var root = new InMemoryDatabaseRoot();
                services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase("Catalog", root).Options);
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase("Identity", root).Options);
                services.AddHttpClient("MaxioBilling").ConfigurePrimaryHttpMessageHandler(() => maxio);
            }));

    private static HttpClient NewClient(WebApplicationFactory<Program> app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
    });

    private static async Task<HttpClient> Authenticate(WebApplicationFactory<Program> app, string username)
    {
        var client = NewClient(app);
        var auth = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        Assert.AreEqual(HttpStatusCode.OK, auth.StatusCode);
        var body = await auth.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(body.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return client;
    }

    private static Task<HttpResponseMessage> Enroll(HttpClient client, string planHandle = "sample-plan") =>
        client.PostAsJsonAsync("/api/subscriptions", new { planHandle });

    private sealed class Gate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task WaitAsync(CancellationToken token)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(token);
        }
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _customers = new();
        private readonly ConcurrentDictionary<string, (int CustomerId, JsonElement Envelope)> _subscriptions = new();
        private int _customerWrites;
        private int _subscriptionWrites;
        public int CustomerWrites => _customerWrites;
        public int SubscriptionWrites => _subscriptionWrites;
        public Gate? BeforeCustomer { get; init; }
        public Gate? BeforeSubscription { get; init; }
        public string? DropAfterCommit { get; init; }
        public bool DropBeforeCommit { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);
            Assert.IsTrue(uri.AbsolutePath.StartsWith("/forwarder/", StringComparison.Ordinal));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-key:x")), request.Headers.Authorization?.Parameter);
            var query = QueryHelpers.ParseQuery(uri.Query);
            var path = Uri.UnescapeDataString(uri.AbsolutePath["/forwarder".Length..]);
            if (path == "/site.json")
                return Reply("""{"site":{"id":1,"currency":"USD","test":true,"relationship_invoicing_enabled":true}}""");
            if (path == "/product_families/handle:fixture-family/products.json")
                return Reply("""[{"product":{"handle":"sample-plan","name":"Sample","price_in_cents":1234,"interval":1,"interval_unit":"month"}},{"product":{"handle":"archived-plan","name":"Old","price_in_cents":100,"interval":1,"interval_unit":"month","archived_at":"2025-01-01T00:00:00Z"}}]""");
            if (path == "/customers/lookup.json")
            {
                var reference = query["reference"].ToString();
                return _customers.TryGetValue(reference, out var id) ? Customer(reference, id) : Missing();
            }
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                var id = Interlocked.Increment(ref _customerWrites);
                if (BeforeCustomer != null) await BeforeCustomer.WaitAsync(ct);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var customer = body.RootElement.GetProperty("customer");
                var reference = customer.GetProperty("reference").GetString()!;
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                Assert.IsTrue(_customers.TryAdd(reference, id));
                if (DropAfterCommit == "customer") throw new HttpRequestException("simulated connection reset");
                return Customer(reference, id);
            }
            if (path == "/subscriptions/lookup.json")
                return _subscriptions.TryGetValue(query["reference"].ToString(), out var match) ? Reply(match.Envelope.GetRawText()) : Missing();
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Get)
            {
                Assert.IsTrue(int.TryParse(query["customer_id"], out var id));
                return Reply(JsonSerializer.Serialize(_subscriptions.Values.Where(x => x.CustomerId == id).Select(x => x.Envelope)));
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                var id = Interlocked.Increment(ref _subscriptionWrites);
                if (BeforeSubscription != null) await BeforeSubscription.WaitAsync(ct);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var subscription = body.RootElement.GetProperty("subscription");
                var reference = subscription.GetProperty("reference").GetString()!;
                var customerId = subscription.GetProperty("customer_id").GetInt32();
                Assert.AreEqual("sample-plan", subscription.GetProperty("product_handle").GetString());
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                Assert.IsTrue(_customers.Values.Contains(customerId));
                if (DropBeforeCommit) throw new HttpRequestException("simulated connection reset without known outcome");

                var response = JsonSerializer.SerializeToElement(new { subscription = new
                {
                    id, reference, customer = new { id = customerId },
                    product = new { handle = "sample-plan", name = "Sample", interval = 1, interval_unit = "month" },
                    product_price_in_cents = 1234, currency = "USD", state = "active", current_period_ends_at = "2030-02-01T00:00:00Z"
                }});
                Assert.IsTrue(_subscriptions.TryAdd(reference, (customerId, response)));
                if (DropAfterCommit == "subscription") throw new HttpRequestException("simulated connection reset");
                return Reply(response.GetRawText(), HttpStatusCode.Created);
            }
            throw new AssertFailedException($"Unexpected SDK request: {request.Method} {path}");
        }

        private static HttpResponseMessage Customer(string reference, int id) =>
            Reply(JsonSerializer.Serialize(new { customer = new { id, reference } }));
        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
        private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}
