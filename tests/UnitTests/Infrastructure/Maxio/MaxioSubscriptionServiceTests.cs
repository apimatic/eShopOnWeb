using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioSubscriptionServiceTests
{
    private const string ProductFamilyHandle = "eshop-subscribe";
    private const string ProPlanHandle = "eshop-pro";
    private const string CustomerReference = "eshop-demouser@microsoft.com";

    private readonly FakeMaxioBillingClient _client = new();
    private readonly IAppLogger<MaxioSubscriptionService> _logger = Substitute.For<IAppLogger<MaxioSubscriptionService>>();

    private MaxioSubscriptionService CreateService()
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = ProductFamilyHandle,
        });

        return new MaxioSubscriptionService(_client, options, _logger, new MaxioSubscribeLockRegistry());
    }

    private static MaxioCustomerInfo NewCustomer() => new()
    {
        Reference = CustomerReference,
        FirstName = "Demouser",
        LastName = "eShop",
        Email = "demouser@microsoft.com",
    };

    private static MaxioSubscriptionPlan NewPlan(string handle = ProPlanHandle) => new()
    {
        Id = 7126957,
        Handle = handle,
        Name = "Pro Plan",
        PriceInCents = 29900,
        Interval = 1,
        IntervalUnit = "month",
        Currency = "USD",
    };

    private static MaxioCustomer NewCustomerRecord(long id = 42) => new()
    {
        Id = id,
        Reference = CustomerReference,
        FirstName = "Demouser",
        LastName = "eShop",
        Email = "demouser@microsoft.com",
    };

    private static MaxioSubscription NewSubscription(long id = 100, string state = "active", string productHandle = ProPlanHandle) => new()
    {
        Id = id,
        State = state,
        CustomerId = 42,
        ProductHandle = productHandle,
        ProductName = "Pro Plan",
        ProductPriceInCents = 29900,
        ProductInterval = 1,
        ProductIntervalUnit = "month",
        Currency = "USD",
    };

    [Fact]
    public async Task GetSubscriptionPlansAsync_ListsPlansFromConfiguredProductFamily()
    {
        _client.Plans.Add(NewPlan());
        _client.Plans.Add(NewPlan("basic-plan"));

        var plans = await CreateService().GetSubscriptionPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal(new[] { ProductFamilyHandle }, _client.RequestedFamilyHandles);
    }

    [Fact]
    public async Task SubscribeAsync_WhenCustomerMissing_CreatesCustomerAndSubscriptionWithUniquenessToken()
    {
        _client.Plans.Add(NewPlan());
        _client.CustomerLookupResults.Enqueue(null); // customer does not exist yet
        _client.CustomerToCreate = NewCustomerRecord();
        _client.SubscriptionListings.Enqueue(new List<MaxioSubscription>());
        _client.SubscriptionToCreate = NewSubscription(id: 555);

        var result = await CreateService().SubscribeAsync(NewCustomer(), ProPlanHandle);

        Assert.Equal(555, result.Id);

        var createdCustomer = Assert.Single(_client.CreatedCustomers);
        Assert.Equal(CustomerReference, createdCustomer.Reference);

        var createdSubscription = Assert.Single(_client.CreatedSubscriptions);
        Assert.Equal(ProPlanHandle, createdSubscription.ProductHandle);
        Assert.Equal(42, createdSubscription.CustomerId);
        Assert.True(Guid.TryParse(createdSubscription.UniquenessToken, out _),
            "Subscription create must carry a uniqueness token for Maxio duplicate prevention.");
    }

    [Fact]
    public async Task SubscribeAsync_WhenCustomerAlreadyHasOpenSubscription_ReturnsExistingWithoutCreating()
    {
        _client.Plans.Add(NewPlan());
        _client.CustomerLookupResults.Enqueue(NewCustomerRecord());
        _client.SubscriptionListings.Enqueue(new List<MaxioSubscription> { NewSubscription(id: 777, state: "active") });

        var result = await CreateService().SubscribeAsync(NewCustomer(), ProPlanHandle);

        Assert.Equal(777, result.Id);
        Assert.Empty(_client.CreatedSubscriptions);
        Assert.Empty(_client.CreatedCustomers);
    }

    [Fact]
    public async Task SubscribeAsync_WhenExistingSubscriptionIsClosed_CreatesNewOne()
    {
        _client.Plans.Add(NewPlan());
        _client.CustomerLookupResults.Enqueue(NewCustomerRecord());
        _client.SubscriptionListings.Enqueue(new List<MaxioSubscription> { NewSubscription(id: 777, state: "canceled") });
        _client.SubscriptionToCreate = NewSubscription(id: 888);

        var result = await CreateService().SubscribeAsync(NewCustomer(), ProPlanHandle);

        Assert.Equal(888, result.Id);
        Assert.Single(_client.CreatedSubscriptions);
    }

    [Fact]
    public async Task SubscribeAsync_WithUnknownPlanHandle_ThrowsPlanNotFoundAndNeverCallsMaxioWrites()
    {
        _client.Plans.Add(NewPlan());

        await Assert.ThrowsAsync<MaxioPlanNotFoundException>(
            () => CreateService().SubscribeAsync(NewCustomer(), "no-such-plan"));

        Assert.Empty(_client.CreatedCustomers);
        Assert.Empty(_client.CreatedSubscriptions);
    }

    [Fact]
    public async Task SubscribeAsync_WhenCreateHitsDuplicateSubmission_ReconcilesToExistingSubscription()
    {
        _client.Plans.Add(NewPlan());
        _client.CustomerLookupResults.Enqueue(NewCustomerRecord());
        // First listing (pre-check): no subscription yet.
        _client.SubscriptionListings.Enqueue(new List<MaxioSubscription>());
        // Second listing (post-409 reconciliation): the first attempt actually succeeded.
        _client.SubscriptionListings.Enqueue(new List<MaxioSubscription> { NewSubscription(id: 999) });
        _client.CreateSubscriptionException = new MaxioDuplicateSubmissionException(
            new[] { "DuplicatePrevention::DuplicateSubmissionError" }, "create subscription");

        var result = await CreateService().SubscribeAsync(NewCustomer(), ProPlanHandle);

        Assert.Equal(999, result.Id);
        Assert.Equal(2, _client.SubscriptionListCount);
    }

    [Fact]
    public async Task SubscribeAsync_WhenCustomerCreateLosesReferenceRace_ReconcilesByLookup()
    {
        _client.Plans.Add(NewPlan());
        // First lookup: not found. Second lookup (after the 422): found.
        _client.CustomerLookupResults.Enqueue(null);
        _client.CustomerLookupResults.Enqueue(NewCustomerRecord());
        _client.CreateCustomerException = new MaxioApiException(422, new[] { "Reference has already been taken" }, "create customer");
        _client.SubscriptionListings.Enqueue(new List<MaxioSubscription>());
        _client.SubscriptionToCreate = NewSubscription(id: 111);

        var result = await CreateService().SubscribeAsync(NewCustomer(), ProPlanHandle);

        Assert.Equal(111, result.Id);
        Assert.Equal(2, _client.CustomerLookupCount);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_WhenCustomerUnknown_ReturnsEmptyWithoutListing()
    {
        var result = await CreateService().GetSubscriptionsAsync("eshop-unknown");

        Assert.Empty(result);
        Assert.Equal(0, _client.SubscriptionListCount);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsSubscriptionsMostRecentFirst()
    {
        _client.CustomerLookupResults.Enqueue(NewCustomerRecord());
        _client.SubscriptionListings.Enqueue(new List<MaxioSubscription>
        {
            NewSubscription(id: 1, state: "canceled") with { CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero) },
            NewSubscription(id: 2, state: "active") with { CreatedAt = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero) },
        });

        var result = await CreateService().GetSubscriptionsAsync(CustomerReference);

        Assert.Equal(2, result.Count);
        Assert.Equal(2, result[0].Id);
        Assert.Equal(1, result[1].Id);
    }

    /// <summary>
    /// Scriptable in-memory stand-in for the Maxio Billing API, so tests can control call
    /// sequences (lookup-then-create, pre-check-then-reconcile) and capture what was sent.
    /// </summary>
    private sealed class FakeMaxioBillingClient : IMaxioBillingClient
    {
        public List<MaxioSubscriptionPlan> Plans { get; } = new();
        public Queue<MaxioCustomer?> CustomerLookupResults { get; } = new();
        public MaxioCustomer? CustomerToCreate { get; set; }
        public Exception? CreateCustomerException { get; set; }
        public Queue<List<MaxioSubscription>> SubscriptionListings { get; } = new();
        public MaxioSubscription? SubscriptionToCreate { get; set; }
        public Exception? CreateSubscriptionException { get; set; }

        public List<string> RequestedFamilyHandles { get; } = new();
        public List<MaxioCustomerInfo> CreatedCustomers { get; } = new();
        public List<CreatedSubscription> CreatedSubscriptions { get; } = new();
        public int CustomerLookupCount { get; private set; }
        public int SubscriptionListCount { get; private set; }

        public sealed record CreatedSubscription(string ProductHandle, long CustomerId, string UniquenessToken);

        public Task<IReadOnlyList<MaxioSubscriptionPlan>> GetSubscriptionPlansAsync(string productFamilyHandle, CancellationToken cancellationToken = default)
        {
            RequestedFamilyHandles.Add(productFamilyHandle);
            return Task.FromResult<IReadOnlyList<MaxioSubscriptionPlan>>(Plans.ToList());
        }

        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
        {
            CustomerLookupCount++;
            var result = CustomerLookupResults.Count > 0 ? CustomerLookupResults.Dequeue() : null;
            return Task.FromResult(result);
        }

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerInfo customer, CancellationToken cancellationToken = default)
        {
            CreatedCustomers.Add(customer);
            if (CreateCustomerException is not null)
            {
                throw CreateCustomerException;
            }

            return Task.FromResult(CustomerToCreate ?? throw new InvalidOperationException("Fake client: CustomerToCreate not configured."));
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        {
            SubscriptionListCount++;
            var result = SubscriptionListings.Count > 0 ? SubscriptionListings.Dequeue() : new List<MaxioSubscription>();
            return Task.FromResult<IReadOnlyList<MaxioSubscription>>(result);
        }

        public Task<MaxioSubscription> CreateSubscriptionAsync(string productHandle, long customerId, string uniquenessToken, CancellationToken cancellationToken = default)
        {
            CreatedSubscriptions.Add(new CreatedSubscription(productHandle, customerId, uniquenessToken));
            if (CreateSubscriptionException is not null)
            {
                throw CreateSubscriptionException;
            }

            return Task.FromResult(SubscriptionToCreate ?? throw new InvalidOperationException("Fake client: SubscriptionToCreate not configured."));
        }
    }
}