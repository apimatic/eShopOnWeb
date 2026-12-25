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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointTests
{
    [TestMethod]
    public async Task ConcurrentRequestsShareOneCustomerAndOneEnrollment()
    {
        using var maxio = new StubMaxio();
        using var factory = CreateFactory(maxio);
        using var client = CreateClient(factory);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        await Authenticate(client, "demouser@microsoft.com");

        var plans = await client.GetFromJsonAsync<SubscriptionPlans>("/api/subscription-plans");
        Assert.IsTrue(plans!.IsComplete);
        Assert.AreEqual("monthly", plans.Items.Single().ProductHandle);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Enroll(client, "other-family")).StatusCode);
        Assert.AreEqual(0, maxio.CustomerPosts);

        await Task.WhenAll(Enroll(client), Enroll(client));
        var replay = await Enroll(client);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var subscription = await replay.Content.ReadFromJsonAsync<SubscriptionView>();
        Assert.AreEqual(2900L, subscription!.PriceInCents);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);
        Assert.AreEqual(1, maxio.CustomerPosts);
        Assert.AreEqual(1, maxio.SubscriptionPosts);
        var mine = await client.GetFromJsonAsync<MySubscriptions>("/api/my-subscriptions");
        Assert.AreEqual(subscription.Id, mine!.Items.Single().Id);
        Assert.AreEqual(0, mine.PendingProductHandles.Count);

        using var other = CreateClient(factory);
        await Authenticate(other, "admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<MySubscriptions>("/api/my-subscriptions"))!.Items.Count);
    }

    [TestMethod]
    public async Task LostResponsesForBothCreatesAreReconciledWithoutResending()
    {
        using var maxio = new StubMaxio { DropCustomerResponse = true, DropSubscriptionResponse = true };
        using var factory = CreateFactory(maxio);
        using var client = CreateClient(factory);
        await Authenticate(client, "demouser@microsoft.com");
        var response = await Enroll(client);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(302, (await response.Content.ReadFromJsonAsync<SubscriptionView>())!.Id);
        Assert.AreEqual(1, maxio.CustomerPosts);
        Assert.AreEqual(1, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnconfirmedWriteRemainsPendingUntilProviderCanConfirmIt()
    {
        using var maxio = new StubMaxio { DropSubscriptionResponse = true, HideSubscriptions = true };
        using var factory = CreateFactory(maxio);
        using var client = CreateClient(factory);
        await Authenticate(client, "demouser@microsoft.com");
        Assert.AreEqual(HttpStatusCode.Accepted, (await Enroll(client)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Enroll(client)).StatusCode);
        var pending = await client.GetFromJsonAsync<MySubscriptions>("/api/my-subscriptions");
        Assert.AreEqual("monthly", pending!.PendingProductHandles.Single());
        Assert.AreEqual(1, maxio.SubscriptionPosts);
        maxio.HideSubscriptions = false;
        var resolved = await client.GetFromJsonAsync<MySubscriptions>("/api/my-subscriptions");
        Assert.AreEqual(302, resolved!.Items.Single().Id);
        Assert.AreEqual(0, resolved.PendingProductHandles.Count);
    }

    private static WebApplicationFactory<Program> CreateFactory(StubMaxio maxio)
    {
        var identityOptions = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase($"BillingTests-{Guid.NewGuid()}").Options;
        return new WebApplicationFactory<Program>().WithWebHostBuilder(host => host.UseEnvironment("Testing")
            .UseSetting("UseOnlyInMemoryDatabase", "true")
            .UseSetting("Maxio:ApiKey", "stub-key")
            .UseSetting("Maxio:Subdomain", "billing-fixture")
            .UseSetting("Maxio:ProductFamilyHandle", "test-family")
            .UseSetting("Maxio:BaseUrl", "https://billing.example.invalid/prefix")
            .ConfigureServices(services =>
            {
                services.AddSingleton(identityOptions);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio);
            }));
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static async Task Authenticate(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }

    private static Task<HttpResponseMessage> Enroll(HttpClient client, string productHandle = "monthly") =>
        client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    private sealed class StubMaxio : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, string> _customers = new();
        private readonly ConcurrentDictionary<string, string> _subscriptions = new();
        public bool DropCustomerResponse { get; init; }
        public bool DropSubscriptionResponse { get; init; }
        public volatile bool HideSubscriptions;
        public int CustomerPosts;
        public int SubscriptionPosts;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("billing.example.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            var path = request.RequestUri.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            HttpResponseMessage result;
            if (request.Method == HttpMethod.Post)
            {
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                await Task.Delay(50, ct); // Keep the outbound write open while the other HTTP request contends for it.
                if (path == "/prefix/customers.json")
                {
                    Interlocked.Increment(ref CustomerPosts);
                    var body = doc.RootElement.GetProperty("customer");
                    var reference = body.GetProperty("reference").GetString()!;
                    var json = JsonSerializer.Serialize(new { customer = new { id = 500, reference } });
                    Assert.IsTrue(_customers.TryAdd(reference, json));
                    if (DropCustomerResponse) throw new HttpRequestException("Customer committed, then response connection dropped.");
                    result = Json(json, HttpStatusCode.Created);
                }
                else
                {
                    Assert.AreEqual("/prefix/subscriptions.json", path);
                    Interlocked.Increment(ref SubscriptionPosts);
                    var body = doc.RootElement.GetProperty("subscription");
                    var reference = body.GetProperty("reference").GetString()!;
                    Assert.AreEqual("monthly", body.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                    Assert.AreEqual(500, body.GetProperty("customer_id").GetInt32());
                    Assert.IsFalse(body.TryGetProperty("payment_profile_attributes", out _));
                    var json = JsonSerializer.Serialize(new { subscription = new
                    {
                        id = 302, reference, customer = new { id = 500 }, product = new { handle = "monthly", name = "Monthly" },
                        product_price_in_cents = 2900, currency = "USD", state = "active", current_period_ends_at = "2027-01-25T00:00:00Z"
                    } });
                    Assert.IsTrue(_subscriptions.TryAdd(reference, json));
                    if (DropSubscriptionResponse) throw new HttpRequestException("Subscription committed, then response connection dropped.");
                    result = Json(json, HttpStatusCode.Created);
                }
            }
            else
            {
                result = path switch
                {
                    "/prefix/site.json" => Json("""{"site":{"subdomain":"billing-fixture","currency":"USD","test":true,"relationship_invoicing_enabled":true}}"""),
                    "/prefix/products.json" when query["page"] == "1" => Json("""[{"product":{"handle":"other-family","product_family":{"handle":"other"}}}]"""),
                    "/prefix/products.json" when query["page"] == "2" => Json("""[{"product":{"handle":"monthly","name":"Monthly","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false,"product_family":{"handle":"test-family"}}}]"""),
                    "/prefix/products.json" => Json("[]"),
                    "/prefix/customers/lookup.json" when _customers.TryGetValue(query["reference"]!, out var customer) => Json(customer),
                    "/prefix/subscriptions/lookup.json" when !HideSubscriptions && _subscriptions.TryGetValue(query["reference"]!, out var subscription) => Json(subscription),
                    "/prefix/customers/500/subscriptions.json" => Json(HideSubscriptions ? "[]" : "[" + string.Join(",", _subscriptions.Values) + "]"),
                    _ => Json("{}", HttpStatusCode.NotFound)
                };
            }
            result.RequestMessage = request;
            return result;
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
