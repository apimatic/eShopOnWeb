using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOneSubscription()
    {
        var backend = new FakeMaxio();
        using var app = CreateApp(backend);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        await Authenticate(client);
        var first = client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        var second = client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        await Task.WhenAll(first, second);
        Assert.IsTrue(first.Result.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted);
        Assert.IsTrue(second.Result.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted);
        var retry = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(1, backend.SubscriptionCreates);
        var body = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual(23, body.GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task LostCreateResponseIsReconciledWithoutAnotherCreate()
    {
        var backend = new FakeMaxio { LoseCreateResponse = true };
        using var app = CreateApp(backend);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await Authenticate(client);
        var first = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        var retry = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(1, backend.SubscriptionCreates);
    }

    [TestMethod]
    public async Task UnknownOutcomeIsNotResentWhenLookupIsEmpty()
    {
        var backend = new FakeMaxio { LoseCreateResponse = true, HideSubscription = true };
        using var app = CreateApp(backend);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await Authenticate(client);
        var first = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        var retry = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.Accepted, retry.StatusCode);
        Assert.AreEqual(1, backend.SubscriptionCreates);
    }

    private static WebApplicationFactory<Program> CreateApp(FakeMaxio backend) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["UseOnlyInMemoryDatabase"] = "true", ["Maxio:ApiKey"] = "fake-key", ["Maxio:Subdomain"] = "fake", ["Maxio:ProductFamilyHandle"] = "family", ["Maxio:BaseUrl"] = "http://localhost:1/" + Guid.NewGuid().ToString("N")
        }));
        builder.ConfigureServices(services => services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => backend));
    });

    private static async Task Authenticate(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/authenticate", new { username = "demouser@microsoft.com", password = "Pass@word1" });
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(body.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, long> _customers = new();
        private readonly ConcurrentDictionary<string, long> _subscriptions = new();
        private int _creates;
        public int SubscriptionCreates => _creates;
        public bool LoseCreateResponse { get; set; }
        public bool HideSubscription { get; set; }
        private static HttpResponseMessage Reply(HttpStatusCode status, string body = "{}") => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        private static string SubscriptionJson(string reference) => JsonSerializer.Serialize(new { subscription = new { id = 23, reference, state = "active", product_price_in_cents = 2900, currency = "USD", current_period_ends_at = "2027-02-01T00:00:00Z", payment_collection_method = "remittance", customer = new { id = 7 }, product = new { handle = "plan", name = "Plan", product_family = new { handle = "family" } } } });
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            if (path.EndsWith("/site.json")) return Reply(HttpStatusCode.OK, "{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}} ");
            if (path.EndsWith("/products.json")) return Reply(HttpStatusCode.OK, "[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            if (path.EndsWith("/customers/lookup.json")) return _customers.ContainsKey(query["reference"]!) ? Reply(HttpStatusCode.OK, "{\"customer\":{\"id\":7}}") : Reply(HttpStatusCode.NotFound);
            if (path.EndsWith("/customers.json"))
            {
                var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var reference = json.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                return _customers.TryAdd(reference, 7) ? Reply(HttpStatusCode.OK, "{\"customer\":{\"id\":7}}") : Reply(HttpStatusCode.UnprocessableEntity);
            }
            if (path.EndsWith("/subscriptions/lookup.json")) return _subscriptions.ContainsKey(query["reference"]!) ? Reply(HttpStatusCode.OK, SubscriptionJson(query["reference"]!)) : Reply(HttpStatusCode.NotFound);
            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref _creates);
                var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var subscription = json.RootElement.GetProperty("subscription");
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                var reference = subscription.GetProperty("reference").GetString()!;
                if (!HideSubscription) _subscriptions[reference] = 23;
                await Task.Delay(100, cancellationToken);
                if (LoseCreateResponse) throw new HttpRequestException("Simulated lost response");
                return Reply(HttpStatusCode.Created, SubscriptionJson(reference));
            }
            return Reply(HttpStatusCode.NotFound);
        }
    }
}
