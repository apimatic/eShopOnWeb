using System.Net;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioSubscriptionBillingServiceTests
{
    private static readonly BillingCustomer Shopper = new("Shopper@Example.com", "shopper@example.com");

    /// <summary>A stateful fake of the Maxio routes the service uses.</summary>
    private sealed class FakeMaxio
    {
        private readonly object _gate = new();
        public List<string> Catalog { get; } = new() { MaxioStub.Product("eshop-pro"), MaxioStub.Product("basic-plan", 2900) };
        public Dictionary<string, int> Customers { get; } = new();
        public List<(int Id, int CustomerId, string Handle, string State)> Subscriptions { get; } = new();

        /// <summary>When set, the subscription POST lands at Maxio but the caller sees this instead.</summary>
        public Func<HttpResponseMessage>? CreateSubscriptionOutcome { get; set; }
        public HttpResponseMessage? CreateSubscriptionRejection { get; set; }
        public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

        public HttpResponseMessage Handle(HttpRequestMessage request, string? body)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return MaxioStub.Json(HttpStatusCode.OK, "[" + string.Join(",", Catalog) + "]");
            }
            if (request.Method == HttpMethod.Get && path == "/site.json")
            {
                return MaxioStub.Json(HttpStatusCode.OK, MaxioStub.RelationshipInvoicingSite);
            }
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split("reference=")[1].Split('&')[0]);
                lock (_gate)
                {
                    return Customers.TryGetValue(reference, out var id)
                        ? MaxioStub.Json(HttpStatusCode.OK, MaxioStub.Customer(id, reference))
                        : MaxioStub.Json(HttpStatusCode.NotFound, "");
                }
            }
            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                Thread.Sleep(WriteDelay);
                var reference = JsonDocument.Parse(body!).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                lock (_gate)
                {
                    if (Customers.ContainsKey(reference))
                    {
                        return MaxioStub.Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference must be unique"]}""");
                    }
                    Customers[reference] = 100 + Customers.Count;
                    return MaxioStub.Json(HttpStatusCode.Created, MaxioStub.Customer(Customers[reference], reference));
                }
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = int.Parse(path.Split('/')[2]);
                lock (_gate)
                {
                    var items = Subscriptions.Where(s => s.CustomerId == customerId)
                        .Select(s => MaxioStub.Subscription(s.Id, s.Handle, s.State));
                    return MaxioStub.Json(HttpStatusCode.OK, "[" + string.Join(",", items) + "]");
                }
            }
            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                Thread.Sleep(WriteDelay);
                if (CreateSubscriptionRejection is { } rejection)
                {
                    return rejection;
                }
                var sub = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
                var handle = sub.GetProperty("product_handle").GetString()!;
                var customerId = sub.GetProperty("customer_id").GetInt32();
                int id;
                lock (_gate)
                {
                    id = 9000 + Subscriptions.Count;
                    Subscriptions.Add((id, customerId, handle, "active"));
                }
                return CreateSubscriptionOutcome?.Invoke() ?? MaxioStub.Json(HttpStatusCode.Created, MaxioStub.Subscription(id, handle));
            }
            return MaxioStub.Json(HttpStatusCode.NotFound, "{}");
        }
    }

    private static (MaxioStub Stub, FakeMaxio Maxio) Create()
    {
        var maxio = new FakeMaxio();
        var stub = new MaxioStub { Responder = maxio.Handle };
        return (stub, maxio);
    }

    [Fact]
    public async Task ListPlans_ReturnsOfferedProductsOfTheConfiguredFamilyByHandle()
    {
        var (stub, maxio) = Create();
        maxio.Catalog.Add(MaxioStub.Product("needs-card", requireCard: true));
        maxio.Catalog.Add(MaxioStub.Product("retired", archived: true));

        var catalog = await stub.CreateService().ListPlansAsync();

        Assert.False(catalog.IsPartial);
        Assert.Equal(new[] { "eshop-pro", "basic-plan" }, catalog.Plans.Select(p => p.Handle));
        Assert.Equal(29900, catalog.Plans[0].PriceInCents);
        Assert.Equal("month", catalog.Plans[0].IntervalUnit);
        Assert.Contains(stub.Requests, r => r.Path == "/product_families/handle%3Atest-family/products.json");
    }

    [Fact]
    public async Task ListPlans_FlagsAPartialCatalogWhenThePageCapIsHit()
    {
        var stub = new MaxioStub
        {
            Responder = (_, _) => MaxioStub.Json(HttpStatusCode.OK,
                "[" + string.Join(",", Enumerable.Range(0, MaxioSubscriptionBillingService.CatalogPageSize).Select(i => MaxioStub.Product("p" + i))) + "]"),
        };

        var catalog = await stub.CreateService().ListPlansAsync();

        Assert.True(catalog.IsPartial);
        Assert.Equal(MaxioSubscriptionBillingService.CatalogMaxPages, stub.Count(HttpMethod.Get, "/products.json"));
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscriptionOnce()
    {
        var (stub, maxio) = Create();

        var result = await stub.CreateService().SubscribeAsync(Shopper, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.NotNull(result.Subscription.NextBillingAt);
        Assert.Single(maxio.Customers);
        Assert.Single(maxio.Subscriptions);

        var createBody = stub.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!;
        Assert.Contains("\"payment_collection_method\":\"remittance\"", createBody);
        var customerBody = stub.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/customers.json").Body!;
        Assert.Contains($"\"reference\":\"{MaxioCustomerReference.For(Shopper.UserName)}\"", customerBody);
    }

    [Fact]
    public async Task Subscribe_RepeatReturnsTheExistingSubscriptionWithoutWriting()
    {
        var (stub, maxio) = Create();
        var service = stub.CreateService();
        var first = await service.SubscribeAsync(Shopper, "eshop-pro");

        var second = await service.SubscribeAsync(Shopper with { UserName = "SHOPPER@example.com" }, "eshop-pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.SubscriptionId, second.Subscription.SubscriptionId);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/customers.json"));
    }

    [Fact]
    public async Task Subscribe_ConcurrentRequestsWriteOnceAndAllSucceed()
    {
        var (stub, maxio) = Create();
        maxio.WriteDelay = TimeSpan.FromMilliseconds(100);
        var service = stub.CreateService();

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.SubscribeAsync(Shopper, "eshop-pro")));

        Assert.Single(results.Select(r => r.Subscription.SubscriptionId).Distinct());
        Assert.Single(results, r => r.Created);
        Assert.Single(maxio.Subscriptions);
        Assert.Single(maxio.Customers);
    }

    [Fact]
    public async Task Subscribe_DroppedConnectionAfterTheWriteLandedIsReportedAsSuccess()
    {
        var (stub, maxio) = Create();
        maxio.CreateSubscriptionOutcome = () => throw new HttpRequestException("connection reset");

        var result = await stub.CreateService().SubscribeAsync(Shopper, "eshop-pro");

        Assert.True(result.Created);
        Assert.Single(maxio.Subscriptions);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json")); // the SDK never resent the write
    }

    [Fact]
    public async Task Subscribe_ARealRefusalSurfacesTheProviderMessages()
    {
        var (stub, maxio) = Create();
        maxio.CreateSubscriptionRejection = MaxioStub.Json(HttpStatusCode.UnprocessableEntity,
            """{"errors":["No payment method was on file"]}""");

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => stub.CreateService().SubscribeAsync(Shopper, "eshop-pro"));

        Assert.Equal(BillingFailureKind.Rejected, ex.Kind);
        Assert.Equal(new[] { "No payment method was on file" }, ex.Details);
        Assert.Empty(maxio.Subscriptions);
    }

    [Fact]
    public async Task Subscribe_RejectsAPlanOutsideTheConfiguredFamilyWithoutWriting()
    {
        var (stub, _) = Create();

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => stub.CreateService().SubscribeAsync(Shopper, "not-offered"));

        Assert.Equal(BillingFailureKind.InvalidRequest, ex.Kind);
        Assert.DoesNotContain(stub.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Subscribe_ACanceledSubscriptionDoesNotBlockSubscribingAgain()
    {
        var (stub, maxio) = Create();
        var service = stub.CreateService();
        await service.SubscribeAsync(Shopper, "eshop-pro");
        var old = maxio.Subscriptions[0];
        maxio.Subscriptions[0] = old with { State = "canceled" };

        var again = await service.SubscribeAsync(Shopper, "eshop-pro");

        Assert.True(again.Created);
        Assert.Equal(2, maxio.Subscriptions.Count);
    }

    [Fact]
    public async Task ListSubscriptions_ForAShopperWithoutACustomerReturnsEmptyAndCreatesNothing()
    {
        var (stub, maxio) = Create();

        var list = await stub.CreateService().ListSubscriptionsAsync(Shopper);

        Assert.Empty(list.Subscriptions);
        Assert.Empty(maxio.Customers);
        Assert.DoesNotContain(stub.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task ProviderAuthFailureIsNotBlamedOnTheCaller()
    {
        var stub = new MaxioStub { Responder = (_, _) => MaxioStub.Json(HttpStatusCode.Unauthorized, "") };

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => stub.CreateService().ListPlansAsync());

        Assert.Equal(BillingFailureKind.ProviderFailure, ex.Kind);
    }

    [Fact]
    public void CustomerReference_IsStableCaseInsensitiveAndDoesNotCarryTheEmail()
    {
        var a = MaxioCustomerReference.For("Shopper@Example.com");
        var b = MaxioCustomerReference.For(" shopper@example.COM ");

        Assert.Equal(a, b);
        Assert.StartsWith("eshop-", a);
        Assert.DoesNotContain("shopper", a);
        Assert.NotEqual(a, MaxioCustomerReference.For("other@example.com"));
    }

    [Fact]
    public void Settings_ReportEveryMissingKeyByName()
    {
        var problems = new MaxioSettings().Validate();

        Assert.Contains(problems, p => p.Contains("Maxio:ApiKey"));
        Assert.Contains(problems, p => p.Contains("Maxio:ProductFamilyHandle"));
        Assert.Contains(problems, p => p.Contains("Maxio:Subdomain"));
        Assert.Empty(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" }.Validate());
        Assert.Contains(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "not a url" }.Validate(),
            p => p.Contains("Maxio:BaseUrl"));
    }
}
