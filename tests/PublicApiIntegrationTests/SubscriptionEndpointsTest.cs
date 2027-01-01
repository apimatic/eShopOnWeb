using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task ConcurrentEnrollmentCreatesOnlyOneSubscription()
    {
        using var billing = new FakeBilling();
        using var app = App(billing);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        await Authenticate(client);
        var first = client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        var second = client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        var responses = await Task.WhenAll(first, second);
        Assert.AreEqual(HttpStatusCode.OK, responses[0].StatusCode, await responses[0].Content.ReadAsStringAsync() + " " + responses[0].Headers.WwwAuthenticate);
        Assert.AreEqual(HttpStatusCode.OK, responses[1].StatusCode);
        using var a = JsonDocument.Parse(await responses[0].Content.ReadAsStringAsync());
        using var b = JsonDocument.Parse(await responses[1].Content.ReadAsStringAsync());
        Assert.AreEqual(a.RootElement.GetProperty("id").GetInt64(), b.RootElement.GetProperty("id").GetInt64());
        Assert.AreEqual(1, billing.CustomerCreates);
        Assert.AreEqual(1, billing.SubscriptionCreates);
    }

    [TestMethod]
    public async Task PlansAndEnrollmentAreRestrictedToAvailableFamilyProducts()
    {
        using var billing = new FakeBilling();
        using var app = App(billing);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Authenticate(client);
        using var plans = JsonDocument.Parse(await client.GetStringAsync("/api/subscription-plans"));
        Assert.AreEqual(1, plans.RootElement.GetArrayLength());
        Assert.AreEqual("plan", plans.RootElement[0].GetProperty("handle").GetString());
        var response = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "outside" });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, billing.CustomerCreates);
        Assert.AreEqual(0, billing.SubscriptionCreates);
    }

    [TestMethod]
    public async Task LostCreateResponseIsReconciledWithoutAnotherCreate()
    {
        using var billing = new FakeBilling { LoseCreateResponse = true };
        using var app = App(billing);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Authenticate(client);
        var first = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode, await first.Content.ReadAsStringAsync() + " " + first.Headers.WwwAuthenticate);
        var retry = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "plan" });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(1, billing.SubscriptionCreates);
    }

    [TestMethod]
    public void SqlMigrationCreatesDurableReservationTable()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseSqlServer("Server=localhost;Database=MigrationScriptOnly;Integrated Security=true;TrustServerCertificate=true")
            .Options;
        using var context = new AppIdentityDbContext(options);
        var script = context.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionAttempts]");
    }

    private static async Task Authenticate(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/authenticate", new
        {
            username = "demouser@microsoft.com",
            password = Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(payload.RootElement.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.RootElement.GetProperty("token").GetString());
    }

    private static WebApplicationFactory<Program> App(FakeBilling billing)
    {
        var databaseName = Guid.NewGuid().ToString();
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = "test-placeholder",
                ["Maxio:BaseUrl"] = "https://billing.invalid/proxy/v1",
                ["Maxio:ProductFamilyHandle"] = "family"
            }));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(databaseName));
                services.AddHttpClient("Maxio").ConfigurePrimaryHttpMessageHandler(() => billing);
            });
        });
    }

    private sealed class FakeBilling : HttpMessageHandler
    {
        public int CustomerCreates;
        public int SubscriptionCreates;
        public bool LoseCreateResponse;
        private bool _customerExists;
        private string? _reference;
        private const string Product = "{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\",\"archived_at\":null,\"require_credit_card\":false,\"product_family\":{\"handle\":\"family\"}}";
        private static readonly string OtherProduct = Product.Replace("\"plan\"", "\"outside\"").Replace("\"family\"", "\"other\"");
        private static readonly string CardProduct = Product.Replace("\"plan\"", "\"card\"").Replace("\"require_credit_card\":false", "\"require_credit_card\":true");
        private string Subscription => "{\"subscription\":{\"id\":12,\"state\":\"active\",\"product_price_in_cents\":2900,\"balance_in_cents\":2900,\"current_period_ends_at\":\"2027-02-01T00:00:00Z\",\"payment_collection_method\":\"remittance\",\"product\":" + Product + "}}";
        private static HttpResponseMessage Reply(HttpStatusCode status, string json = "{}") =>
            new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestPath = request.RequestUri!.AbsolutePath;
            Assert.IsTrue(requestPath.StartsWith("/proxy/v1/", StringComparison.Ordinal));
            var path = requestPath.Substring("/proxy/v1".Length);
            if (path == "/products/handle/plan.json") return Reply(HttpStatusCode.OK, "{\"product\":" + Product + "}");
            if (path == "/products/handle/outside.json") return Reply(HttpStatusCode.OK, "{\"product\":" + OtherProduct + "}");
            if (path == "/products.json") return Reply(HttpStatusCode.OK, request.RequestUri.Query.Contains("page=1&")
                ? "[{\"product\":" + Product + "},{\"product\":" + OtherProduct + "},{\"product\":" + CardProduct + "}]" : "[]");
            if (path == "/site.json") return Reply(HttpStatusCode.OK, "{\"site\":{\"currency\":\"USD\",\"relationship_invoicing_enabled\":true}}");
            if (path == "/customers/lookup.json")
                return _customerExists ? Reply(HttpStatusCode.OK, "{\"customer\":{\"id\":7}}") : Reply(HttpStatusCode.NotFound);
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerCreates++;
                _customerExists = true;
                return Reply(HttpStatusCode.Created, "{\"customer\":{\"id\":7}}");
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                SubscriptionCreates++;
                using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _reference = doc.RootElement.GetProperty("subscription").GetProperty("reference").GetString();
                Assert.AreEqual(_reference, doc.RootElement.GetProperty("uniqueness_token").GetString());
                await Task.Delay(100, cancellationToken);
                if (LoseCreateResponse) throw new HttpRequestException("simulated lost response");
                return Reply(HttpStatusCode.Created, Subscription);
            }
            if (path == "/subscriptions/12.json") return Reply(HttpStatusCode.OK, Subscription);
            if (path == "/subscriptions/lookup.json")
                return _reference != null && request.RequestUri.Query.Contains(Uri.EscapeDataString(_reference))
                    ? Reply(HttpStatusCode.OK, Subscription) : Reply(HttpStatusCode.NotFound);
            return Reply(HttpStatusCode.NotFound);
        }
    }
}
