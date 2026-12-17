using System.Net;
using System.Text;
using System.Text.Json;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public class SubscriptionBillingServiceTests
{
    [Fact]
    public async Task GetPlansAsync_ReturnsPlansAndMarksHighestPricedAsDefault()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(new ProductDef(2, "basic-plan", "Basic Plan", 2900));
        fake.Products.Add(new ProductDef(3, "test-plan", "Pro Plan", 29900));
        fake.Products.Add(new ProductDef(4, "archived-plan", "Archived Plan", 1000, DateTimeOffset.UtcNow));
        var service = CreateService(fake).Service;

        var catalog = await service.GetPlansAsync(CancellationToken.None);

        Assert.Equal(2, catalog.Plans.Count);
        Assert.Equal("test-plan", catalog.DefaultPlan!.Handle);
        Assert.True(catalog.Plans.Single(plan => plan.Handle == "test-plan").IsDefault);
        Assert.Equal(29900, catalog.Plans.Single(plan => plan.Handle == "test-plan").PriceInCents);
        Assert.False(catalog.Truncated);
        Assert.Equal(1, catalog.LastPage);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_AndIsIdempotent()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(new ProductDef(3, "test-plan", "Pro Plan", 29900));
        var (service, db) = CreateService(fake);
        var caller = CallerIdentity.Create("demouser@microsoft.com", "demouser@microsoft.com");

        var first = await service.SubscribeAsync(caller, "test-plan", CancellationToken.None);
        var second = await service.SubscribeAsync(caller, "test-plan", CancellationToken.None);

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal("active", first.Subscription.State);
        Assert.NotNull(first.Subscription.NextBillingDate);
        Assert.Equal(29900, first.Subscription.PriceInCents);
        Assert.Equal(1, fake.CreateCustomerCalls);
        Assert.Equal(1, fake.CreateSubscriptionCalls);
        Assert.Contains("\"product_handle\":\"test-plan\"", fake.LastSubscriptionBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", fake.LastSubscriptionBody);
        Assert.Contains("\"reference\":\"eshop-sub-", fake.LastSubscriptionBody);
        Assert.Equal(1, await db.CustomerClaims.CountAsync());
        Assert.Equal(1, await db.SubscriptionClaims.CountAsync());
        Assert.Equal(ClaimAcquisition.Existing, (await new SubscriptionClaimStore(db).TryClaimCustomerAsync(
            caller.UserId,
            SubscriptionBillingService.BuildCustomerReference(caller.UserId),
            CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task ClaimStore_RejectsSecondClaimWithSameKey()
    {
        var databaseName = Guid.NewGuid().ToString();
        var db1 = CreateContext(databaseName);
        var db2 = CreateContext(databaseName);
        var store1 = new SubscriptionClaimStore(db1);
        var store2 = new SubscriptionClaimStore(db2);

        var firstCustomer = await store1.TryClaimCustomerAsync("user", "cust-ref", CancellationToken.None);
        var secondCustomer = await store2.TryClaimCustomerAsync("user", "cust-ref", CancellationToken.None);

        Assert.Equal(ClaimAcquisition.Acquired, firstCustomer.Outcome);
        Assert.Equal(ClaimAcquisition.Existing, secondCustomer.Outcome);
        Assert.Equal("cust-ref", secondCustomer.Claim.Reference);

        var firstSubscription = await store1.TryClaimSubscriptionAsync("user", "test-plan", "sub-ref", CancellationToken.None);
        var secondSubscription = await store2.TryClaimSubscriptionAsync("user", "test-plan", "sub-ref", CancellationToken.None);

        Assert.Equal(ClaimAcquisition.Acquired, firstSubscription.Outcome);
        Assert.Equal(ClaimAcquisition.Existing, secondSubscription.Outcome);
        Assert.Equal("sub-ref", secondSubscription.Claim.Reference);
    }

    [Fact]
    public async Task SubscribeAsync_CustomerConnectionFailure_ReconcilesFoundCustomer()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(new ProductDef(3, "test-plan", "Pro Plan", 29900));
        fake.Override = (request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/customers.json")
            {
                fake.CustomerExists = true;
                throw new HttpRequestException("connection reset");
            }

            return null;
        };
        var (service, _) = CreateService(fake);
        var caller = CallerIdentity.Create("demouser@microsoft.com", "demouser@microsoft.com");

        var result = await service.SubscribeAsync(caller, "test-plan", CancellationToken.None);

        Assert.True(result.Created);
        Assert.Equal(100, result.Customer.Id);
        Assert.Equal(1, fake.CreateCustomerCalls);
        Assert.Equal(1, fake.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task SubscribeAsync_CustomerConnectionFailure_ReconciliationNotFound_MarksUnknownAndDoesNotCreateAgain()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(new ProductDef(3, "test-plan", "Pro Plan", 29900));
        fake.Override = (request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/customers.json")
            {
                throw new HttpRequestException("connection reset");
            }

            return null;
        };
        var (service, db) = CreateService(fake);
        var caller = CallerIdentity.Create("demouser@microsoft.com", "demouser@microsoft.com");

        var exception = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(caller, "test-plan", CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.UnknownOutcome, exception.Kind);
        var claim = await db.CustomerClaims.SingleAsync();
        Assert.Equal(BillingClaimStatus.Unknown, claim.Status);

        var secondException = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(caller, "test-plan", CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.UnknownOutcome, secondException.Kind);
        Assert.Equal(1, fake.CreateCustomerCalls);
    }

    [Fact]
    public async Task SubscribeAsync_ConnectionFailure_ReconcilesFoundSubscription()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(new ProductDef(3, "test-plan", "Pro Plan", 29900));
        fake.CustomerExists = true;
        fake.Override = (request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json")
            {
                fake.SubscriptionExists = true;
                throw new HttpRequestException("connection reset");
            }

            return null;
        };
        var (service, _) = CreateService(fake);
        var caller = CallerIdentity.Create("demouser@microsoft.com", "demouser@microsoft.com");

        var result = await service.SubscribeAsync(caller, "test-plan", CancellationToken.None);

        Assert.False(result.Created);
        Assert.Equal(500, result.Subscription.Id);
        Assert.True(fake.FindSubscriptionCalls > 0);
    }

    [Fact]
    public async Task SubscribeAsync_ConnectionFailure_ReconciliationNotFound_MarksUnknownAndDoesNotCreateAgain()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(new ProductDef(3, "test-plan", "Pro Plan", 29900));
        fake.CustomerExists = true;
        fake.Override = (request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json")
            {
                throw new HttpRequestException("connection reset");
            }

            return null;
        };
        var (service, db) = CreateService(fake);
        var caller = CallerIdentity.Create("demouser@microsoft.com", "demouser@microsoft.com");

        var exception = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(caller, "test-plan", CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.UnknownOutcome, exception.Kind);
        var claim = await db.SubscriptionClaims.SingleAsync();
        Assert.Equal(BillingClaimStatus.Unknown, claim.Status);

        var secondException = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(caller, "test-plan", CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.UnknownOutcome, secondException.Kind);
        Assert.Equal(1, fake.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task SubscribeAsync_ProviderRejects422_ReleasesClaim()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(new ProductDef(3, "test-plan", "Pro Plan", 29900));
        fake.CustomerExists = true;
        fake.Override = (request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json")
            {
                return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file"]}""");
            }

            return null;
        };
        var (service, db) = CreateService(fake);
        var caller = CallerIdentity.Create("demouser@microsoft.com", "demouser@microsoft.com");

        var exception = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(caller, "test-plan", CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.ProviderRejected, exception.Kind);
        Assert.Contains("No payment method", exception.Message);
        Assert.Null(await db.SubscriptionClaims.SingleOrDefaultAsync());
    }

    [Fact]
    public async Task SubscribeAsync_Provider503_PostIsNotRetried()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(new ProductDef(3, "test-plan", "Pro Plan", 29900));
        fake.CustomerExists = true;
        fake.Override = (request, _) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json")
            {
                return Json(HttpStatusCode.ServiceUnavailable, "{}");
            }

            return null;
        };
        var (service, _) = CreateService(fake);
        var caller = CallerIdentity.Create("demouser@microsoft.com", "demouser@microsoft.com");

        await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(caller, "test-plan", CancellationToken.None));

        Assert.Equal(1, fake.CreateSubscriptionCalls);
    }

    [Fact]
    public async Task GetPlansAsync_RetriesReadOn503()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(new ProductDef(3, "test-plan", "Pro Plan", 29900));
        var attempts = 0;
        fake.Override = (request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/product_families.json")
            {
                attempts++;
                if (attempts == 1)
                {
                    return Json(HttpStatusCode.ServiceUnavailable, "{}");
                }
            }

            return null;
        };
        var (service, _) = CreateService(fake);

        var catalog = await service.GetPlansAsync(CancellationToken.None);

        Assert.Equal(2, attempts);
        Assert.Single(catalog.Plans);
    }

    [Fact]
    public async Task GetPlansAsync_MalformedSuccessBody_MapsToUnknownOutcome()
    {
        var fake = new FakeMaxio();
        fake.Override = (request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/product_families.json")
            {
                return Json(HttpStatusCode.OK, "not-json");
            }

            return null;
        };
        var (service, _) = CreateService(fake);

        var exception = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.GetPlansAsync(CancellationToken.None));

        Assert.Equal(SubscriptionFailureKind.UnknownOutcome, exception.Kind);
    }

    [Fact]
    public async Task GetPlansAsync_TruncatesAtPageCap()
    {
        var fake = new FakeMaxio();
        for (var i = 0; i < 2000; i++)
        {
            fake.Products.Add(new ProductDef(i + 1, $"plan-{i}", $"Plan {i}", 1000 + i));
        }

        var (service, _) = CreateService(fake);

        var catalog = await service.GetPlansAsync(CancellationToken.None);

        Assert.True(catalog.Truncated);
        Assert.Equal(10, catalog.LastPage);
        Assert.Equal(2000, catalog.Plans.Count);
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_ReturnsEmptyOrSubscriptions()
    {
        var fake = new FakeMaxio();
        var (service, _) = CreateService(fake);
        var caller = CallerIdentity.Create("demouser@microsoft.com", "demouser@microsoft.com");

        var empty = await service.GetMySubscriptionsAsync(caller, CancellationToken.None);
        Assert.Null(empty.Customer);
        Assert.Empty(empty.Subscriptions);

        fake.CustomerExists = true;
        fake.SubscriptionExists = true;
        fake.SubscriptionReference = "sub-ref";

        var result = await service.GetMySubscriptionsAsync(caller, CancellationToken.None);

        Assert.NotNull(result.Customer);
        Assert.Single(result.Subscriptions);
        Assert.Equal("test-plan", result.Subscriptions[0].PlanHandle);
        Assert.Equal("sub-ref", result.Subscriptions[0].Reference);
    }

    private static (SubscriptionBillingService Service, CatalogContext Db) CreateService(FakeMaxio fake, string? databaseName = null)
    {
        var db = CreateContext(databaseName ?? Guid.NewGuid().ToString());
        var handler = new StubHandler(fake.Handle);
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
                Timeout = TimeSpan.FromSeconds(5),
                Retry = new RetryOptions { Delay = TimeSpan.Zero, MaxJitter = TimeSpan.Zero }
            });

        var settings = Options.Create(new MaxioSettings
        {
            ApiKey = "test",
            Subdomain = "test",
            ProductFamilyHandle = "test-family"
        });

        var service = new SubscriptionBillingService(
            client,
            settings,
            new SubscriptionClaimStore(db),
            NullLogger<SubscriptionBillingService>.Instance);

        return (service, db);
    }

    private static CatalogContext CreateContext(string databaseName)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(databaseName)
            .Options;
        return new CatalogContext(options);
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string? GetQueryParam(Uri uri, string name)
    {
        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (string.Equals(Uri.UnescapeDataString(parts[0]), name, StringComparison.OrdinalIgnoreCase))
            {
                return parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
            }
        }

        return null;
    }

    private static string ReadReference(string? body, string section)
    {
        using var document = JsonDocument.Parse(body ?? "{}");
        return document.RootElement.GetProperty(section).GetProperty("reference").GetString() ?? string.Empty;
    }

    private static string CustomerJson(int id, string? reference) =>
        JsonSerializer.Serialize(new
        {
            customer = new
            {
                id,
                reference
            }
        });

    private static string SubscriptionJson(
        int id,
        string? reference,
        string state,
        string handle = "test-plan",
        string name = "Pro Plan",
        long priceInCents = 29900) =>
        JsonSerializer.Serialize(new
        {
            subscription = new
            {
                id,
                reference,
                state,
                product_price_in_cents = priceInCents,
                next_assessment_at = "2027-01-18T00:00:00Z",
                current_period_ends_at = "2027-01-18T00:00:00Z",
                product = new
                {
                    handle,
                    name
                }
            }
        });

    private sealed record ProductDef(
        int Id,
        string Handle,
        string Name,
        long PriceInCents,
        DateTimeOffset? ArchivedAt = null);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = _responder(request, body);
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed class FakeMaxio
    {
        private readonly object _sync = new();

        public List<ProductDef> Products { get; } = new();
        public bool CustomerExists { get; set; }
        public bool SubscriptionExists { get; set; }
        public string SubscriptionReference { get; set; } = "sub-ref";
        public int CustomerId { get; set; } = 100;
        public int SubscriptionId { get; set; } = 500;
        public int CreateCustomerCalls { get; private set; }
        public int CreateSubscriptionCalls { get; private set; }
        public int FindSubscriptionCalls { get; private set; }
        public string? LastCustomerBody { get; private set; }
        public string? LastSubscriptionBody { get; private set; }
        public Func<HttpRequestMessage, string?, HttpResponseMessage?>? Override { get; set; }

        public HttpResponseMessage Handle(HttpRequestMessage request, string? body)
        {
            lock (_sync)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method == HttpMethod.Post && path == "/customers.json")
                {
                    CreateCustomerCalls++;
                    LastCustomerBody = body;
                }

                if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
                {
                    CreateSubscriptionCalls++;
                    LastSubscriptionBody = body;
                }

                if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
                {
                    FindSubscriptionCalls++;
                }

                var overridden = Override?.Invoke(request, body);
                if (overridden is not null)
                {
                    return overridden;
                }

                if (request.Method == HttpMethod.Get && path == "/product_families.json")
                {
                    return Json(HttpStatusCode.OK,
                        """[{"product_family":{"id":1,"handle":"test-family","name":"eShopSubscribe"}}]""");
                }

                if (request.Method == HttpMethod.Get && path == "/product_families/1/products.json")
                {
                    var page = int.Parse(GetQueryParam(request.RequestUri!, "page") ?? "1");
                    var perPage = int.Parse(GetQueryParam(request.RequestUri!, "per_page") ?? "20");
                    var pageProducts = Products
                        .Skip((page - 1) * perPage)
                        .Take(perPage)
                        .Select(product => new
                        {
                            product = new
                            {
                                id = product.Id,
                                handle = product.Handle,
                                name = product.Name,
                                price_in_cents = product.PriceInCents,
                                interval = 1,
                                interval_unit = "month",
                                require_credit_card = false,
                                archived_at = product.ArchivedAt
                            }
                        });
                    return Json(HttpStatusCode.OK, JsonSerializer.Serialize(pageProducts));
                }

                if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
                {
                    if (!CustomerExists)
                    {
                        return Json(HttpStatusCode.NotFound, "{}");
                    }

                    var reference = GetQueryParam(request.RequestUri!, "reference");
                    return Json(HttpStatusCode.OK, CustomerJson(CustomerId, reference));
                }

                if (request.Method == HttpMethod.Post && path == "/customers.json")
                {
                    CustomerExists = true;
                    var reference = ReadReference(body, "customer");
                    return Json(HttpStatusCode.Created, CustomerJson(CustomerId, reference));
                }

                if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
                {
                    if (!SubscriptionExists)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound)
                        {
                            Content = new StringContent(string.Empty, Encoding.UTF8, "application/json")
                        };
                    }

                    var reference = GetQueryParam(request.RequestUri!, "reference") ?? SubscriptionReference;
                    return Json(HttpStatusCode.OK, SubscriptionJson(SubscriptionId, reference, "active"));
                }

                if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
                {
                    SubscriptionExists = true;
                    var reference = ReadReference(body, "subscription");
                    SubscriptionReference = reference;
                    return Json(HttpStatusCode.Created, SubscriptionJson(SubscriptionId, reference, "active"));
                }

                if (request.Method == HttpMethod.Get && path == $"/customers/{CustomerId}/subscriptions.json")
                {
                    return Json(HttpStatusCode.OK, "[" + SubscriptionJson(SubscriptionId, SubscriptionReference, "active") + "]");
                }

                return Json(HttpStatusCode.NotFound, "{}");
            }
        }
    }
}
