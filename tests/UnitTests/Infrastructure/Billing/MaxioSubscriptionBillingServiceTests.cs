using System.Net;
using System.Text;
using System.Text.Json;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.Subscriptions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSubscriptionBillingServiceTests
{
    private const string UserIdentity = "demouser@microsoft.com";
    private const string Email = "demouser@microsoft.com";
    private const string ProductFamilyHandle = "eshop-subscribe";

    [Fact]
    public async Task GetPlansAsync_MapsProductsFromConfiguredFamily()
    {
        var site = new FakeMaxioSite();
        using var context = CreateContext();
        var service = CreateService(site, context);

        var result = await service.GetPlansAsync(Guid.NewGuid());

        Assert.False(result.IsTruncated);
        Assert.Equal(2, result.Plans.Count);
        var pro = Assert.Single(result.Plans, p => p.Handle == "eshop-pro");
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(299.00m, pro.Price);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
        Assert.Equal(123, pro.DefaultPricePointId);
        Assert.False(pro.IsArchived);

        var productRequest = Assert.Single(site.Requests, r => r.Path.EndsWith("/products.json"));
        Assert.Equal(HttpMethod.Get, productRequest.Method);
        Assert.Contains("handle%3A" + ProductFamilyHandle, productRequest.Path, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("1", productRequest.Query["page"]);
        Assert.Equal("200", productRequest.Query["per_page"]);
    }

    [Fact]
    public async Task GetPlansAsync_StopsAtPageCapAndReportsTruncation()
    {
        var handler = new StubHandler((request, _) =>
        {
            var page = QueryValue(request.RequestUri!, "page") ?? "1";
            var items = Enumerable.Range(0, 200)
                .Select(i => new Dictionary<string, object?>
                {
                    ["product"] = new Dictionary<string, object?>
                    {
                        ["id"] = 1000 + i,
                        ["handle"] = $"plan-{page}-{i}",
                        ["name"] = $"Plan {page}-{i}",
                        ["price_in_cents"] = 100,
                        ["interval"] = 1,
                        ["interval_unit"] = "month"
                    }
                })
                .ToList();
            return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(items));
        });
        using var context = CreateContext();
        var service = CreateService(handler, context);

        var result = await service.GetPlansAsync(Guid.NewGuid());

        Assert.True(result.IsTruncated);
        Assert.Equal(2000, result.Plans.Count);
        Assert.Equal(10, handler.Requests.Count);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscription_AndRepeatReturnsExisting()
    {
        var site = new FakeMaxioSite();
        using var context = CreateContext();
        var service = CreateService(site, context);

        var first = await service.SubscribeAsync(UserIdentity, Email, "eshop-pro", Guid.NewGuid());
        var second = await service.SubscribeAsync(UserIdentity, Email, "eshop-pro", Guid.NewGuid());

        Assert.True(first.Created);
        Assert.Equal(701, first.Subscription.Id);
        Assert.Equal("eshop-pro", first.Subscription.PlanHandle);
        Assert.Equal(29900, first.Subscription.PriceInCents);
        Assert.Equal(299.00m, first.Subscription.Price);
        Assert.Equal("active", first.Subscription.State);
        Assert.NotNull(first.Subscription.NextBillingDate);
        Assert.Equal(501, first.Subscription.CustomerId);

        Assert.False(second.Created);
        Assert.Equal(701, second.Subscription.Id);

        Assert.Equal(1, site.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/customers.json")));
        Assert.Equal(1, site.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/subscriptions.json")));

        var customerClaim = await context.MaxioCustomerClaims.AsNoTracking().SingleAsync();
        Assert.Equal(ClaimState.Completed, customerClaim.State);
        Assert.Equal(501, customerClaim.MaxioCustomerId);

        var subscriptionClaim = await context.MaxioSubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.Equal(ClaimState.Completed, subscriptionClaim.State);
        Assert.Equal(701, subscriptionClaim.MaxioSubscriptionId);
    }

    [Fact]
    public async Task SubscribeAsync_DoubleClickConcurrent_CreatesOneCustomerAndOneSubscription()
    {
        var site = new FakeMaxioSite { CreateDelay = TimeSpan.FromMilliseconds(50) };
        var databaseName = Guid.NewGuid().ToString();
        using var context1 = CreateContext(databaseName);
        using var context2 = CreateContext(databaseName);
        var client = CreateClient(new StubHandler((request, body) => site.Handle(request, body)));
        var service1 = CreateService(client, context1);
        var service2 = CreateService(client, context2);

        var results = await Task.WhenAll(
            service1.SubscribeAsync(UserIdentity, Email, "eshop-pro", Guid.NewGuid()),
            service2.SubscribeAsync(UserIdentity, Email, "eshop-pro", Guid.NewGuid()));

        Assert.Equal(1, site.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/customers.json")));
        Assert.Equal(1, site.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/subscriptions.json")));
        Assert.All(results, r => Assert.Equal(701, r.Subscription.Id));
        Assert.Equal(1, results.Count(r => r.Created));

        using var verifyContext = CreateContext(databaseName);
        Assert.Equal(ClaimState.Completed, (await verifyContext.MaxioCustomerClaims.AsNoTracking().SingleAsync()).State);
        Assert.Equal(ClaimState.Completed, (await verifyContext.MaxioSubscriptionClaims.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task SubscribeAsync_CustomerConnectionFailureAfterProviderActed_SettlesByReference()
    {
        var site = new FakeMaxioSite { FailCustomerCreateAfterCreating = true };
        using var context = CreateContext();
        var service = CreateService(site, context);

        var result = await service.SubscribeAsync(UserIdentity, Email, "eshop-pro", Guid.NewGuid());

        Assert.True(result.Created);
        Assert.Equal(701, result.Subscription.Id);
        Assert.Equal(1, site.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/customers.json")));
        Assert.Equal(1, site.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/subscriptions.json")));
        var claim = await context.MaxioCustomerClaims.AsNoTracking().SingleAsync();
        Assert.Equal(ClaimState.Completed, claim.State);
        Assert.Equal(501, claim.MaxioCustomerId);
    }

    [Fact]
    public async Task SubscribeAsync_SubscriptionConnectionFailureAfterProviderActed_SettlesByReference()
    {
        var site = new FakeMaxioSite { FailSubscriptionCreateAfterCreating = true };
        using var context = CreateContext();
        var service = CreateService(site, context);

        var result = await service.SubscribeAsync(UserIdentity, Email, "eshop-pro", Guid.NewGuid());

        Assert.True(result.Created);
        Assert.Equal(701, result.Subscription.Id);
        Assert.Equal(1, site.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/subscriptions.json")));
        var claim = await context.MaxioSubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.Equal(ClaimState.Completed, claim.State);
        Assert.Equal(701, claim.MaxioSubscriptionId);
    }

    [Fact]
    public async Task SubscribeAsync_ProviderValidationFailure_ReleasesClaimAndMaps422()
    {
        var site = new FakeMaxioSite { RejectSubscriptionWith422 = true };
        using var context = CreateContext();
        var service = CreateService(site, context);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(UserIdentity, Email, "eshop-pro", Guid.NewGuid()));

        Assert.Equal(422, ex.StatusCode);
        Assert.Contains("Product not available", ex.Message);
        Assert.Empty(await context.MaxioSubscriptionClaims.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task SubscribeAsync_UnknownPlan_ReturnsBadRequestBeforeAnyWrite()
    {
        var site = new FakeMaxioSite();
        using var context = CreateContext();
        var service = CreateService(site, context);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(UserIdentity, Email, "not-a-plan", Guid.NewGuid()));

        Assert.Equal(400, ex.StatusCode);
        Assert.DoesNotContain(site.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task GetPlansAsync_UnreadableResponse_MapsProviderUnavailable()
    {
        var handler = new StubHandler((_, _) => JsonResponse(HttpStatusCode.OK, "[{\"product\":null}]"));
        using var context = CreateContext();
        var service = CreateService(handler, context);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(
            () => service.GetPlansAsync(Guid.NewGuid()));

        Assert.Equal(502, ex.StatusCode);
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_NoCustomer_ReturnsEmptyWithoutCreating()
    {
        var site = new FakeMaxioSite();
        using var context = CreateContext();
        var service = CreateService(site, context);

        var result = await service.GetMySubscriptionsAsync(UserIdentity, Guid.NewGuid());

        Assert.Empty(result);
        Assert.DoesNotContain(site.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_SettlesUnknownClaimByReference()
    {
        var site = new FakeMaxioSite();
        using var context = CreateContext();
        var service = CreateService(site, context);
        var first = await service.SubscribeAsync(UserIdentity, Email, "eshop-pro", Guid.NewGuid());
        Assert.NotNull(first.Subscription.Reference);

        var claim = await context.MaxioSubscriptionClaims.SingleAsync();
        claim.State = ClaimState.Unknown;
        await context.SaveChangesAsync();

        var result = await service.GetMySubscriptionsAsync(UserIdentity, Guid.NewGuid());

        Assert.Single(result);
        Assert.Equal(701, result[0].Id);
        var refreshed = await context.MaxioSubscriptionClaims.AsNoTracking().SingleAsync();
        Assert.Equal(ClaimState.Completed, refreshed.State);
    }

    private static MaxioSubscriptionBillingService CreateService(FakeMaxioSite site, CatalogContext context)
    {
        return CreateService(new StubHandler((request, body) => site.Handle(request, body)), context);
    }

    private static MaxioSubscriptionBillingService CreateService(HttpMessageHandler handler, CatalogContext context)
    {
        return CreateService(CreateClient(handler), context);
    }

    private static MaxioSubscriptionBillingService CreateService(MaxioAdvancedBillingClient client, CatalogContext context)
    {
        return new MaxioSubscriptionBillingService(
            client,
            context,
            Options.Create(new MaxioSettings
            {
                ApiKey = "test-key",
                Subdomain = "test-site",
                ProductFamilyHandle = ProductFamilyHandle
            }),
            NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static MaxioAdvancedBillingClient CreateClient(HttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return new MaxioAdvancedBillingClient(httpClient, new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Environment = ServerEnvironment.Us,
            Timeout = TimeSpan.FromSeconds(5),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        });
    }

    private static CatalogContext CreateContext(string? databaseName = null)
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(databaseName ?? Guid.NewGuid().ToString())
            .Options;
        return new CatalogContext(options);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json)
    {
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static string? QueryValue(Uri uri, string key)
    {
        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            var name = index >= 0 ? pair[..index] : pair;
            if (string.Equals(Uri.UnescapeDataString(name), key, StringComparison.Ordinal))
            {
                return index >= 0
                    ? Uri.UnescapeDataString(pair[(index + 1)..].Replace('+', ' '))
                    : string.Empty;
            }
        }

        return null;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            var query = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var key in new[] { "reference", "page", "per_page" })
            {
                query[key] = QueryValue(request.RequestUri!, key);
            }

            lock (Requests)
            {
                Requests.Add(new CapturedRequest
                {
                    Method = request.Method,
                    Path = request.RequestUri!.AbsolutePath,
                    Query = query
                });
            }

            var response = _responder(request, body);
            response.RequestMessage = request;
            return response;
        }
    }

    private sealed class CapturedRequest
    {
        public HttpMethod Method { get; init; } = HttpMethod.Get;
        public string Path { get; init; } = string.Empty;
        public Dictionary<string, string?> Query { get; init; } = new();
    }

    private sealed class FakeMaxioSite
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, FakeCustomer> _customersByReference = new();
        private readonly Dictionary<int, FakeCustomer> _customersById = new();
        private readonly Dictionary<string, FakeSubscription> _subscriptionsByReference = new();
        private int _nextCustomerId = 501;
        private int _nextSubscriptionId = 701;

        public TimeSpan CreateDelay { get; set; } = TimeSpan.Zero;
        public bool FailCustomerCreateAfterCreating { get; set; }
        public bool FailSubscriptionCreateAfterCreating { get; set; }
        public bool RejectSubscriptionWith422 { get; set; }
        public List<CapturedRequest> Requests { get; } = new();

        public HttpResponseMessage Handle(HttpRequestMessage request, string? body)
        {
            if (CreateDelay > TimeSpan.Zero && request.Method == HttpMethod.Post)
            {
                Thread.Sleep(CreateDelay);
            }

            var path = request.RequestUri!.AbsolutePath;
            lock (Requests)
            {
                var query = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var key in new[] { "reference", "page", "per_page" })
                {
                    query[key] = QueryValue(request.RequestUri!, key);
                }

                Requests.Add(new CapturedRequest
                {
                    Method = request.Method,
                    Path = path,
                    Query = query
                });
            }

            lock (_gate)
            {
                if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
                {
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(BuildProducts()));
                }

                if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
                {
                    var reference = QueryValue(request.RequestUri!, "reference") ?? string.Empty;
                    if (_customersByReference.TryGetValue(reference, out var customer))
                    {
                        return JsonResponse(HttpStatusCode.OK, CustomerJson(customer));
                    }

                    return JsonResponse(HttpStatusCode.NotFound, "{\"errors\":[\"not found\"]}");
                }

                if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
                {
                    using var document = JsonDocument.Parse(body ?? "{}");
                    var node = document.RootElement.GetProperty("customer");
                    var reference = node.GetProperty("reference").GetString()!;
                    var customer = new FakeCustomer
                    {
                        Id = _nextCustomerId++,
                        Reference = reference,
                        Email = node.GetProperty("email").GetString()!,
                        FirstName = node.GetProperty("first_name").GetString()!,
                        LastName = node.GetProperty("last_name").GetString()!
                    };
                    _customersByReference[reference] = customer;
                    _customersById[customer.Id] = customer;

                    if (FailCustomerCreateAfterCreating)
                    {
                        throw new HttpRequestException("connection reset");
                    }

                    return JsonResponse(HttpStatusCode.Created, CustomerJson(customer));
                }

                if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
                {
                    if (RejectSubscriptionWith422)
                    {
                        return JsonResponse(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Product not available\"]}");
                    }

                    using var document = JsonDocument.Parse(body ?? "{}");
                    var node = document.RootElement.GetProperty("subscription");
                    var reference = node.GetProperty("reference").GetString()!;
                    var customerId = node.GetProperty("customer_id").GetInt32();
                    var productHandle = node.GetProperty("product_handle").GetString()!;
                    var subscription = new FakeSubscription
                    {
                        Id = _nextSubscriptionId++,
                        Reference = reference,
                        CustomerId = customerId,
                        ProductHandle = productHandle,
                        PriceInCents = productHandle == "basic-plan" ? 2900 : 29900,
                        State = "active"
                    };
                    _subscriptionsByReference[reference] = subscription;

                    if (FailSubscriptionCreateAfterCreating)
                    {
                        throw new HttpRequestException("connection reset");
                    }

                    return JsonResponse(HttpStatusCode.Created, SubscriptionJson(subscription));
                }

                if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
                {
                    var reference = QueryValue(request.RequestUri!, "reference") ?? string.Empty;
                    if (_subscriptionsByReference.TryGetValue(reference, out var subscription))
                    {
                        return JsonResponse(HttpStatusCode.OK, SubscriptionJson(subscription));
                    }

                    return JsonResponse(HttpStatusCode.NotFound, string.Empty);
                }

                if (request.Method == HttpMethod.Get && path.Contains("/customers/", StringComparison.Ordinal)
                    && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
                {
                    var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                    var customerId = int.Parse(segments[1]);
                    var list = _subscriptionsByReference.Values
                        .Where(s => s.CustomerId == customerId)
                        .Select(s =>
                        {
                            using var doc = JsonDocument.Parse(SubscriptionJson(s));
                            return doc.RootElement.Clone();
                        })
                        .ToList();
                    return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(list));
                }

                return JsonResponse(HttpStatusCode.NotFound, "{}");
            }
        }

        private static List<Dictionary<string, object?>> BuildProducts()
        {
            return
            [
                new Dictionary<string, object?>
                {
                    ["product"] = new Dictionary<string, object?>
                    {
                        ["id"] = 7126957,
                        ["handle"] = "eshop-pro",
                        ["name"] = "Pro Plan",
                        ["description"] = "Pro Plan",
                        ["price_in_cents"] = 29900,
                        ["interval"] = 1,
                        ["interval_unit"] = "month",
                        ["default_product_price_point_id"] = 123,
                        ["product_price_point_id"] = 123,
                        ["product_price_point_handle"] = "default",
                        ["taxable"] = false,
                        ["require_credit_card"] = false
                    }
                },
                new Dictionary<string, object?>
                {
                    ["product"] = new Dictionary<string, object?>
                    {
                        ["id"] = 7126958,
                        ["handle"] = "basic-plan",
                        ["name"] = "Basic Plan",
                        ["price_in_cents"] = 2900,
                        ["interval"] = 1,
                        ["interval_unit"] = "month",
                        ["default_product_price_point_id"] = 124,
                        ["product_price_point_id"] = 124,
                        ["product_price_point_handle"] = "default",
                        ["taxable"] = false,
                        ["require_credit_card"] = false
                    }
                }
            ];
        }

        private static string CustomerJson(FakeCustomer customer)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["customer"] = new Dictionary<string, object?>
                {
                    ["id"] = customer.Id,
                    ["reference"] = customer.Reference,
                    ["email"] = customer.Email,
                    ["first_name"] = customer.FirstName,
                    ["last_name"] = customer.LastName
                }
            });
        }

        private static string SubscriptionJson(FakeSubscription subscription)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["subscription"] = new Dictionary<string, object?>
                {
                    ["id"] = subscription.Id,
                    ["state"] = subscription.State,
                    ["reference"] = subscription.Reference,
                    ["product_price_in_cents"] = subscription.PriceInCents,
                    ["current_period_started_at"] = DateTimeOffset.UtcNow,
                    ["current_period_ends_at"] = DateTimeOffset.UtcNow.AddDays(30),
                    ["next_assessment_at"] = DateTimeOffset.UtcNow.AddDays(30),
                    ["activated_at"] = DateTimeOffset.UtcNow,
                    ["product_price_point_id"] = 123,
                    ["product_price_point_type"] = "default",
                    ["customer"] = new Dictionary<string, object?> { ["id"] = subscription.CustomerId },
                    ["product"] = new Dictionary<string, object?>
                    {
                        ["id"] = subscription.ProductHandle == "basic-plan" ? 7126958 : 7126957,
                        ["handle"] = subscription.ProductHandle,
                        ["name"] = subscription.ProductHandle == "basic-plan" ? "Basic Plan" : "Pro Plan"
                    }
                }
            });
        }

        private sealed class FakeCustomer
        {
            public int Id { get; init; }
            public string Reference { get; init; } = string.Empty;
            public string Email { get; init; } = string.Empty;
            public string FirstName { get; init; } = string.Empty;
            public string LastName { get; init; } = string.Empty;
        }

        private sealed class FakeSubscription
        {
            public int Id { get; init; }
            public string Reference { get; init; } = string.Empty;
            public int CustomerId { get; init; }
            public string ProductHandle { get; init; } = string.Empty;
            public long PriceInCents { get; init; }
            public string State { get; init; } = string.Empty;
        }
    }
}
