using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio.MaxioBillingServiceTests;

public class SubscribeTests
{
    private const string PlanHandle = "eshop-pro";

    private readonly IMaxioClient _client = Substitute.For<IMaxioClient>();
    private readonly MaxioUserProfile _user = new("user-id-1", "demouser@microsoft.com", "demouser@microsoft.com", "Demouser", "Demouser");

    private MaxioBillingService CreateService() => new(
        _client,
        Options.Create(new MaxioOptions { ApiKey = "test-key", Subdomain = "test-site", ProductFamilyHandle = "test-family" }),
        new MemoryCache(new MemoryCacheOptions()),
        NullLogger<MaxioBillingService>.Instance);

    private static MaxioCustomer Customer(long id = 100) => new()
    {
        Id = id,
        Email = "demouser@microsoft.com",
        Reference = "eshop-user-id-1",
    };

    private static MaxioSubscription Subscription(long id, string state, string productHandle) => new()
    {
        Id = id,
        State = state,
        Customer = Customer(),
        Product = new MaxioProduct { Id = 7, Handle = productHandle, Name = "Pro Plan", PriceInCents = 29900, Interval = 1, IntervalUnit = "month" },
        CreatedAt = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
        NextAssessmentAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
    };

    [Fact]
    public async Task FirstSubscribeProvisionsCustomerThenEnrolls()
    {
        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>()).Returns((MaxioCustomer?)null);
        _client.CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>(), Arg.Any<CancellationToken>()).Returns(Customer());
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(500, "active", PlanHandle));

        var result = await CreateService().SubscribeAsync(_user, PlanHandle);

        Assert.Equal(500, result.Id);
        Assert.Equal("active", result.State);
        Assert.Equal(PlanHandle, result.Plan?.Handle);

        await _client.Received(1).CreateCustomerAsync(Arg.Is<MaxioCreateCustomerRequest>(r =>
            r.Customer.Reference == "eshop-user-id-1" &&
            r.Customer.Email == "demouser@microsoft.com" &&
            !string.IsNullOrWhiteSpace(r.Customer.FirstName) &&
            !string.IsNullOrWhiteSpace(r.Customer.LastName)), Arg.Any<CancellationToken>());

        await _client.Received(1).CreateSubscriptionAsync(Arg.Is<MaxioCreateSubscriptionRequest>(r =>
            r.Subscription.ProductHandle == PlanHandle &&
            r.Subscription.CustomerId == 100 &&
            r.Subscription.PaymentCollectionMethod == "remittance"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExistingCustomerIsReusedWithoutCreatingAnother()
    {
        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>()).Returns(Customer(100));
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(500, "active", PlanHandle));

        await CreateService().SubscribeAsync(_user, PlanHandle);

        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExistingLiveSubscriptionIsReturnedInsteadOfCreatingDuplicate()
    {
        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>()).Returns(Customer(100));
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(500, "active", PlanHandle) });

        var result = await CreateService().SubscribeAsync(_user, PlanHandle);

        Assert.Equal(500, result.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("trialing")]
    [InlineData("on_hold")]
    [InlineData("pending_cancellation")]
    public async Task NonTerminalStatesCountAsLiveSubscriptions(string state)
    {
        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>()).Returns(Customer(100));
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(500, state, PlanHandle) });

        var result = await CreateService().SubscribeAsync(_user, PlanHandle);

        Assert.Equal(500, result.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("trial_ended")]
    public async Task TerminalStatesAllowResubscribing(string state)
    {
        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>()).Returns(Customer(100));
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(500, state, PlanHandle) });
        _client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(501, "active", PlanHandle));

        var result = await CreateService().SubscribeAsync(_user, PlanHandle);

        Assert.Equal(501, result.Id);
        await _client.Received(1).CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscriptionToOtherPlanDoesNotBlockSubscribe()
    {
        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>()).Returns(Customer(100));
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(500, "active", "basic-plan") });
        _client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(501, "active", PlanHandle));

        var result = await CreateService().SubscribeAsync(_user, PlanHandle);

        Assert.Equal(501, result.Id);
    }

    [Fact]
    public async Task ConcurrentDoubleSubscribeCreatesCustomerAndSubscriptionOnlyOnce()
    {
        var createCustomerCalls = 0;
        var createSubscriptionCalls = 0;

        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // First lookup misses; the customer materializes once created.
                return Volatile.Read(ref createCustomerCalls) > 0
                    ? Task.FromResult<MaxioCustomer?>(Customer(100))
                    : Task.FromResult<MaxioCustomer?>(null);
            });

        _client.CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                Interlocked.Increment(ref createCustomerCalls);
                await Task.Delay(50);
                return Customer(100);
            });

        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<MaxioSubscription>>(new List<MaxioSubscription>()));

        _client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                Interlocked.Increment(ref createSubscriptionCalls);
                await Task.Delay(50);
                return Subscription(500, "active", PlanHandle);
            });

        var service = CreateService();

        // Simulate a browser double-click: two identical requests in flight together.
        var first = service.SubscribeAsync(_user, PlanHandle);
        var second = service.SubscribeAsync(_user, PlanHandle);
        var results = await Task.WhenAll(first, second);

        Assert.Equal(1, createCustomerCalls);
        Assert.Equal(1, createSubscriptionCalls);
        Assert.Equal(results[0].Id, results[1].Id);
    }

    [Fact]
    public async Task CustomerCreateConflictFallsBackToLookup()
    {
        // First lookup misses; create loses the uniqueness race (422); second
        // lookup finds the customer created by the concurrent request.
        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null, Customer(100));

        _client.CreateCustomerAsync(Arg.Any<MaxioCreateCustomerRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<MaxioCustomer>(
                new MaxioApiException(HttpStatusCode.UnprocessableEntity, "createCustomer", new[] { "Reference has already been taken." }, null)));

        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<MaxioCreateSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(Subscription(500, "active", PlanHandle));

        var result = await CreateService().SubscribeAsync(_user, PlanHandle);

        Assert.Equal(500, result.Id);
        Assert.Equal(100, result.CustomerId);
    }

    [Fact]
    public async Task MissingPlanHandleIsRejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => CreateService().SubscribeAsync(_user, "  "));
    }
}