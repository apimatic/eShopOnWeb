using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class EnrollmentTests
{
    [TestMethod]
    public void Sql_migration_contains_unique_enrollment_reservation()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>().UseSqlServer("Server=localhost;Database=Catalog;Integrated Security=true;TrustServerCertificate=true").Options;
        using var context = new CatalogContext(options);
        var script = context.GetService<IMigrator>().GenerateScript();
        StringAssert.Contains(script, "CREATE TABLE [SubscriptionEnrollments]");
        StringAssert.Contains(script, "CREATE UNIQUE INDEX [IX_SubscriptionEnrollments_Site_Family_UserId_ProductHandle]");
    }

    [TestMethod]
    public async Task Concurrent_signups_are_single_and_isolated_by_user()
    {
        var fake = new BillingHandler();
        using var app = App(fake);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        await Login(client, "demouser@microsoft.com");
        var plans = await client.GetFromJsonAsync<JsonArray>("api/subscription-plans");
        Assert.AreEqual("remittance", plans![0]!["paymentCollectionMethod"]!.GetValue<string>());
        var results = await Task.WhenAll(Subscribe(client), Subscribe(client));
        Assert.IsTrue(results.All(r => r.StatusCode == HttpStatusCode.OK));
        var a = await results[0].Content.ReadFromJsonAsync<JsonObject>();
        var b = await results[1].Content.ReadFromJsonAsync<JsonObject>();
        Assert.AreEqual(a!["id"]!.GetValue<long>(), b!["id"]!.GetValue<long>());
        Assert.AreEqual(1, fake.SubscriptionPosts);
        var mine = await client.GetFromJsonAsync<JsonArray>("api/my-subscriptions");
        Assert.AreEqual(1, mine!.Count);
        await Login(client, "admin@microsoft.com");
        mine = await client.GetFromJsonAsync<JsonArray>("api/my-subscriptions");
        Assert.AreEqual(0, mine!.Count);
    }

    [DataTestMethod]
    [DataRow(true, HttpStatusCode.OK)]
    [DataRow(false, HttpStatusCode.Conflict)]
    public async Task Lost_response_never_sends_a_second_creation(bool remoteCreated, HttpStatusCode retryStatus)
    {
        var fake = new BillingHandler { LoseResponse = true, CreateBeforeLoss = remoteCreated };
        using var app = App(fake);
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await Login(client, "demouser@microsoft.com");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(retryStatus, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, fake.SubscriptionPosts);
    }

    private static WebApplicationFactory<Program> App(BillingHandler fake) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("Development");
        builder.ConfigureTestServices(services =>
        {
            var database = Guid.NewGuid().ToString("N");
            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
            services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase("Catalog-" + database));
            services.AddDbContext<AppIdentityDbContext>(o => o.UseInMemoryDatabase("Identity-" + database));
            services.RemoveAll<MaxioClient>();
            services.AddScoped(_ => new MaxioClient(new HttpClient(fake, false), Options.Create(new MaxioOptions
            { ApiKey = "test", Subdomain = "test", ProductFamilyHandle = "family", BaseUrl = "https://billing.example/" })));
        });
    });

    private static async Task Login(HttpClient client, string user)
    {
        var r = await client.PostAsJsonAsync("api/authenticate", new { username = user, password = "Pass@word1" });
        r.EnsureSuccessStatusCode();
        var body = await r.Content.ReadFromJsonAsync<JsonObject>();
        Assert.IsTrue(body!["result"]!.GetValue<bool>(), "Authentication failed in the test host.");
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", body!["token"]!.GetValue<string>());
    }
    private static Task<HttpResponseMessage> Subscribe(HttpClient client) => client.PostAsJsonAsync("api/subscriptions", new { productHandle = "pro", firstName = "Demo", lastName = "User" });
}

internal sealed class BillingHandler : HttpMessageHandler
{
    private readonly Dictionary<string, JsonObject> _customers = new();
    private readonly Dictionary<string, JsonObject> _subscriptions = new();
    public bool LoseResponse { get; init; }
    public bool CreateBeforeLoss { get; init; }
    public int SubscriptionPosts { get; private set; }
    private int _nextCustomer = 10;
    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = JsonContent.Create(body) };
    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
        if (path == "/site.json") return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
        if (path.StartsWith("/product_families/")) return Json(new[] { new { product = new { handle = "pro", name = "Pro", price_in_cents = 29900, interval = 1, interval_unit = "month", require_credit_card = false } } });
        if (path == "/customers/lookup.json") return _customers.TryGetValue(query["reference"].ToString(), out var customer) ? Json(new { customer }) : NotFound();
        if (path == "/customers.json")
        {
            var data = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["customer"]!;
            var reference = data["reference"]!.GetValue<string>();
            var created = new JsonObject { ["id"] = _nextCustomer++, ["reference"] = reference };
            _customers.Add(reference, created);
            return Json(new { customer = created }, HttpStatusCode.Created);
        }
        if (path == "/subscriptions/lookup.json") return _subscriptions.TryGetValue(query["reference"].ToString(), out var subscription) ? Json(new { subscription }) : NotFound();
        if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
        {
            SubscriptionPosts++;
            var data = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!["subscription"]!;
            if (data["payment_collection_method"]!.GetValue<string>() != "remittance") return new(HttpStatusCode.UnprocessableEntity);
            var reference = data["reference"]!.GetValue<string>();
            var customerId = data["customer_id"]!.GetValue<int>();
            var customer = _customers.Values.Single(c => c["id"]!.GetValue<int>() == customerId);
            var created = new JsonObject { ["id"] = 123, ["reference"] = reference, ["customer"] = customer.DeepClone(), ["state"] = "active", ["currency"] = "USD", ["product_price_in_cents"] = 29900, ["current_period_ends_at"] = "2027-01-24T00:00:00Z", ["payment_collection_method"] = "remittance", ["product"] = new JsonObject { ["handle"] = "pro", ["name"] = "Pro", ["interval"] = 1, ["interval_unit"] = "month", ["product_family"] = new JsonObject { ["handle"] = "family" } } };
            if (!LoseResponse || CreateBeforeLoss) _subscriptions.Add(reference, created);
            if (LoseResponse) throw new HttpRequestException("Simulated lost response");
            return Json(new { subscription = created }, HttpStatusCode.Created);
        }
        if (path == "/subscriptions.json")
        {
            var id = int.Parse(query["customer_id"].ToString());
            return Json(_subscriptions.Values.Where(s => s["customer"]!["id"]!.GetValue<int>() == id).Select(s => new { subscription = s }).ToArray());
        }
        return NotFound();
    }
}
