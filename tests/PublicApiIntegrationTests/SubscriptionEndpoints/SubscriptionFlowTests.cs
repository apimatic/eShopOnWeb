using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task RequiresBearerTokenAndOnlyListsCurrentCardlessPlans()
    {
        var maxio = new FakeMaxio();
        using var app = App(maxio);
        using var client = app.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "pro" })).StatusCode);
        Assert.AreEqual(0, maxio.Calls);

        await LoginAsync(client, "demouser@microsoft.com");
        var response = await client.GetFromJsonAsync<SubscriptionPlansResponse>("/api/subscription-plans");
        CollectionAssert.AreEqual(new[] { "pro", "basic" }, response!.Plans.Select(x => x.Handle).ToArray());
        Assert.AreEqual(29900L, response.Plans[0].PriceInCents);
        Assert.AreEqual("CAD", response.Plans[0].Currency);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "needs-card" })).StatusCode);
        Assert.AreEqual(0, maxio.Customers.Count);
    }

    [TestMethod]
    public async Task EnrollsOncePerUserAndPlanAndNeverUsesAnIdentitySuppliedByTheCaller()
    {
        var maxio = new FakeMaxio();
        using var app = App(maxio);
        using var client = app.CreateClient();
        using var other = app.CreateClient();
        await LoginAsync(client, "demouser@microsoft.com");
        await LoginAsync(other, "admin@microsoft.com");
        Assert.AreEqual(0, (await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!.Subscriptions.Count);

        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => client.PostAsJsonAsync("/api/subscriptions",
            new { planHandle = "pro", email = "admin@microsoft.com", customerId = 999 })));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        var enrollment = (await results[0].Content.ReadFromJsonAsync<BillingSubscription>())!;
        Assert.AreEqual(enrollment, await results[1].Content.ReadFromJsonAsync<BillingSubscription>());
        Assert.AreEqual(29900L, enrollment.PriceInCents);
        Assert.AreEqual("active", enrollment.State);
        Assert.IsNotNull(enrollment.NextBillingDate);
        Assert.AreEqual(1, maxio.Customers.Count);
        Assert.AreEqual("demouser@microsoft.com", maxio.Customers.Values.Single().Email);
        Assert.AreEqual(1, maxio.Subscriptions.Count);

        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "basic" })).StatusCode);
        Assert.AreEqual(1, maxio.Customers.Count);
        Assert.AreEqual(2, (await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!.Subscriptions.Count);
        Assert.AreEqual(0, (await other.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions?customerId=1"))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesAProviderDuplicateAndDoesNotExposeProviderErrors()
    {
        var maxio = new FakeMaxio { ReportFirstEnrollmentAsDuplicate = true };
        using var app = App(maxio);
        using var client = app.CreateClient();
        await LoginAsync(client, "demouser@microsoft.com");
        var replay = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "pro" });
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(1, maxio.Subscriptions.Count);

        maxio.RateLimited = true;
        var failed = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual("application/problem+json", failed.Content.Headers.ContentType!.MediaType);
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("private message"));
    }

    private static WebApplicationFactory<Program> App(FakeMaxio maxio) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "fake-api-key";
                options.Subdomain = "ignored";
                options.BaseUrl = "https://maxio.invalid/prefix";
                options.ProductFamilyHandle = "test-family";
            });
            services.AddHttpClient<MaxioBillingService>().ConfigurePrimaryHttpMessageHandler(() => maxio);
        }));

    private static async Task LoginAsync(HttpClient client, string email)
    {
        var response = await client.PostAsJsonAsync("/api/authenticate", new { username = email, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        internal readonly ConcurrentDictionary<string, (int Id, string Email)> Customers = new();
        internal readonly ConcurrentDictionary<string, (int CustomerId, object Body)> Subscriptions = new();
        private int _nextId;
        internal int Calls;
        internal bool RateLimited;
        internal bool ReportFirstEnrollmentAsDuplicate;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            var uri = request.RequestUri!;
            Assert.AreEqual("maxio.invalid", uri.Host);
            Assert.IsTrue(uri.AbsolutePath.StartsWith("/prefix/", StringComparison.Ordinal));
            Assert.AreEqual("Basic ZmFrZS1hcGkta2V5Ong=", request.Headers.Authorization!.ToString());
            var path = uri.AbsolutePath["/prefix/".Length..];
            if (RateLimited) return Json(HttpStatusCode.TooManyRequests, new { errors = new[] { "private message" } });
            if (path == "site.json") return Json(HttpStatusCode.OK, new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
            if (path == "product_families/handle:test-family/products.json")
            {
                Assert.AreEqual("?page=1&per_page=200&include_archived=false", uri.Query);
                return Json(HttpStatusCode.OK, new[] { Product("pro", 29900), Product("basic", 2900), Product("needs-card", 1000, true), Product("old", 900, archived: "2026-01-01T00:00:00Z") });
            }
            if (path == "customers/lookup.json")
            {
                var reference = LookupReference(uri);
                return Customers.TryGetValue(reference, out var customer) ? Customer(HttpStatusCode.OK, customer.Id, reference) : NotFound();
            }
            if (path == "subscriptions/lookup.json")
            {
                return Subscriptions.TryGetValue(LookupReference(uri), out var sub) ? Json(HttpStatusCode.OK, sub.Body) : NotFound();
            }
            if (path.StartsWith("customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                var customerId = int.Parse(path.Split('/')[1]);
                return Json(HttpStatusCode.OK, Subscriptions.Values.Where(s => s.CustomerId == customerId).Select(s => s.Body));
            }

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (path == "customers.json")
            {
                var customer = body.RootElement.GetProperty("customer");
                var reference = customer.GetProperty("reference").GetString()!;
                var id = Interlocked.Increment(ref _nextId);
                return Customers.TryAdd(reference, (id, customer.GetProperty("email").GetString()!))
                    ? Customer(HttpStatusCode.Created, id, reference) : Duplicate();
            }
            Assert.AreEqual("subscriptions.json", path);
            var requestSub = body.RootElement.GetProperty("subscription");
            Assert.AreEqual("remittance", requestSub.GetProperty("payment_collection_method").GetString());
            var plan = requestSub.GetProperty("product_handle").GetString()!;
            var subReference = requestSub.GetProperty("reference").GetString()!;
            var ownerId = requestSub.GetProperty("customer_id").GetInt32();
            var amount = plan == "pro" ? 29900 : 2900;
            var result = new { subscription = new { id = Interlocked.Increment(ref _nextId), reference = subReference,
                customer = new { id = ownerId, reference = Customers.Single(entry => entry.Value.Id == ownerId).Key },
                product = new { handle = plan, name = plan }, product_price_in_cents = amount, currency = "CAD", state = "active",
                next_assessment_at = "2026-02-01T00:00:00Z" } };
            return Subscriptions.TryAdd(subReference, (ownerId, result)) && !ReportFirstEnrollmentAsDuplicate
                ? Json(HttpStatusCode.Created, result) : Duplicate();
        }

        private static string LookupReference(Uri uri) => uri.Query["?reference=".Length..];
        private static object Product(string handle, int cents, bool card = false, string? archived = null) => new
        {
            product = new { handle, name = handle, price_in_cents = cents, interval = 1, interval_unit = "month", require_credit_card = card, archived_at = archived }
        };
        private static HttpResponseMessage Customer(HttpStatusCode status, int id, string reference) => Json(status, new { customer = new { id, reference } });
        private static HttpResponseMessage Duplicate() => Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "private message" } });
        private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };
    }
}
