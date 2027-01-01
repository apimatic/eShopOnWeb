using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static WebApplicationFactory<Program> CreateApplication(FakeMaxio fake)
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));
        var database = Guid.NewGuid().ToString();
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:SigningKey"] = key,
                ["UseOnlyInMemoryDatabase"] = "true"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(database));
                services.AddScoped(_ => new MaxioClient(new HttpClient(fake, false), Options.Create(new MaxioOptions
                {
                    ApiKey = "test-only", BaseUrl = "https://maxio.invalid/", ProductFamilyHandle = "family"
                }), NullLogger<MaxioClient>.Instance));
            });
        });
    }

    private static async Task Login(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);
    }

    [TestMethod]
    public async Task SubscribeReturnsCurrentBillingDataAndIsIsolatedByUser()
    {
        using var fake = new FakeMaxio();
        using var app = CreateApplication(fake);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        await Login(client, "demouser@microsoft.com");
        var plans = await client.GetFromJsonAsync<Plan[]>("api/subscription-plans");
        Assert.AreEqual(1, plans!.Length);
        Assert.AreEqual("basic", plans[0].Handle);
        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" });
        first.EnsureSuccessStatusCode();
        var firstSubscription = await first.Content.ReadFromJsonAsync<Subscription>();
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" });
        second.EnsureSuccessStatusCode();
        var repeated = await second.Content.ReadFromJsonAsync<Subscription>();
        Assert.AreEqual(firstSubscription!.Id, repeated!.Id);
        Assert.AreEqual(2900L, firstSubscription.PriceInCents);
        Assert.AreEqual("active", firstSubscription.State);
        Assert.AreEqual("remittance", firstSubscription.PaymentCollectionMethod);
        Assert.IsNotNull(firstSubscription.NextBillingDate);
        Assert.AreEqual(1, fake.SignupCount);
        Assert.AreEqual(1, (await client.GetFromJsonAsync<Subscription[]>("api/my-subscriptions"))!.Length);
        await Login(client, "admin@microsoft.com");
        Assert.AreEqual(0, (await client.GetFromJsonAsync<Subscription[]>("api/my-subscriptions"))!.Length);
    }

    [TestMethod]
    public async Task UnknownCreateOutcomeIsReconciledWithoutAnotherCreate()
    {
        using var fake = new FakeMaxio { LoseSignupResponse = true };
        using var app = CreateApplication(fake);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(client, "demouser@microsoft.com");
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" })).StatusCode);
        var retry = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(1, fake.SignupCount);
    }

    [TestMethod]
    public async Task UnprocessableSignupIsReconciledWithoutAnotherCreate()
    {
        using var fake = new FakeMaxio { ReturnUnprocessable = true };
        using var app = CreateApplication(fake);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(client, "demouser@microsoft.com");
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" })).StatusCode);
        Assert.AreEqual(1, fake.SignupCount);
    }

    [TestMethod]
    public void SqlServerMigrationIncludesSignupReservations()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=Unused;Integrated Security=true;TrustServerCertificate=true")
            .Options;
        using var db = new AppIdentityDbContext(options);
        var script = db.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionSignups]");
    }

    [TestMethod]
    public async Task SimultaneousSignupsIssueOnlyOneCreate()
    {
        using var fake = new FakeMaxio { DelaySignup = true };
        using var app = CreateApplication(fake);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(client, "demouser@microsoft.com");
        var responses = await Task.WhenAll(client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" }),
            client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" }));
        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.Conflict));
        Assert.AreEqual(1, fake.SignupCount);
        var retry = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, long> _customers = new();
        private readonly ConcurrentDictionary<string, object> _subscriptions = new();
        private long _customerIds;
        private int _signupCount;
        public int SignupCount => _signupCount;
        public bool LoseSignupResponse { get; set; }
        public bool DelaySignup { get; set; }
        public bool ReturnUnprocessable { get; set; }

        private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/site.json") return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
            if (path.Contains("/products.json")) return Json(new object[]
            {
                new { product = new { handle = "basic", name = "Basic", price_in_cents = 2900, interval = 1, interval_unit = "month", require_credit_card = false } },
                new { product = new { handle = "card-only", name = "Card only", price_in_cents = 500, interval = 1, interval_unit = "month", require_credit_card = true } }
            });
            if (path == "/customers/lookup.json")
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query.Substring("?reference=".Length));
                return _customers.TryGetValue(reference, out var id) ? Json(new { customer = new { id, reference } }) : Json(new { }, HttpStatusCode.NotFound);
            }
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                var id = _customers.GetOrAdd(reference, _ => Interlocked.Increment(ref _customerIds));
                return Json(new { customer = new { id, reference } });
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                if (DelaySignup) await Task.Delay(250, cancellationToken);
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var subscription = body.RootElement.GetProperty("subscription");
                var reference = subscription.GetProperty("reference").GetString()!;
                var customerId = subscription.GetProperty("customer_id").GetInt64();
                Interlocked.Increment(ref _signupCount);
                var entry = new { id = 42, state = "active", currency = "USD", product_price_in_cents = 2900, current_period_ends_at = "2027-02-01T00:00:00Z", payment_collection_method = subscription.GetProperty("payment_collection_method").GetString(), customer = new { id = customerId }, product = new { handle = "basic", name = "Basic" } };
                _subscriptions[reference] = entry;
                if (LoseSignupResponse) throw new HttpRequestException("Simulated lost response");
                if (ReturnUnprocessable) return Json(new { errors = new[] { "Simulated uncertain rejection" } }, HttpStatusCode.UnprocessableEntity);
                return Json(new { subscription = entry });
            }
            if (path == "/subscriptions/lookup.json")
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query.Substring("?reference=".Length));
                return _subscriptions.TryGetValue(reference, out var entry) ? Json(new { subscription = entry }) : Json(new { }, HttpStatusCode.NotFound);
            }
            if (path == "/subscriptions/42.json") return Json(new { subscription = _subscriptions.Values.Single() });
            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Get)
                return Json(_subscriptions.Values.Select(x => new { subscription = x }).ToArray());
            return Json(new { }, HttpStatusCode.NotFound);
        }
    }
}
