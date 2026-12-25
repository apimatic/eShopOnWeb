using System;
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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task RequiresJwtAndDoesNotWriteForInvalidOrForeignPlans()
    {
        using var upstream = new FakeMaxio();
        using var api = CreateFactory(upstream);
        using var client = CreateClient(api);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("test-plan"))).StatusCode);
        Assert.AreEqual(0, upstream.Reads);

        await AuthenticateAsync(client, "demouser@microsoft.com");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest(" "))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("foreign-plan"))).StatusCode);
        Assert.AreEqual(0, upstream.CustomerWrites);
        Assert.AreEqual(0, upstream.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentSignupReconcilesBothProviderConflictsAndReadsOnlyTheCallersAccount()
    {
        using var upstream = new FakeMaxio(raceCustomerLookups: true);
        using var api = CreateFactory(upstream);
        using var client = CreateClient(api);
        using var otherClient = CreateClient(api);
        await AuthenticateAsync(client, "demouser@microsoft.com");
        await AuthenticateAsync(otherClient, "admin@microsoft.com");

        var plans = await client.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        var plan = plans!.Plans.Single();
        Assert.AreEqual("test-plan", plan.Handle);
        Assert.AreEqual(1299L, plan.PriceInCents);
        Assert.AreEqual("USD", plan.Currency);
        Assert.AreEqual("month", plan.IntervalUnit);

        var results = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest(plan.Handle))));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, results.Select(r => r.StatusCode).ToArray());
        var first = await results[0].Content.ReadFromJsonAsync<SubscriptionDto>();
        var second = await results[1].Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual(first, second);
        Assert.AreEqual(1099L, first!.PriceInCents); // A subscription's price can differ from today's catalog price.
        Assert.AreEqual("active", first.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-04-01T00:00:00Z"), first.NextBillingAt);
        Assert.AreEqual("remittance", first.PaymentCollectionMethod);
        Assert.AreEqual(2, upstream.CustomerWrites);
        Assert.AreEqual(2, upstream.SubscriptionWrites);

        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(first, mine!.Subscriptions.Single());
        var theirs = await otherClient.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, theirs!.Subscriptions.Count);

        using var replay = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest(plan.Handle));
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(first, await replay.Content.ReadFromJsonAsync<SubscriptionDto>());
        Assert.AreEqual(2, upstream.SubscriptionWrites);
    }

    [TestMethod]
    public async Task LooksUpTheSubscriptionWhenItsCreateResponseIsLost()
    {
        using var upstream = new FakeMaxio(loseSubscriptionResponse: true);
        using var api = CreateFactory(upstream);
        using var client = CreateClient(api);
        await AuthenticateAsync(client, "demouser@microsoft.com");
        using var response = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("active", (await response.Content.ReadFromJsonAsync<SubscriptionDto>())!.State);
        Assert.AreEqual(1, upstream.SubscriptionWrites);
    }

    [TestMethod]
    public async Task PendingSignupReturnsAnAccountLinkWithoutClaimingABillingDate()
    {
        using var upstream = new FakeMaxio(stayPending: true);
        using var api = CreateFactory(upstream);
        using var client = CreateClient(api);
        await AuthenticateAsync(client, "demouser@microsoft.com");
        using var response = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual("/api/my-subscriptions", response.Headers.Location?.OriginalString);
        var subscription = await response.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual("pending", subscription!.State);
        Assert.IsNull(subscription.NextBillingAt);
        Assert.AreEqual(1, upstream.SubscriptionWrites);
    }

    [TestMethod]
    public async Task DoesNotExposeProviderErrorBodies()
    {
        using var upstream = new FakeMaxio(rateLimited: true);
        using var api = CreateFactory(upstream);
        using var client = CreateClient(api);
        await AuthenticateAsync(client, "demouser@microsoft.com");
        using var response = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("upstream private detail", StringComparison.Ordinal));
    }

    private static WebApplicationFactory<Program> CreateFactory(FakeMaxio upstream) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "not-the-upstream",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://billing.example.invalid/custom-base",
                ["UseOnlyInMemoryDatabase"] = "true"
            }));
            builder.ConfigureTestServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => upstream));
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> api) =>
        api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var credentials = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(credentials!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credentials.Token);
    }

    private sealed class FakeMaxio(bool raceCustomerLookups = false, bool loseSubscriptionResponse = false,
        bool rateLimited = false, bool stayPending = false) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, object> _customers = new();
        private readonly Dictionary<string, object> _subscriptions = new();
        private readonly TaskCompletionSource _bothLookups = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _customerLookups;
        public int Reads { get; private set; }
        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }

        private static readonly object Family = new { id = 42, handle = "test-family" };
        private static readonly object Plan = new { handle = "test-plan", name = "Test Plan", price_in_cents = 1299,
            interval = 1, interval_unit = "month", product_family = Family };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.example.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")), request.Headers.Authorization?.ToString());
            var path = request.RequestUri.PathAndQuery;
            const string prefix = "/custom-base";
            Assert.IsTrue(path.StartsWith(prefix + "/", StringComparison.Ordinal), path);
            path = path[prefix.Length..];
            var isGet = request.Method == HttpMethod.Get;
            if (isGet)
            {
                lock (_gate) { Reads++; }
                if (rateLimited) return Json(HttpStatusCode.TooManyRequests, new { errors = new[] { "upstream private detail" } });
            }

            if (isGet && path.StartsWith("/customers/lookup.json?reference=", StringComparison.Ordinal) && raceCustomerLookups)
            {
                var lookup = Interlocked.Increment(ref _customerLookups);
                if (lookup <= 2)
                {
                    if (lookup == 2) _bothLookups.SetResult();
                    await _bothLookups.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
                    return Missing();
                }
            }

            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_gate)
            {
                return isGet ? Read(path) : Write(path, body!);
            }
        }

        private HttpResponseMessage Read(string path)
        {
            if (path.StartsWith("/customers/lookup.json?reference=", StringComparison.Ordinal))
                return _customers.TryGetValue(path.Split('=')[1], out var customer) ? Json(HttpStatusCode.OK, customer) : Missing();
            if (path.StartsWith("/subscriptions/lookup.json?reference=", StringComparison.Ordinal))
                return _subscriptions.TryGetValue(path.Split('=')[1], out var subscription) ? Json(HttpStatusCode.OK, subscription) : Missing();
            return path switch
            {
                "/product_families/handle:test-family.json" => Json(HttpStatusCode.OK, new { product_family = Family }),
                "/product_families/42/products.json?page=1&per_page=200&include_archived=false" =>
                    Json(HttpStatusCode.OK, new[] { new { product = Plan }, new { product = (object)new { handle = "archived", archived_at = "2020-01-01T00:00:00Z" } } }),
                "/site.json" => Json(HttpStatusCode.OK, new { site = new { currency = "USD" } }),
                "/products/handle/test-plan.json" => Json(HttpStatusCode.OK, new { product = Plan }),
                "/products/handle/foreign-plan.json" => Json(HttpStatusCode.OK,
                    new { product = new { handle = "foreign-plan", product_family = new { handle = "other-family" } } }),
                "/customers/73/subscriptions.json" => Json(HttpStatusCode.OK, _subscriptions.Values),
                _ => throw new InvalidOperationException($"Unexpected GET {path}")
            };
        }

        private HttpResponseMessage Write(string path, string body)
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (path == "/customers.json")
            {
                CustomerWrites++;
                var customer = root.GetProperty("customer");
                var reference = customer.GetProperty("reference").GetString()!;
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                var response = new { customer = new { id = 73, reference } };
                return _customers.TryAdd(reference, response) ? Json(HttpStatusCode.Created, response) : Duplicate();
            }
            if (path == "/subscriptions.json")
            {
                SubscriptionWrites++;
                var subscription = root.GetProperty("subscription");
                var reference = subscription.GetProperty("reference").GetString()!;
                Assert.AreEqual(73, subscription.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("test-plan", subscription.GetProperty("product_handle").GetString());
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                var response = new { subscription = new { id = 97, reference, state = stayPending ? "pending" : "active", currency = "USD", product_price_in_cents = 1099,
                    next_assessment_at = stayPending ? null : "2030-04-01T00:00:00Z", payment_collection_method = "remittance", product = Plan, customer = new { id = 73 } } };
                if (!_subscriptions.TryAdd(reference, response)) return Duplicate();
                if (loseSubscriptionResponse) throw new HttpRequestException("Response unavailable");
                return Json(HttpStatusCode.Created, response);
            }
            throw new InvalidOperationException($"Unexpected write {path}");
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object value) => new(status) { Content = JsonContent.Create(value) };
        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
        private static HttpResponseMessage Duplicate() => Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference has already been taken" } });
    }
}
