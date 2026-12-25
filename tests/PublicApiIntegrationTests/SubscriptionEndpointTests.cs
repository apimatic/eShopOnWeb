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

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointTests
{
    [TestMethod]
    public async Task ListsOfferedPlansAndRejectsUnofferedHandleBeforeAnyWrite()
    {
        var stub = new BillingStub();
        using var host = CreateHost(stub);
        using var http = CreateClient(host);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await http.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await http.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(http)).StatusCode);
        await SignInAsync(http);
        var plans = await http.GetFromJsonAsync<SubscriptionPlans>("api/subscription-plans");
        Assert.IsTrue(plans!.IsComplete);
        Assert.AreEqual("test-plan", plans.Items.Single().ProductHandle);
        Assert.AreEqual(2500L, plans.Items.Single().PriceInCents);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(http, "archived")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(http, "outside-family")).StatusCode);
        Assert.AreEqual(0, stub.CustomerWrites + stub.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task ConcurrentRequestsNeverDispatchDuplicateWrites(string blockedWrite)
    {
        var stub = new BillingStub { BlockWrite = blockedWrite };
        using var host = CreateHost(stub);
        using var http = CreateClient(host);
        await SignInAsync(http);
        var first = Subscribe(http);
        await stub.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var concurrent = await Subscribe(http);
            Assert.AreEqual(HttpStatusCode.Accepted, concurrent.StatusCode);
            Assert.IsNotNull(concurrent.Headers.RetryAfter);
        }
        finally { stub.Resume.TrySetResult(); }

        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        var replay = await Subscribe(http);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var result = await replay.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(27, result!.SubscriptionId);
        Assert.AreEqual(1234L, result.PriceInCents); // Enrollment price is not the current offer price.
        Assert.AreEqual("active", result.State);
        Assert.AreEqual(DateTimeOffset.Parse("2026-12-31T00:00:00Z"), result.NextBillingAt);
        var account = await http.GetFromJsonAsync<MySubscriptions>("api/my-subscriptions");
        Assert.AreEqual(result, account!.Items.Single());
        using var other = CreateClient(host);
        await SignInAsync(other, "admin@microsoft.com");
        Assert.AreEqual(0, (await other.GetFromJsonAsync<MySubscriptions>("api/my-subscriptions"))!.Items.Count);
        Assert.AreEqual(1, stub.CustomerWrites);
        Assert.AreEqual(1, stub.SubscriptionWrites);
        Assert.AreEqual("remittance", stub.CollectionMethod);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task ConnectionLostAfterCommitRecoversByReferenceWithoutResend(string failedWrite)
    {
        var stub = new BillingStub { LoseResponseFor = failedWrite, RelationshipInvoicing = false };
        using var host = CreateHost(stub);
        using var http = CreateClient(host);
        await SignInAsync(http);
        var response = await Subscribe(http);
        Assert.AreEqual(failedWrite == "customer" ? HttpStatusCode.Created : HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(27, (await response.Content.ReadFromJsonAsync<SubscriptionDetails>())!.SubscriptionId);
        Assert.AreEqual(1, stub.CustomerWrites);
        Assert.AreEqual(1, stub.SubscriptionWrites);
        Assert.AreEqual("invoice", stub.CollectionMethod);
    }

    [TestMethod]
    public async Task UnconfirmedWriteIsNotResentEvenWhenLookupReturnsNothing()
    {
        var stub = new BillingStub { LoseResponseFor = "subscription", CommitBeforeFault = false };
        using var host = CreateHost(stub);
        using var http = CreateClient(host);
        await SignInAsync(http);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe(http)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe(http)).StatusCode);
        Assert.AreEqual(1, stub.SubscriptionWrites);
    }

    [TestMethod]
    public async Task IncompleteCatalogIsMarkedAndCannotAuthorizeAWrite()
    {
        var stub = new BillingStub { FullCatalog = true };
        using var host = CreateHost(stub);
        using var http = CreateClient(host);
        await SignInAsync(http);
        var plans = await http.GetFromJsonAsync<SubscriptionPlans>("api/subscription-plans");
        Assert.IsFalse(plans!.IsComplete);
        Assert.AreEqual(1000, plans.Items.Count);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe(http, "page-1-item-0")).StatusCode);
        Assert.AreEqual(0, stub.CustomerWrites + stub.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RetriesOnlyAfterAConfirmedRefusalNotAMalformedSuccess()
    {
        var stub = new BillingStub { RefuseFirstSubscription = true, MalformSubscriptionSuccess = true };
        using var host = CreateHost(stub);
        using var http = CreateClient(host);
        await SignInAsync(http);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Subscribe(http)).StatusCode);
        var recovered = await Subscribe(http);
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
        Assert.AreEqual(27, (await recovered.Content.ReadFromJsonAsync<SubscriptionDetails>())!.SubscriptionId);
        Assert.AreEqual(2, stub.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> CreateHost(BillingStub stub)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "sdk-stub-key", ["Maxio:Subdomain"] = "sdk-stub",
            ["Maxio:ProductFamilyHandle"] = "test-family", ["Maxio:BaseUrl"] = "https://sdk-stub.invalid/custom-base",
            ["UseOnlyInMemoryDatabase"] = "true"
        };
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            foreach (var (key, value) in settings) builder.UseSetting(key, value);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services =>
            {
                var databaseId = Guid.NewGuid().ToString("N");
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase("Catalog-" + databaseId));
                services.AddDbContext<AppIdentityDbContext>(o => o.UseInMemoryDatabase("Identity-" + databaseId));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => stub);
            });
        });
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> host) => host.CreateClient(new()
    { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    private static async Task SignInAsync(HttpClient client, string email = "demouser@microsoft.com")
    {
        var response = await client.PostAsJsonAsync("api/authenticate", new { username = email, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", data.GetProperty("token").GetString());
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string handle = "test-plan") =>
        client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle });

    private sealed class BillingStub : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, int> _customers = new();
        private readonly ConcurrentDictionary<string, (int Customer, string Json)> _subscriptions = new();
        public int CustomerWrites;
        public int SubscriptionWrites;
        public string? CollectionMethod;
        public string? BlockWrite { get; init; }
        public string? LoseResponseFor { get; init; }
        public bool CommitBeforeFault { get; init; } = true;
        public bool RelationshipInvoicing { get; init; } = true;
        public bool FullCatalog { get; init; }
        public bool RefuseFirstSubscription { get; init; }
        public bool MalformSubscriptionSuccess { get; init; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("sdk-stub.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            Assert.AreEqual(Convert.ToBase64String(Encoding.ASCII.GetBytes("sdk-stub-key:x")), request.Headers.Authorization.Parameter);
            const string prefix = "/custom-base";
            StringAssert.StartsWith(uri.AbsolutePath, prefix + "/");
            var path = Uri.UnescapeDataString(uri.AbsolutePath[prefix.Length..]);
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            if (path == "/site.json") return Json($$$"""{"site":{"id":100,"subdomain":"sdk-stub","currency":"USD","test":true,"relationship_invoicing_enabled":{{{(RelationshipInvoicing ? "true" : "false")}}}}}""");
            if (path == "/product_families/handle:test-family/products.json")
            {
                Assert.AreEqual("100", query["per_page"]);
                var products = FullCatalog ? Enumerable.Range(0, 100).Select(i => Offer($"page-{query["page"]}-item-{i}")).ToArray()
                    : new[] { Offer("test-plan"), Offer("archived", "\"archived_at\":\"2026-01-01T00:00:00Z\","), Offer("card-required", cardRequired: true) };
                return Json("[" + string.Join(",", products) + "]");
            }
            if (path == "/customers/lookup.json")
            {
                var key = query["reference"]!;
                return _customers.TryGetValue(key, out var id) ? Json(Customer(key, id)) : Missing();
            }
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                var count = Interlocked.Increment(ref CustomerWrites);
                var input = await ReadBody(request, "customer", ct);
                var key = input.GetProperty("reference").GetString()!;
                Assert.AreEqual("demouser@microsoft.com", input.GetProperty("email").GetString());
                await PauseIfNeeded("customer", ct);
                if (LoseResponseFor != "customer" || CommitBeforeFault) _customers.TryAdd(key, count);
                if (LoseResponseFor == "customer") throw new HttpRequestException("Simulated connection loss");
                return Json(Customer(key, count), HttpStatusCode.Created);
            }
            if (path == "/subscriptions/lookup.json")
                return _subscriptions.TryGetValue(query["reference"]!, out var sub) ? Json(sub.Json) : Missing();
            if (path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                var cust = int.Parse(path.Split('/')[2]);
                return Json("[" + string.Join(",", _subscriptions.Values.Where(s => s.Customer == cust).Select(s => s.Json)) + "]");
            }
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                var count = Interlocked.Increment(ref SubscriptionWrites);
                var input = await ReadBody(request, "subscription", ct);
                var key = input.GetProperty("reference").GetString()!;
                var cust = input.GetProperty("customer_id").GetInt32();
                var handle = input.GetProperty("product_handle").GetString();
                CollectionMethod = input.GetProperty("payment_collection_method").GetString();
                Assert.IsFalse(input.TryGetProperty("credit_card_attributes", out _));
                Assert.IsFalse(input.TryGetProperty("components", out _));
                await PauseIfNeeded("subscription", ct);
                if (RefuseFirstSubscription && count == 1) return Json("{}", HttpStatusCode.BadRequest);
                var json = $$$"""{"subscription":{"id":27,"reference":"{{{key}}}","customer":{"id":{{{cust}}}},"product":{"handle":"{{{handle}}}","name":"Test Plan","product_family":{"handle":"test-family"}},"state":"active","product_price_in_cents":1234,"currency":"USD","next_assessment_at":"2026-12-31T00:00:00Z"}}""";
                if (LoseResponseFor != "subscription" || CommitBeforeFault) _subscriptions.TryAdd(key, (cust, json));
                if (LoseResponseFor == "subscription") throw new HttpRequestException("Simulated connection loss");
                return Json(MalformSubscriptionSuccess ? "not-json" : json, HttpStatusCode.Created);
            }
            throw new InvalidOperationException($"Unexpected SDK operation {request.Method}: {path}");
        }

        private async Task PauseIfNeeded(string write, CancellationToken ct)
        {
            if (BlockWrite != write) return;
            Entered.TrySetResult();
            await Resume.Task.WaitAsync(ct);
        }

        private static async Task<JsonElement> ReadBody(HttpRequestMessage req, string key, CancellationToken ct)
        {
            using var json = JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
            return json.RootElement.GetProperty(key).Clone();
        }

        private static string Offer(string handle, string extra = "", bool cardRequired = false) =>
            $$$"""{"product":{ {{{extra}}} "handle":"{{{handle}}}","name":"Test Plan","price_in_cents":2500,"interval":1,"interval_unit":"month","require_credit_card":{{{(cardRequired ? "true" : "false")}}} }}""";
        private static string Customer(string reference, int id) => $$$"""{"customer":{"id":{{{id}}},"reference":"{{{reference}}}"}}""";
        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
