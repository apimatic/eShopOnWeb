using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public sealed class MaxioSubscriptionBillingServiceTests
{
    private const string UserId = "billing-test-user";
    private const int CustomerId = 1001;
    private const int SubscriptionId = 2001;

    [TestMethod]
    public async Task SubscribeReconcilesDroppedWriteResponsesAndReturnsTheSameSubscriptionOnRetry()
    {
        using var handler = new MaxioStubHandler(dropCustomerCreateResponse: true,
            dropSubscriptionCreateResponse: true);
        using var transport = CreateTransport(handler);
        var client = new MaxioAdvancedBillingClient(transport, CreateClientOptions());
        await using var db = CreateDbContext(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot());
        var service = CreateService(client, db);

        SubscriptionPlansResponse plans = await service.GetPlansAsync(CancellationToken.None);
        Assert.AreEqual(1, plans.Plans.Count);
        Assert.AreEqual("eshop-pro", plans.Plans[0].Handle);
        Assert.AreEqual(29900L, plans.Plans[0].PriceInCents);
        Assert.IsFalse(plans.Plans[0].RequiresPaymentMethod);

        var request = new SubscribeRequest
        {
            PlanHandle = "eshop-pro",
            FirstName = "Test",
            LastName = "Shopper"
        };

        SubscribeResult first = await service.SubscribeAsync(request, CancellationToken.None);
        SubscribeResult retry = await service.SubscribeAsync(request, CancellationToken.None);
        MySubscriptionsResponse mine = await service.GetMySubscriptionsAsync(CancellationToken.None);

        Assert.IsFalse(first.IsPending);
        Assert.AreEqual(SubscriptionId, first.Subscription!.SubscriptionId);
        Assert.AreEqual(first.Subscription.SubscriptionId, retry.Subscription!.SubscriptionId);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.AreEqual("USD", first.Subscription.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-31T03:35:01+05:00"), first.Subscription.NextBillingDate);
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(1, handler.CustomerCreateCount);
        Assert.AreEqual(1, handler.SubscriptionCreateCount);
        Assert.AreEqual("invoice", handler.ObservedPaymentCollectionMethod);
    }

    [TestMethod]
    public async Task SubscribeRejectsPlansOutsideTheConfiguredFamilyBeforeWriting()
    {
        using var handler = new MaxioStubHandler();
        using var transport = CreateTransport(handler);
        var client = new MaxioAdvancedBillingClient(transport, CreateClientOptions());
        await using var db = CreateDbContext(Guid.NewGuid().ToString(), new InMemoryDatabaseRoot());
        var service = CreateService(client, db);

        SubscriptionBillingException exception = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(new SubscribeRequest
            {
                PlanHandle = "outside-family",
                FirstName = "Test",
                LastName = "Shopper"
            }, CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.NotFound, exception.StatusCode);
        Assert.AreEqual(0, handler.CustomerCreateCount);
        Assert.AreEqual(0, handler.SubscriptionCreateCount);
    }

    [TestMethod]
    public async Task ConcurrentSubscribeRequestsUseOneCustomerClaimAndOneSubscriptionClaim()
    {
        string databaseName = Guid.NewGuid().ToString();
        var databaseRoot = new InMemoryDatabaseRoot();
        using var handler = new MaxioStubHandler(synchronizeCustomerClaimRace: true);
        using var transport = CreateTransport(handler);
        var client = new MaxioAdvancedBillingClient(transport, CreateClientOptions());
        await using var firstDb = CreateDbContext(databaseName, databaseRoot);
        await using var secondDb = CreateDbContext(databaseName, databaseRoot);
        var firstService = CreateService(client, firstDb);
        var secondService = CreateService(client, secondDb);
        var request = new SubscribeRequest
        {
            PlanHandle = "eshop-pro",
            FirstName = "Test",
            LastName = "Shopper"
        };

        SubscribeResult[] concurrentResults = await Task.WhenAll(
            firstService.SubscribeAsync(request, CancellationToken.None),
            secondService.SubscribeAsync(request, CancellationToken.None));

        SubscribeResult retry = await firstService.SubscribeAsync(request, CancellationToken.None);

        Assert.IsTrue(concurrentResults.Any(result => result.Subscription is not null));
        Assert.AreEqual(SubscriptionId, retry.Subscription!.SubscriptionId);
        Assert.AreEqual(1, handler.CustomerCreateCount);
        Assert.AreEqual(1, handler.SubscriptionCreateCount);
    }

    private static HttpClient CreateTransport(HttpMessageHandler handler) =>
        new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    private static MaxioAdvancedBillingClientOptions CreateClientOptions() => new()
    {
        Environment = ServerEnvironment.Us,
        BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
        Timeout = TimeSpan.FromSeconds(3),
        Retry = new RetryOptions { MaxRetries = 0 },
        Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
    };

    private static AppIdentityDbContext CreateDbContext(string databaseName, InMemoryDatabaseRoot databaseRoot)
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>()
            .UseInMemoryDatabase(databaseName, databaseRoot)
            .Options;
        return new AppIdentityDbContext(options);
    }

    private static MaxioSubscriptionBillingService CreateService(
        MaxioAdvancedBillingClient client,
        AppIdentityDbContext db) =>
        new(client, db, Options.Create(new MaxioBillingOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        }), TimeProvider.System, NullLogger<MaxioSubscriptionBillingService>.Instance,
            new CurrentUserStub());

    private sealed class CurrentUserStub : ICurrentEshopUser
    {
        public Task<ApplicationUser> GetAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new ApplicationUser { Id = UserId, Email = "shopper@example.test" });
    }

    private sealed class MaxioStubHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, string> _customers = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _subscriptions = new(StringComparer.Ordinal);
        private readonly bool _dropCustomerCreateResponse;
        private readonly bool _dropSubscriptionCreateResponse;
        private readonly bool _synchronizeCustomerClaimRace;
        private readonly TaskCompletionSource _firstTwoCustomerLookups =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _thirdCustomerLookup =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _customerLookupCount;
        private int _customerCreateCount;
        private int _subscriptionCreateCount;

        public MaxioStubHandler(
            bool dropCustomerCreateResponse = false,
            bool dropSubscriptionCreateResponse = false,
            bool synchronizeCustomerClaimRace = false)
        {
            _dropCustomerCreateResponse = dropCustomerCreateResponse;
            _dropSubscriptionCreateResponse = dropSubscriptionCreateResponse;
            _synchronizeCustomerClaimRace = synchronizeCustomerClaimRace;
        }

        public int CustomerCreateCount => Volatile.Read(ref _customerCreateCount);
        public int SubscriptionCreateCount => Volatile.Read(ref _subscriptionCreateCount);
        public string? ObservedPaymentCollectionMethod { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/product_families/", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK,
                    "[{\"product\":{\"id\":7126957,\"name\":\"Pro Plan\",\"handle\":\"eshop-pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}]");
            }

            if (path == "/customers/lookup.json" && request.Method == HttpMethod.Get)
            {
                return await ReadCustomerAsync(request.RequestUri, cancellationToken);
            }

            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                return await CreateCustomerAsync(request, cancellationToken);
            }

            if (path == "/subscriptions/lookup.json" && request.Method == HttpMethod.Get)
            {
                string reference = ReadReference(request.RequestUri);
                return _subscriptions.TryGetValue(reference, out string? subscription)
                    ? Json(HttpStatusCode.OK, subscription)
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                return await CreateSubscriptionAsync(request, cancellationToken);
            }

            if (path == $"/customers/{CustomerId}/subscriptions.json" && request.Method == HttpMethod.Get)
            {
                string[] subscriptions = _subscriptions.Values
                    .Select(value => JsonDocument.Parse(value).RootElement.GetProperty("subscription").GetRawText())
                    .ToArray();
                string response = "[" + string.Join(",", subscriptions.Select(value =>
                    "{\"subscription\":" + value + "}")) + "]";
                return Json(HttpStatusCode.OK, response);
            }

            throw new InvalidOperationException($"Unexpected Maxio test request: {request.Method} {path}");
        }

        private async Task<HttpResponseMessage> ReadCustomerAsync(Uri? uri, CancellationToken cancellationToken)
        {
            int lookupNumber = Interlocked.Increment(ref _customerLookupCount);
            if (_synchronizeCustomerClaimRace && lookupNumber <= 2)
            {
                if (lookupNumber == 2)
                {
                    _firstTwoCustomerLookups.TrySetResult();
                }

                await _firstTwoCustomerLookups.Task.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (_synchronizeCustomerClaimRace && lookupNumber == 3)
            {
                _thirdCustomerLookup.TrySetResult();
            }

            string reference = ReadReference(uri);
            return _customers.TryGetValue(reference, out string? customer)
                ? Json(HttpStatusCode.OK, customer)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private async Task<HttpResponseMessage> CreateCustomerAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _customerCreateCount);
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            string reference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
            string response = JsonSerializer.Serialize(new
            {
                customer = new { id = CustomerId, reference }
            });

            if (_synchronizeCustomerClaimRace)
            {
                await _thirdCustomerLookup.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            _customers[reference] = response;
            if (_dropCustomerCreateResponse)
            {
                throw new HttpRequestException("Simulated lost customer response.");
            }

            return Json(HttpStatusCode.Created, response);
        }

        private async Task<HttpResponseMessage> CreateSubscriptionAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _subscriptionCreateCount);
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            JsonElement subscriptionRequest = body.RootElement.GetProperty("subscription");
            string reference = subscriptionRequest.GetProperty("reference").GetString()!;
            ObservedPaymentCollectionMethod = subscriptionRequest.GetProperty("payment_collection_method").GetString();
            string response = JsonSerializer.Serialize(new
            {
                subscription = new
                {
                    id = SubscriptionId,
                    state = "active",
                    product_price_in_cents = 29900,
                    currency = "USD",
                    current_period_ends_at = "2027-01-31T03:35:01+05:00",
                    reference,
                    product = new { handle = "eshop-pro", name = "Pro Plan" }
                }
            });
            _subscriptions[reference] = response;

            if (_dropSubscriptionCreateResponse)
            {
                throw new HttpRequestException("Simulated lost subscription response.");
            }

            return Json(HttpStatusCode.Created, response);
        }

        private static string ReadReference(Uri? uri)
        {
            string referenceParameter = uri!.Query.TrimStart('?').Split('&')
                .Single(value => value.StartsWith("reference=", StringComparison.Ordinal));
            return WebUtility.UrlDecode(referenceParameter["reference=".Length..])!;
        }

        private static HttpResponseMessage Json(HttpStatusCode statusCode, string content) =>
            new(statusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
    }
}
