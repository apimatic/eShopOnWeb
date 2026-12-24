#nullable enable

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Data.Billing;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class MaxioBillingServiceTests
{
    private static readonly BillingUserContext TestUser =
        new("user-1", "demouser@microsoft.com", "demouser@microsoft.com");

    [Fact]
    public async Task GetPlans_FiltersCardRequiredAndArchivedProducts()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" +
                    ProductEnvelope("pro", "Pro", 29900) + "," +
                    ProductEnvelope("basic", "Basic", 2900) + "," +
                    ProductEnvelope("card", "Card", 1000, requireCard: true) + "," +
                    ProductEnvelope("archived", "Archived", 1000, archived: true) + "]");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);
        var result = await harness.Service.GetPlansAsync();

        Assert.False(result.Truncated);
        Assert.Equal(2, result.Plans.Count);
        Assert.Contains(result.Plans, plan => plan.Handle == "pro" && plan.PriceInCents == 29900);
        Assert.Contains(result.Plans, plan => plan.Handle == "basic" && plan.PriceInCents == 2900);
        Assert.All(handler.Requests, request => Assert.Equal("maxio.test", request.RequestUri!.Host));
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_AndRepeatReturnsExisting()
    {
        var customerCreates = 0;
        var subscriptionCreates = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductEnvelope("pro", "Pro", 29900) + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/customers/lookup.json"))
            {
                return Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/customers.json"))
            {
                customerCreates++;
                return Json(HttpStatusCode.Created, CustomerEnvelope(101, "eshop-user-user-1"));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/subscriptions/lookup.json"))
            {
                return Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/subscriptions.json"))
            {
                subscriptionCreates++;
                return Json(HttpStatusCode.Created, SubscriptionEnvelope(202, "eshop-sub-user-1-pro"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);
        var created = await harness.Service.SubscribeAsync(TestUser, "pro");

        Assert.Equal(SubscriptionEnrollmentStatus.Created, created.Status);
        Assert.Equal(202, created.SubscriptionId);
        Assert.Equal("pro", created.PlanHandle);
        Assert.Equal(29900, created.PriceInCents);
        Assert.Equal("active", created.State);
        Assert.NotNull(created.NextBillingDate);
        var subscriptionRequestIndex = handler.Requests.FindIndex(request =>
            request.Method == HttpMethod.Post &&
            request.RequestUri!.AbsolutePath.Contains("/subscriptions.json"));
        Assert.Contains(
            "\"payment_collection_method\":\"invoice\"",
            handler.Bodies[subscriptionRequestIndex]);

        var existing = await harness.Service.SubscribeAsync(TestUser, "pro");

        Assert.Equal(SubscriptionEnrollmentStatus.Existing, existing.Status);
        Assert.Equal(202, existing.SubscriptionId);
        Assert.Equal(1, customerCreates);
        Assert.Equal(1, subscriptionCreates);
    }

    [Fact]
    public async Task Subscribe_WhenInvoiceCollectionIsRejected_RetriesWithRemittance()
    {
        var subscriptionCreates = 0;
        var handler = new StubHandler((request, body) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductEnvelope("pro", "Pro", 29900) + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/customers/lookup.json"))
            {
                return Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/customers.json"))
            {
                return Json(HttpStatusCode.Created, CustomerEnvelope(101, "eshop-user-user-1"));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/subscriptions/lookup.json"))
            {
                return Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/subscriptions.json"))
            {
                subscriptionCreates++;
                if (body?.Contains("\"payment_collection_method\":\"invoice\"") == true)
                {
                    return Json(
                        HttpStatusCode.UnprocessableEntity,
                        "{\"errors\":[\"Payment collection method is not valid for this site\"]}");
                }

                Assert.Contains("\"payment_collection_method\":\"remittance\"", body);
                return Json(HttpStatusCode.Created, SubscriptionEnvelope(202, "eshop-sub-user-1-pro"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);
        var result = await harness.Service.SubscribeAsync(TestUser, "pro");

        Assert.Equal(SubscriptionEnrollmentStatus.Created, result.Status);
        Assert.Equal(202, result.SubscriptionId);
        Assert.Equal(2, subscriptionCreates);
    }

    [Fact]
    public async Task Subscribe_WhenCustomerConnectionFails_ReconcilesByReference()
    {
        var customerLookups = 0;
        var customerCreates = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductEnvelope("pro", "Pro", 29900) + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/customers/lookup.json"))
            {
                customerLookups++;
                return customerLookups == 1
                    ? Json(HttpStatusCode.NotFound, string.Empty)
                    : Json(HttpStatusCode.OK, CustomerEnvelope(101, "eshop-user-user-1"));
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/customers.json"))
            {
                customerCreates++;
                throw new HttpRequestException("Simulated dropped connection.");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/subscriptions/lookup.json"))
            {
                return Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/subscriptions.json"))
            {
                return Json(HttpStatusCode.Created, SubscriptionEnvelope(202, "eshop-sub-user-1-pro"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);
        var result = await harness.Service.SubscribeAsync(TestUser, "pro");

        Assert.Equal(SubscriptionEnrollmentStatus.Created, result.Status);
        Assert.Equal(1, customerCreates);
        var link = await harness.Db.MaxioCustomerLinks.SingleAsync();
        Assert.Equal(101, link.MaxioCustomerId);
        Assert.Equal(BillingClaimStatus.Ready, link.Status);
    }

    [Fact]
    public async Task Subscribe_WhenSubscriptionConnectionFails_ReconcilesAndListReturnsIt()
    {
        var subscriptionLookups = 0;
        var subscriptionCreates = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductEnvelope("pro", "Pro", 29900) + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/subscriptions/lookup.json"))
            {
                subscriptionLookups++;
                return subscriptionLookups == 1
                    ? Json(HttpStatusCode.NotFound, string.Empty)
                    : Json(HttpStatusCode.OK, SubscriptionEnvelope(202, "eshop-sub-user-1-pro"));
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/subscriptions.json"))
            {
                subscriptionCreates++;
                throw new HttpRequestException("Simulated dropped connection.");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/customers/101/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, "[" +
                    SubscriptionEnvelope(202, "eshop-sub-user-1-pro") + "]");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);
        SeedCustomer(harness, TestUser.UserId, 101, BillingClaimStatus.Ready);

        var result = await harness.Service.SubscribeAsync(TestUser, "pro");

        Assert.Equal(SubscriptionEnrollmentStatus.Existing, result.Status);
        Assert.Equal(202, result.SubscriptionId);
        Assert.Equal(1, subscriptionCreates);

        var list = await harness.Service.GetMySubscriptionsAsync(TestUser);
        Assert.Single(list.Subscriptions);
        Assert.Equal(202, list.Subscriptions[0].SubscriptionId);
        Assert.Equal(0, list.PendingCount);
    }

    [Fact]
    public async Task Subscribe_WhenPostWriteLookupMisses_LeavesUnknownAndLaterGetSettles()
    {
        var settle = false;
        var subscriptionLookups = 0;
        var subscriptionCreates = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductEnvelope("pro", "Pro", 29900) + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/subscriptions/lookup.json"))
            {
                subscriptionLookups++;
                return settle
                    ? Json(HttpStatusCode.OK, SubscriptionEnvelope(202, "eshop-sub-user-1-pro"))
                    : Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/subscriptions.json"))
            {
                subscriptionCreates++;
                throw new HttpRequestException("Simulated dropped connection.");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/customers/101/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK, "[" +
                    SubscriptionEnvelope(202, "eshop-sub-user-1-pro") + "]");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);
        SeedCustomer(harness, TestUser.UserId, 101, BillingClaimStatus.Ready);

        var pending = await harness.Service.SubscribeAsync(TestUser, "pro");

        Assert.Equal(SubscriptionEnrollmentStatus.Pending, pending.Status);
        Assert.Equal(1, subscriptionCreates);
        var link = await harness.Db.MaxioSubscriptionLinks.SingleAsync();
        Assert.Equal(BillingClaimStatus.Unknown, link.Status);

        settle = true;
        var list = await harness.Service.GetMySubscriptionsAsync(TestUser);

        Assert.Single(list.Subscriptions);
        Assert.Equal(202, list.Subscriptions[0].SubscriptionId);
        Assert.Equal(0, list.PendingCount);
        Assert.Equal(BillingClaimStatus.Ready, link.Status);
    }

    [Fact]
    public async Task Subscribe_WithPendingCustomerClaim_DoesNotCreateAnotherCustomer()
    {
        var customerCreates = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductEnvelope("pro", "Pro", 29900) + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/customers/lookup.json"))
            {
                return Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/customers.json"))
            {
                customerCreates++;
                return Json(HttpStatusCode.Created, CustomerEnvelope(101, "eshop-user-user-1"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);
        SeedCustomer(harness, TestUser.UserId, null, BillingClaimStatus.Pending);

        var result = await harness.Service.SubscribeAsync(TestUser, "pro");

        Assert.Equal(SubscriptionEnrollmentStatus.InFlight, result.Status);
        Assert.Equal(0, customerCreates);
    }

    [Fact]
    public async Task Subscribe_ConcurrentCalls_CreateOnlyOneCustomer()
    {
        var customerCreates = 0;
        var subscriptionCreates = 0;
        using var barrier = new Barrier(2);
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductEnvelope("pro", "Pro", 29900) + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/customers/lookup.json"))
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                return Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/customers.json"))
            {
                Interlocked.Increment(ref customerCreates);
                return Json(HttpStatusCode.Created, CustomerEnvelope(101, "eshop-user-user-1"));
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/subscriptions/lookup.json"))
            {
                return Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/subscriptions.json"))
            {
                Interlocked.Increment(ref subscriptionCreates);
                return Json(HttpStatusCode.Created, SubscriptionEnvelope(202, "eshop-sub-user-1-pro"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);
        using var scopeA = harness.CreateScope();
        using var scopeB = harness.CreateScope();
        var serviceA = scopeA.ServiceProvider.GetRequiredService<ISubscriptionBillingService>();
        var serviceB = scopeB.ServiceProvider.GetRequiredService<ISubscriptionBillingService>();

        var results = await Task.WhenAll(
            serviceA.SubscribeAsync(TestUser, "pro"),
            serviceB.SubscribeAsync(TestUser, "pro"));

        Assert.Equal(1, customerCreates);
        Assert.Equal(1, subscriptionCreates);
        Assert.Equal(1, System.Linq.Enumerable.Count(results, result => result.Status == SubscriptionEnrollmentStatus.Created));
        Assert.Equal(1, System.Linq.Enumerable.Count(results, result => result.Status == SubscriptionEnrollmentStatus.InFlight));
    }

    [Fact]
    public async Task Subscribe_ConcurrentCalls_CreateOnlyOneSubscription()
    {
        var subscriptionCreates = 0;
        using var barrier = new Barrier(2);
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductEnvelope("pro", "Pro", 29900) + "]");
            }

            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/subscriptions/lookup.json"))
            {
                barrier.SignalAndWait(TimeSpan.FromSeconds(10));
                return Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.Contains("/subscriptions.json"))
            {
                Interlocked.Increment(ref subscriptionCreates);
                return Json(HttpStatusCode.Created, SubscriptionEnvelope(202, "eshop-sub-user-1-pro"));
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);
        SeedCustomer(harness, TestUser.UserId, 101, BillingClaimStatus.Ready);
        using var scopeA = harness.CreateScope();
        using var scopeB = harness.CreateScope();
        var serviceA = scopeA.ServiceProvider.GetRequiredService<ISubscriptionBillingService>();
        var serviceB = scopeB.ServiceProvider.GetRequiredService<ISubscriptionBillingService>();

        var results = await Task.WhenAll(
            serviceA.SubscribeAsync(TestUser, "pro"),
            serviceB.SubscribeAsync(TestUser, "pro"));

        Assert.Equal(1, subscriptionCreates);
        Assert.Equal(1, System.Linq.Enumerable.Count(results, result => result.Status == SubscriptionEnrollmentStatus.Created));
        Assert.Equal(1, System.Linq.Enumerable.Count(results, result => result.Status == SubscriptionEnrollmentStatus.InFlight));
    }

    [Fact]
    public async Task Subscribe_WithUnknownPlan_DoesNotCallAWriteEndpoint()
    {
        var handler = new StubHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.Contains("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + ProductEnvelope("pro", "Pro", 29900) + "]");
            }

            throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        });

        using var harness = new Harness(handler);

        await Assert.ThrowsAsync<InvalidSubscriptionPlanException>(
            () => harness.Service.SubscribeAsync(TestUser, "missing"));

        Assert.Single(handler.Requests);
    }

    private static void SeedCustomer(
        Harness harness,
        string userId,
        int? customerId,
        string status)
    {
        var now = DateTimeOffset.UtcNow;
        harness.Db.MaxioCustomerLinks.Add(new MaxioCustomerLink
        {
            UserId = userId,
            Reference = $"eshop-user-{userId}",
            MaxioCustomerId = customerId,
            Status = status,
            ClaimedUtc = now,
            CreatedUtc = now,
            UpdatedUtc = now
        });
        harness.Db.SaveChanges();
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string CustomerEnvelope(int id, string reference) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["customer"] = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["reference"] = reference,
                ["email"] = TestUser.Email,
                ["first_name"] = "eShopOnWeb",
                ["last_name"] = TestUser.UserName
            }
        });

    private static string ProductEnvelope(
        string handle,
        string name,
        long price,
        bool requireCard = false,
        bool archived = false)
    {
        var product = new Dictionary<string, object?>
        {
            ["id"] = 1,
            ["name"] = name,
            ["handle"] = handle,
            ["description"] = $"{name} plan",
            ["price_in_cents"] = price,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCard
        };

        if (archived)
        {
            product["archived_at"] = DateTimeOffset.UtcNow;
        }

        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["product"] = product });
    }

    private static string SubscriptionEnvelope(int id, string reference)
    {
        var nextBilling = new DateTimeOffset(2026, 1, 24, 0, 0, 0, TimeSpan.Zero);
        var product = new Dictionary<string, object?>
        {
            ["id"] = 1,
            ["name"] = "Pro",
            ["handle"] = "pro",
            ["price_in_cents"] = 29900,
            ["interval"] = 1,
            ["interval_unit"] = "month"
        };
        var subscription = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["reference"] = reference,
            ["state"] = "active",
            ["product_price_in_cents"] = 29900,
            ["current_period_ends_at"] = nextBilling,
            ["next_assessment_at"] = nextBilling,
            ["product"] = product
        };
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["subscription"] = subscription });
    }

    private sealed class Harness : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IServiceScope _scope;
        private readonly List<IServiceScope> _scopes;

        public Harness(StubHandler handler)
        {
            _scopes = new List<IServiceScope>();
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:Subdomain"] = "test-site",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:BaseUrl"] = "http://maxio.test"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            var databaseName = $"billing-{Guid.NewGuid():N}";
            var databaseRoot = new InMemoryDatabaseRoot();
            services.AddDbContext<CatalogContext>(options =>
                options.UseInMemoryDatabase(databaseName, databaseRoot));
            services.AddMaxioBilling(configuration);
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => handler);

            _provider = services.BuildServiceProvider();
            _scope = _provider.CreateScope();
            Db = _scope.ServiceProvider.GetRequiredService<CatalogContext>();
            Db.Database.EnsureCreated();
            Service = _scope.ServiceProvider.GetRequiredService<ISubscriptionBillingService>();
        }

        public CatalogContext Db { get; }

        public ISubscriptionBillingService Service { get; }

        public IServiceScope CreateScope()
        {
            var scope = _provider.CreateScope();
            _scopes.Add(scope);
            return scope;
        }

        public void Dispose()
        {
            foreach (var scope in _scopes)
            {
                scope.Dispose();
            }

            _scope.Dispose();
            _provider.Dispose();
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;
        private readonly object _sync = new();

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        public List<string?> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_sync)
            {
                Requests.Add(request);
                Bodies.Add(body);
            }

            var response = _responder(request, body);
            response.RequestMessage = request;
            return response;
        }
    }
}
