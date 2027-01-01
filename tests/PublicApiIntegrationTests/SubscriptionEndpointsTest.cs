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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static WebApplicationFactory<Program> Factory(FakeMaxio fake) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true", ["Jwt:SigningKey"] = AuthorizationConstants.JWT_SECRET_KEY,
                ["Maxio:ApiKey"] = "test-key", ["Maxio:BaseUrl"] = "http://localhost:1/" + fake.Prefix,
                ["Maxio:ProductFamilyHandle"] = "test-family"
            }));
            builder.ConfigureServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => fake));
        });

    private static async Task Login(HttpClient client, string username = "demouser@microsoft.com")
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", json.RootElement.GetProperty("token").GetString());
    }

    private static readonly object Request = new { planHandle = "test-plan", firstName = "Test", lastName = "User", acceptInvoiceBilling = true };

    [TestMethod]
    public void SqlServerMigrationIncludesTheDurableReservationTable()
    {
        using var db = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=MigrationScriptOnly;Trusted_Connection=True;TrustServerCertificate=True").Options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionEnrollments]");
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneSubscriptionAndKeepAccountsIsolated()
    {
        var fake = new FakeMaxio();
        using var factory = Factory(fake);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        await Login(client);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/subscription-plans")).StatusCode);
        var responses = await Task.WhenAll(client.PostAsJsonAsync("api/subscriptions", Request), client.PostAsJsonAsync("api/subscriptions", Request));
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted));
        using var retry = await client.PostAsJsonAsync("api/subscriptions", Request);
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        using var result = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        Assert.AreEqual("active", result.RootElement.GetProperty("state").GetString());
        Assert.AreEqual(1, fake.SubscriptionPosts);
        Assert.AreEqual(1, fake.CustomerCount);
        using var mine = JsonDocument.Parse(await client.GetStringAsync("api/my-subscriptions"));
        Assert.AreEqual(1, mine.RootElement.GetArrayLength());
        await Login(client, "admin@microsoft.com");
        using var other = JsonDocument.Parse(await client.GetStringAsync("api/my-subscriptions"));
        Assert.AreEqual(0, other.RootElement.GetArrayLength());
    }

    [TestMethod]
    public async Task UncertainSubmissionIsNeverSentTwice()
    {
        var fake = new FakeMaxio { FailSubscription = true };
        using var factory = Factory(fake);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(client);
        Assert.AreEqual(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("api/subscriptions", Request)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await client.PostAsJsonAsync("api/subscriptions", Request)).StatusCode);
        Assert.AreEqual(1, fake.SubscriptionPosts);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, long> _customers = new();
        private readonly ConcurrentDictionary<string, string> _subscriptions = new();
        private int _subscriptionPosts;
        public bool FailSubscription { get; init; }
        public string Prefix { get; } = "prefix" + Guid.NewGuid().ToString("N");
        public int SubscriptionPosts => _subscriptionPosts;
        public int CustomerCount => _customers.Count;
        private static readonly object Product = new { handle = "test-plan", name = "Test", price_in_cents = 2900,
            interval = 1, interval_unit = "month", require_credit_card = false,
            product_family = new { handle = "test-family" } };
        private static HttpResponseMessage Reply(HttpStatusCode code, object? value = null) => new(code)
        {
            Content = value == null ? null : JsonContent.Create(value)
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = "/prefix" + request.RequestUri!.AbsolutePath[(Prefix.Length + 1)..];
            var query = request.RequestUri.Query;
            string Reference() => Uri.UnescapeDataString(query[(query.IndexOf('=') + 1)..]);
            if (path == "/prefix/site.json") return Reply(HttpStatusCode.OK, new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
            if (path == "/prefix/product_families/handle:test-family/products.json") return Reply(HttpStatusCode.OK, new[] { new { product = Product } });
            if (path == "/prefix/customers/lookup.json")
                return _customers.TryGetValue(Reference(), out var id) ? Reply(HttpStatusCode.OK, new { customer = new { id, reference = Reference() } }) : Reply(HttpStatusCode.NotFound);
            if (path == "/prefix/customers.json" && request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                if (!_customers.TryAdd(reference, 12)) return Reply(HttpStatusCode.UnprocessableEntity);
                return Reply(HttpStatusCode.Created, new { customer = new { id = 12, reference } });
            }
            if (path == "/prefix/subscriptions/lookup.json")
                return _subscriptions.TryGetValue(Reference(), out var value) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(value, System.Text.Encoding.UTF8, "application/json") } : Reply(HttpStatusCode.NotFound);
            if (path == "/prefix/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                Interlocked.Increment(ref _subscriptionPosts);
                await Task.Delay(200, ct);
                if (FailSubscription) return Reply(HttpStatusCode.ServiceUnavailable);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                var subscription = body.RootElement.GetProperty("subscription");
                var reference = subscription.GetProperty("reference").GetString()!;
                var customerId = subscription.GetProperty("customer_id").GetInt64();
                var record = JsonSerializer.Serialize(new { subscription = new { id = 123, state = "active", product_price_in_cents = 2900,
                    current_period_ends_at = "2027-02-01T00:00:00Z", payment_collection_method = "remittance",
                    customer = new { id = customerId }, product = Product } });
                _subscriptions[reference] = record;
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(record, System.Text.Encoding.UTF8, "application/json") };
            }
            if (path == "/prefix/customers/12/subscriptions.json")
            {
                var list = _subscriptions.Values.Select(value => { using var document = JsonDocument.Parse(value); return document.RootElement.Clone(); }).ToArray();
                return Reply(HttpStatusCode.OK, list);
            }
            return Reply(HttpStatusCode.NotFound);
        }
    }
}
