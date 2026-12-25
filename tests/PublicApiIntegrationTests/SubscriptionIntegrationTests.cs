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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionIntegrationTests
{
    [DataTestMethod]
    [DataRow("GET", "/api/subscription-plans")]
    [DataRow("GET", "/api/my-subscriptions")]
    [DataRow("POST", "/api/subscriptions")]
    public async Task EndpointsRejectAnonymousRequests(string method, string path)
    {
        using var fixture = new Fixture();
        using var client = fixture.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(new { productHandle = "basic" });

        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, fixture.Remote.RequestCount);
    }

    [TestMethod]
    public async Task PlansComeFromConfiguredFamilyAndInvalidSelectionsCannotCreateCustomers()
    {
        using var fixture = new Fixture();
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var response = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(response.Headers.CacheControl?.NoStore);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("USD", body.RootElement.GetProperty("currency").GetString());
        Assert.AreEqual("remittance", body.RootElement.GetProperty("paymentCollectionMethod").GetString());
        StringAssert.Contains(body.RootElement.GetProperty("billingNotice").GetString()!, "No payment method");
        var plans = body.RootElement.GetProperty("plans");
        Assert.AreEqual(2, plans.GetArrayLength());
        Assert.AreEqual("basic", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual("Basic", plans[0].GetProperty("name").GetString());
        Assert.AreEqual(1200, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(1, plans[0].GetProperty("interval").GetInt32());
        Assert.AreEqual("month", plans[0].GetProperty("intervalUnit").GetString());
        Assert.AreEqual(350, plans[0].GetProperty("initialChargeInCents").GetInt32());
        Assert.AreEqual(125, plans[0].GetProperty("trialPriceInCents").GetInt32());
        Assert.AreEqual(7, plans[0].GetProperty("trialInterval").GetInt32());
        Assert.AreEqual("day", plans[0].GetProperty("trialIntervalUnit").GetString());
        Assert.IsFalse(plans[0].GetProperty("requireCreditCard").GetBoolean());
        Assert.IsTrue(plans[1].GetProperty("requireCreditCard").GetBoolean());
        Assert.IsTrue(fixture.Remote.Paths.Any(p => p.Contains("/product_families/handle:billing-family/products.json?page=1")));
        Assert.IsTrue(fixture.Remote.Paths.Any(p => p.Contains("/product_families/handle:billing-family/products.json?page=2")));

        foreach (var invalid in new[] { "outside-family", "archived", "card-required", "BASIC", "" })
        {
            using var rejected = await SubscribeAsync(client, invalid);
            Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode, invalid);
        }
        Assert.AreEqual(0, fixture.Remote.CustomerPosts);
        Assert.AreEqual(0, fixture.Remote.SubscriptionPosts);
    }

    [TestMethod]
    public async Task CreatesCustomerAndSubscriptionAndMapsActualRemoteFields()
    {
        using var fixture = new Fixture();
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var created = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
        Assert.IsTrue(created.Headers.CacheControl?.NoStore);
        Assert.AreEqual(1, fixture.Remote.CustomerPosts);
        Assert.AreEqual(1, fixture.Remote.SubscriptionPosts);
        var customer = fixture.Remote.CustomerBodies.Single().GetProperty("customer");
        Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
        StringAssert.StartsWith(customer.GetProperty("reference").GetString()!, "eshop-user-");
        var request = fixture.Remote.SubscriptionBodies.Single().GetProperty("subscription");
        Assert.AreEqual(101L, request.GetProperty("customer_id").GetInt64());
        Assert.AreEqual("basic", request.GetProperty("product_handle").GetString());
        Assert.AreEqual("remittance", request.GetProperty("payment_collection_method").GetString());
        StringAssert.StartsWith(request.GetProperty("reference").GetString()!, "eshop-sub-");
        using var createdBody = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        AssertSubscription(createdBody.RootElement, 201);

        using var mine = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, mine.StatusCode);
        Assert.IsTrue(mine.Headers.CacheControl?.NoStore);
        using var mineBody = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
        var subscriptions = mineBody.RootElement.GetProperty("subscriptions");
        Assert.AreEqual(1, subscriptions.GetArrayLength());
        AssertSubscription(subscriptions[0], 201);
    }

    [TestMethod]
    public async Task SubscriptionResponseUsesActualRemotePaymentCollectionMethod()
    {
        using var fixture = new Fixture();
        // Simulate a provider response that differs from the requested site default.
        fixture.Remote.ReturnedPaymentCollectionMethod = "automatic";
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var created = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
        Assert.AreEqual("remittance", fixture.Remote.SubscriptionBodies.Single().GetProperty("subscription").GetProperty("payment_collection_method").GetString());
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        AssertSubscription(body.RootElement, 201, "automatic");
        using var mine = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, mine.StatusCode);
        using var mineBody = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
        AssertSubscription(mineBody.RootElement.GetProperty("subscriptions")[0], 201, "automatic");
    }

    [TestMethod]
    public async Task InvoiceBillingRequiresExplicitAcknowledgmentBeforeAnyCreation()
    {
        using var fixture = new Fixture();
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var missing = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" });
        using var declined = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic", acknowledgeInvoiceBilling = false });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, declined.StatusCode);
        Assert.AreEqual(0, fixture.Remote.CustomerPosts);
        Assert.AreEqual(0, fixture.Remote.SubscriptionPosts);
        using var accepted = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode);
        Assert.AreEqual(1, fixture.Remote.SubscriptionPosts);
    }

    [TestMethod]
    public async Task LegacySiteUsesInvoiceCollectionForPlansAndCreation()
    {
        using var fixture = new Fixture();
        fixture.Remote.RelationshipInvoicingEnabled = false;
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var plans = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, plans.StatusCode);
        using var plansBody = JsonDocument.Parse(await plans.Content.ReadAsStringAsync());
        Assert.AreEqual("USD", plansBody.RootElement.GetProperty("currency").GetString());
        Assert.AreEqual("invoice", plansBody.RootElement.GetProperty("paymentCollectionMethod").GetString());
        using var response = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(fixture.Remote.Paths.Any(path => path == "/site.json"));
        var request = fixture.Remote.SubscriptionBodies.Single().GetProperty("subscription");
        Assert.AreEqual("invoice", request.GetProperty("payment_collection_method").GetString());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        AssertSubscription(body.RootElement, 201, "invoice");
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnavailableOrUnknownSiteBillingModeNeverCreatesAWrite(bool siteUnavailable)
    {
        using var fixture = new Fixture();
        fixture.Remote.SiteUnavailable = siteUnavailable;
        fixture.Remote.RelationshipInvoicingEnabled = null;
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var response = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(0, fixture.Remote.CustomerPosts);
        Assert.AreEqual(0, fixture.Remote.SubscriptionPosts);

        // The failed read did not claim a write operation; a later valid site response can proceed.
        fixture.Remote.SiteUnavailable = false;
        fixture.Remote.RelationshipInvoicingEnabled = true;
        using var retry = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(1, fixture.Remote.CustomerPosts);
        Assert.AreEqual(1, fixture.Remote.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ProductHandleRenameWithSameRemoteIdReusesCompletedSubscription()
    {
        using var fixture = new Fixture();
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var created = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);

        fixture.Remote.PlanHandle = "basic-renamed";
        using var retry = await SubscribeAsync(client, "basic-renamed");
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        using var body = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        Assert.AreEqual(201L, body.RootElement.GetProperty("id").GetInt64());
        Assert.AreEqual("basic-renamed", body.RootElement.GetProperty("plan").GetProperty("handle").GetString());
        Assert.AreEqual(1, fixture.Remote.CustomerPosts);
        Assert.AreEqual(1, fixture.Remote.SubscriptionPosts);
        Assert.AreEqual("basic", fixture.Remote.SubscriptionBodies.Single().GetProperty("subscription").GetProperty("product_handle").GetString());
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task UnknownSubscriptionOutcomeIsNotReplayedAfterRenameOrArchival(bool archived)
    {
        using var fixture = new Fixture();
        fixture.Remote.FailOperation = "subscription";
        fixture.Remote.DropResponse = true;
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var first = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        Assert.AreEqual(1, fixture.Remote.CommittedSubscriptions);

        fixture.Remote.PlanArchived = archived;
        if (!archived) fixture.Remote.PlanHandle = "basic-renamed";
        using var retry = await SubscribeAsync(client, fixture.Remote.PlanHandle);
        Assert.AreEqual(HttpStatusCode.Accepted, retry.StatusCode);
        Assert.AreEqual(1, fixture.Remote.CustomerPosts);
        Assert.AreEqual(1, fixture.Remote.SubscriptionPosts);
        Assert.AreEqual(1, fixture.Remote.CommittedSubscriptions);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ExistingSubscriptionCanBeRetrievedAfterPlanBecomesUnavailableButNewEnrollmentCannot(bool archived)
    {
        using var fixture = new Fixture();
        using var original = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var other = fixture.CreateClient(ApiTokenHelper.GetAdminUserToken());
        using var created = await SubscribeAsync(original, "basic");
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);

        fixture.Remote.PlanArchived = archived;
        fixture.Remote.PlanRequiresCard = !archived;
        using var retry = await SubscribeAsync(original, "basic");
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        using var body = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        Assert.AreEqual(201L, body.RootElement.GetProperty("id").GetInt64());
        using var newEnrollment = await SubscribeAsync(other, "basic");
        Assert.AreEqual(HttpStatusCode.BadRequest, newEnrollment.StatusCode);
        Assert.AreEqual(1, fixture.Remote.CustomerPosts);
        Assert.AreEqual(1, fixture.Remote.SubscriptionPosts);
        if (archived)
            Assert.IsTrue(fixture.Remote.Paths.Any(path => path.Contains("include_archived=true")));
    }

    [TestMethod]
    public async Task SequentialDoubleClickReusesCompletedSubscription()
    {
        using var fixture = new Fixture();
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var first = await SubscribeAsync(client, "basic");
        using var second = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(1, fixture.Remote.CustomerPosts);
        Assert.AreEqual(1, fixture.Remote.SubscriptionPosts);
        using var body = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        AssertSubscription(body.RootElement, 201);
        Assert.IsTrue(fixture.Remote.Paths.Any(p => p.EndsWith("/subscriptions/201.json")));
    }

    [DataTestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task ParallelDoubleClickWhileRemotePostIsInFlightDoesNotReplay(string blockedOperation)
    {
        using var fixture = new Fixture();
        fixture.Remote.BlockOperation = blockedOperation;
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        var firstTask = SubscribeAsync(client, "basic");
        try
        {
            await fixture.Remote.PostEntered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var second = await SubscribeAsync(client, "basic").WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
            using var pending = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            Assert.AreEqual("in_progress_or_requires_reconciliation", pending.RootElement.GetProperty("status").GetString());
            Assert.AreEqual(1, fixture.Remote.CustomerPosts);
            Assert.AreEqual(blockedOperation == "customer" ? 0 : 1, fixture.Remote.SubscriptionPosts);
        }
        finally
        {
            fixture.Remote.ReleasePost.TrySetResult(true);
        }
        using var first = await firstTask.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        using var after = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.OK, after.StatusCode);
        Assert.AreEqual(1, fixture.Remote.CustomerPosts);
        Assert.AreEqual(1, fixture.Remote.SubscriptionPosts);
    }

    [TestMethod]
    public async Task CallersHaveSeparateCustomersOperationsAndSubscriptionLists()
    {
        using var fixture = new Fixture();
        using var alice = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var bob = fixture.CreateClient(ApiTokenHelper.GetAdminUserToken());
        using var a = await SubscribeAsync(alice, "basic");
        Assert.AreEqual(HttpStatusCode.OK, a.StatusCode);
        using var bobBefore = await bob.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, bobBefore.StatusCode);
        using var empty = JsonDocument.Parse(await bobBefore.Content.ReadAsStringAsync());
        Assert.AreEqual(0, empty.RootElement.GetProperty("subscriptions").GetArrayLength());
        using var b = await SubscribeAsync(bob, "basic");
        Assert.AreEqual(HttpStatusCode.OK, b.StatusCode);
        Assert.AreEqual(2, fixture.Remote.CustomerPosts);
        Assert.AreEqual(2, fixture.Remote.SubscriptionPosts);
        var customerIds = fixture.Remote.SubscriptionBodies.Select(x => x.GetProperty("subscription").GetProperty("customer_id").GetInt64()).ToArray();
        Assert.AreEqual(2, customerIds.Distinct().Count());
        using var aliceList = await alice.GetAsync("/api/my-subscriptions");
        using var bobList = await bob.GetAsync("/api/my-subscriptions");
        using var aliceBody = JsonDocument.Parse(await aliceList.Content.ReadAsStringAsync());
        using var bobBody = JsonDocument.Parse(await bobList.Content.ReadAsStringAsync());
        var aliceSubscriptions = aliceBody.RootElement.GetProperty("subscriptions");
        var bobSubscriptions = bobBody.RootElement.GetProperty("subscriptions");
        Assert.AreEqual(1, aliceSubscriptions.GetArrayLength());
        Assert.AreEqual(1, bobSubscriptions.GetArrayLength());
        Assert.AreNotEqual(aliceSubscriptions[0].GetProperty("id").GetInt64(), bobSubscriptions[0].GetProperty("id").GetInt64());
    }

    [DataTestMethod]
    [DataRow("customer", false)]
    [DataRow("customer", true)]
    [DataRow("subscription", false)]
    [DataRow("subscription", true)]
    public async Task FailedOrDroppedPostRemainsFailClosed(string operation, bool dropResponse)
    {
        using var fixture = new Fixture();
        fixture.Remote.FailOperation = operation;
        fixture.Remote.DropResponse = dropResponse;
        using var client = fixture.CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var first = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);
        using var second = await SubscribeAsync(client, "basic");
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        using var body = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.AreEqual("in_progress_or_requires_reconciliation", body.RootElement.GetProperty("status").GetString());
        Assert.AreEqual(1, fixture.Remote.CustomerPosts);
        Assert.AreEqual(operation == "customer" ? 0 : 1, fixture.Remote.SubscriptionPosts);
        Assert.AreEqual(dropResponse && operation == "subscription" ? 1 : 0, fixture.Remote.CommittedSubscriptions);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string handle) =>
        client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle, acknowledgeInvoiceBilling = true });

    private static void AssertSubscription(JsonElement subscription, long id, string paymentCollectionMethod = "remittance")
    {
        Assert.AreEqual(id, subscription.GetProperty("id").GetInt64());
        Assert.AreEqual("basic", subscription.GetProperty("plan").GetProperty("handle").GetString());
        Assert.AreEqual("Basic (actual)", subscription.GetProperty("plan").GetProperty("name").GetString());
        // Deliberately differs from the catalog price to detect accidental catalog mapping.
        Assert.AreEqual(975, subscription.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(225, subscription.GetProperty("balanceInCents").GetInt32());
        Assert.AreEqual("EUR", subscription.GetProperty("currency").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(paymentCollectionMethod, subscription.GetProperty("paymentCollectionMethod").GetString());
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-03T04:05:06Z"), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T04:05:06Z"), subscription.GetProperty("nextAssessmentAt").GetDateTimeOffset());
    }

    private sealed class Fixture : IDisposable
    {
        private readonly WebApplicationFactory<Program> _factory;
        public RemoteHandler Remote { get; } = new();

        public Fixture()
        {
            var settings = new MaxioOptions { ApiKey = "fake-test-key", BaseUrl = "https://billing.invalid", ProductFamilyHandle = "billing-family" };
            var dbOptions = new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.ConfigureTestServices(services =>
                {
                    services.Configure<MaxioOptions>(options =>
                    {
                        options.ApiKey = settings.ApiKey;
                        options.BaseUrl = settings.BaseUrl;
                        options.ProductFamilyHandle = settings.ProductFamilyHandle;
                    });
                    services.RemoveAll<MaxioClient>();
                    services.AddSingleton(new MaxioClient(new HttpClient(Remote), Options.Create(settings)));
                    services.RemoveAll<ISubscriptionIdempotencyStore>();
                    services.AddSingleton<ISubscriptionIdempotencyStore>(new SubscriptionIdempotencyStore(dbOptions));
                });
            });
        }

        public HttpClient CreateClient(string? token = null)
        {
            var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        public void Dispose()
        {
            Remote.ReleasePost.TrySetResult(true);
            _factory.Dispose();
            Remote.Dispose();
        }
    }

    private sealed class RemoteHandler : HttpMessageHandler
    {
        private int _requestCount, _customerPosts, _subscriptionPosts;
        private long _customerId = 100, _subscriptionId = 200;
        private readonly ConcurrentDictionary<long, long> _subscriptions = new();
        public int RequestCount => _requestCount;
        public int CustomerPosts => _customerPosts;
        public int SubscriptionPosts => _subscriptionPosts;
        public int CommittedSubscriptions => _subscriptions.Count;
        public ConcurrentBag<string> Paths { get; } = new();
        public ConcurrentBag<JsonElement> CustomerBodies { get; } = new();
        public ConcurrentBag<JsonElement> SubscriptionBodies { get; } = new();
        public string? BlockOperation { get; set; }
        public string? FailOperation { get; set; }
        public bool DropResponse { get; set; }
        public bool? RelationshipInvoicingEnabled { get; set; } = true;
        public bool SiteUnavailable { get; set; }
        public string PlanHandle { get; set; } = "basic";
        public bool PlanArchived { get; set; }
        public bool PlanRequiresCard { get; set; }
        public string? ReturnedPaymentCollectionMethod { get; set; }
        public TaskCompletionSource<bool> PostEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleasePost { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            var path = request.RequestUri!.PathAndQuery;
            Paths.Add(path);
            if (request.Method == HttpMethod.Get && path == "/site.json")
                return SiteUnavailable
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    : Json(JsonSerializer.Serialize(new { site = new { relationship_invoicing_enabled = RelationshipInvoicingEnabled, currency = "USD" } }));
            if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/handle:billing-family/products.json"))
            {
                if (!path.Contains("page=1&")) return Json("[]");
                var includeArchived = path.Contains("include_archived=true");
                var products = new List<object>();
                if (!PlanArchived || includeArchived)
                    products.Add(new { product = new { id = 1, handle = PlanHandle, name = "Basic", price_in_cents = 1200,
                        interval = 1, interval_unit = "month", initial_charge_in_cents = 350,
                        trial_price_in_cents = 125, trial_interval = 7, trial_interval_unit = "day",
                        require_credit_card = PlanRequiresCard, archived_at = PlanArchived ? "2020-01-01T00:00:00Z" : null } });
                products.Add(new { product = new { id = 4, handle = "card-required", name = "Card plan", require_credit_card = true } });
                if (includeArchived)
                    products.Add(new { product = new { id = 2, handle = "archived", name = "Old", archived_at = "2020-01-01T00:00:00Z" } });
                products.Add(new { product = new { id = 3, name = "No handle" } });
                return Json(JsonSerializer.Serialize(products));
            }
            if (request.Method == HttpMethod.Post && (path == "/customers.json" || path == "/subscriptions.json"))
            {
                var operation = path == "/customers.json" ? "customer" : "subscription";
                using var parsed = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var copy = parsed.RootElement.Clone();
                if (operation == "customer")
                {
                    Interlocked.Increment(ref _customerPosts);
                    CustomerBodies.Add(copy);
                }
                else
                {
                    Interlocked.Increment(ref _subscriptionPosts);
                    SubscriptionBodies.Add(copy);
                }
                if (BlockOperation == operation)
                {
                    PostEntered.TrySetResult(true);
                    await ReleasePost.Task.WaitAsync(cancellationToken);
                }
                if (FailOperation == operation && !DropResponse)
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("simulated upstream error") };

                // A transport failure can occur after the provider has committed the write.
                if (operation == "customer")
                {
                    var customerId = Interlocked.Increment(ref _customerId);
                    if (FailOperation == operation) throw new HttpRequestException("Simulated lost response with sensitive details");
                    return Json(JsonSerializer.Serialize(new { customer = new { id = customerId } }));
                }
                var subscriptionCustomerId = copy.GetProperty("subscription").GetProperty("customer_id").GetInt64();
                var id = Interlocked.Increment(ref _subscriptionId);
                _subscriptions[id] = subscriptionCustomerId;
                if (FailOperation == operation) throw new HttpRequestException("Simulated lost response with sensitive details");
                return Json(JsonSerializer.Serialize(new { subscription = Subscription(id) }));
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = long.Parse(path.Split('/')[2]);
                return Json(JsonSerializer.Serialize(_subscriptions.Where(x => x.Value == customerId).Select(x => new { subscription = Subscription(x.Key) }).ToArray()));
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/subscriptions/") && path.EndsWith(".json"))
            {
                var id = long.Parse(path.Split('/')[2].Replace(".json", ""));
                if (_subscriptions.ContainsKey(id)) return Json(JsonSerializer.Serialize(new { subscription = Subscription(id) }));
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private object Subscription(long id) => new
        {
            id,
            product = new { id = 1, handle = PlanHandle, name = "Basic (actual)" },
            product_price_in_cents = 975,
            balance_in_cents = 225,
            currency = "EUR",
            state = "active",
            payment_collection_method = ReturnedPaymentCollectionMethod ?? (RelationshipInvoicingEnabled == true ? "remittance" : "invoice"),
            current_period_ends_at = "2030-02-03T04:05:06Z",
            next_assessment_at = "2030-02-01T04:05:06Z"
        };

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }
}
