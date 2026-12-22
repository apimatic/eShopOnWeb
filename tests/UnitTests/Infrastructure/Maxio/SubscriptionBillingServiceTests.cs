using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class SubscriptionBillingServiceTests
{
    private const string UserId = "11111111-2222-3333-4444-555555555555";
    private const string UserName = "demouser@microsoft.com";
    private const string FamilyHandle = "eshop-subscribe";
    private const string PlanHandle = "eshop-pro";
    private const long PlanId = 7130995;
    private const long CustomerId = 100435332;

    private readonly IMaxioBillingClient _client = Substitute.For<IMaxioBillingClient>();
    private readonly SubscriptionBillingService _service;

    public SubscriptionBillingServiceTests()
    {
        var options = Options.Create(new MaxioOptions { ProductFamilyHandle = FamilyHandle, ApiKey = "test", Subdomain = "test" });
        _service = new SubscriptionBillingService(_client, options, NullLogger<SubscriptionBillingService>.Instance);
    }

    private void SetupExistingCustomer()
    {
        _client.FindCustomerByReferenceAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = CustomerId, Reference = UserId, Email = UserName }));
    }

    private static MaxioSubscription Subscription(string state, string handle = PlanHandle, long id = 95848861) => new MaxioSubscription
    {
        Id = id,
        State = state,
        Product = new MaxioProduct { Id = PlanId, Handle = handle, Name = "Pro Plan", PriceInCents = 29900 },
        Customer = new MaxioCustomer { Id = CustomerId, Reference = UserId },
        CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 23, 1, 22, 4, TimeSpan.FromHours(5)),
        ProductPriceInCents = 29900
    };

    [Fact]
    public async Task ListAvailablePlans_ExcludesArchivedPlansAndSortsByPrice()
    {
        _client.ListProductsAsync(FamilyHandle, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct>
            {
                new MaxioProduct { Id = 2, Handle = "b", Name = "B", PriceInCents = 2900 },
                new MaxioProduct { Id = 3, Handle = "c", Name = "C", PriceInCents = 100, ArchivedAt = DateTimeOffset.UtcNow },
                new MaxioProduct { Id = 1, Handle = "a", Name = "A", PriceInCents = 100 }
            });

        var plans = await _service.ListAvailablePlansAsync();

        Assert.Equal(new[] { "a", "b" }, plans.Select(p => p.Handle));
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerWithUserIdReferenceWhenNoneExists()
    {
        _client.FindCustomerByReferenceAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null));
        _client.GetProductByHandleAsync(PlanHandle, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioProduct?>(new MaxioProduct { Id = PlanId, Handle = PlanHandle }));
        _client.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateCustomerAsync(Arg.Any<NewMaxioCustomer>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var customer = call.Arg<NewMaxioCustomer>();
                Assert.Equal(UserId, customer.Reference);
                Assert.Equal(UserName, customer.Email);
                return Task.FromResult(new MaxioCustomer { Id = CustomerId, Reference = customer.Reference, Email = customer.Email });
            });
        _client.CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription("active")));

        var result = await _service.SubscribeAsync(UserId, UserName, PlanHandle, null);

        Assert.True(result.Created);
        await _client.Received(1).CreateCustomerAsync(Arg.Is<NewMaxioCustomer>(c => c.Reference == UserId && c.Email == UserName), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ReusesExistingCustomer_WithoutCreating()
    {
        SetupExistingCustomer();
        _client.GetProductByHandleAsync(PlanHandle, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioProduct?>(new MaxioProduct { Id = PlanId, Handle = PlanHandle }));
        _client.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription("active")));

        await _service.SubscribeAsync(UserId, UserName, PlanHandle, null);

        await _client.DidNotReceive().CreateCustomerAsync(Arg.Any<NewMaxioCustomer>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_RefetchesCustomer_WhenCreateLosesUniqueReferenceRace()
    {
        _client.FindCustomerByReferenceAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null), // first lookup: absent
                     Task.FromResult<MaxioCustomer?>(new MaxioCustomer { Id = CustomerId, Reference = UserId })); // re-lookup after 422
        _client.GetProductByHandleAsync(PlanHandle, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioProduct?>(new MaxioProduct { Id = PlanId, Handle = PlanHandle }));
        _client.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateCustomerAsync(Arg.Any<NewMaxioCustomer>(), Arg.Any<CancellationToken>())
            .Returns<Task<MaxioCustomer>>(_ => throw new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." }));
        _client.CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription("active")));

        var result = await _service.SubscribeAsync(UserId, UserName, PlanHandle, null);

        Assert.True(result.Created);
        await _client.Received(2).FindCustomerByReferenceAsync(UserId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_ReturnsExistingActiveSubscription_WithoutCreating()
    {
        SetupExistingCustomer();
        _client.GetProductByHandleAsync(PlanHandle, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioProduct?>(new MaxioProduct { Id = PlanId, Handle = PlanHandle }));
        _client.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription("active") });

        var result = await _service.SubscribeAsync(UserId, UserName, PlanHandle, null);

        Assert.False(result.Created);
        Assert.Equal(95848861, result.Subscription.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    [InlineData("failed_to_create")]
    [InlineData("trial_ended")]
    [InlineData("suspended")]
    public async Task Subscribe_AllowsNewSubscription_WhenExistingOneHasEndedState(string endedState)
    {
        SetupExistingCustomer();
        _client.GetProductByHandleAsync(PlanHandle, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioProduct?>(new MaxioProduct { Id = PlanId, Handle = PlanHandle }));
        _client.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription(endedState) });
        _client.CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription("active", id: 999)));

        var result = await _service.SubscribeAsync(UserId, UserName, PlanHandle, null);

        Assert.True(result.Created);
        Assert.Equal(999, result.Subscription.Id);
    }

    [Fact]
    public async Task Subscribe_MatchesSubscriptionByProductId_WhenHandleNotSpecified()
    {
        SetupExistingCustomer();
        _client.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription("trialing") });

        var result = await _service.SubscribeAsync(UserId, UserName, null, PlanId);

        Assert.False(result.Created);
        await _client.DidNotReceive().GetProductByHandleAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _client.DidNotReceive().CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Subscribe_Throws404_WhenPlanHandleIsUnknown()
    {
        _client.GetProductByHandleAsync("no-such-plan", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioProduct?>(null));

        var ex = await Assert.ThrowsAsync<MaxioApiException>(
            () => _service.SubscribeAsync(UserId, UserName, "no-such-plan", null));

        Assert.Equal(404, ex.StatusCode);
    }

    [Fact]
    public async Task Subscribe_SendsRemittanceCollectionAndUniquenessToken()
    {
        SetupExistingCustomer();
        _client.GetProductByHandleAsync(PlanHandle, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioProduct?>(new MaxioProduct { Id = PlanId, Handle = PlanHandle }));
        _client.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(Arg.Any<NewMaxioSubscription>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(Subscription("active")));

        await _service.SubscribeAsync(UserId, UserName, PlanHandle, null);

        await _client.Received(1).CreateSubscriptionAsync(Arg.Is<NewMaxioSubscription>(s =>
            s.PaymentCollectionMethod == "remittance" &&
            s.CustomerId == CustomerId &&
            s.ProductHandle == PlanHandle &&
            !string.IsNullOrWhiteSpace(s.UniquenessToken)), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListUserSubscriptions_ReturnsEmpty_WhenCustomerDoesNotExist()
    {
        _client.FindCustomerByReferenceAsync(UserId, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null));

        var subscriptions = await _service.ListUserSubscriptionsAsync(UserId);

        Assert.Empty(subscriptions);
        await _client.DidNotReceive().ListCustomerSubscriptionsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListUserSubscriptions_ReturnsAllStates()
    {
        SetupExistingCustomer();
        _client.ListCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { Subscription("active"), Subscription("canceled", id: 2) });

        var subscriptions = await _service.ListUserSubscriptionsAsync(UserId);

        Assert.Equal(2, subscriptions.Count);
    }
}