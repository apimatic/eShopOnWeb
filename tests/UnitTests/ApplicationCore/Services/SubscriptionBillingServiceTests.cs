using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionBillingServiceTests;

public class SubscribeAsync
{
    private const string UserName = "demouser@microsoft.com";
    private const string PlanHandle = "pro-plan";
    private const long CustomerId = 1001;

    private readonly IMaxioBillingClient _client = Substitute.For<IMaxioBillingClient>();
    private readonly SubscriptionBillingService _service;

    private static readonly SubscriptionPlan ProPlan = new()
    {
        Id = 1001,
        Name = "Pro Plan",
        Handle = "pro-plan",
        PriceInCents = 29900,
        Interval = 1,
        IntervalUnit = "month"
    };

    private static CustomerSubscription Subscription(string state) => new()
    {
        Id = 95842947,
        State = state,
        Reference = SubscriptionBillingService.SubscriptionReference(UserName, PlanHandle),
        CustomerId = CustomerId,
        PlanId = ProPlan.Id,
        PlanHandle = ProPlan.Handle,
        PlanName = ProPlan.Name,
        PriceInCents = ProPlan.PriceInCents,
        Currency = "USD",
        NextBillingDate = DateTimeOffset.UtcNow.AddDays(30)
    };

    public SubscribeAsync()
    {
        _service = new SubscriptionBillingService(_client);

        _client.GetPlansAsync(Arg.Any<CancellationToken>()).Returns(new List<SubscriptionPlan> { ProPlan });
        _client.EnsureCustomerAsync(
                SubscriptionBillingService.CustomerReference(UserName),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomer { Id = CustomerId, Reference = SubscriptionBillingService.CustomerReference(UserName) });
        _client.GetCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<CustomerSubscription>());
    }

    [Fact]
    public async Task WhenUserHasNoEnrollment_CreatesCustomerAndSubscription()
    {
        _client.CreateSubscriptionAsync(CustomerId, PlanHandle,
                SubscriptionBillingService.SubscriptionReference(UserName, PlanHandle),
                Arg.Any<CancellationToken>())
            .Returns(Subscription("active"));

        var result = await _service.SubscribeAsync(UserName, PlanHandle);

        Assert.False(result.AlreadyEnrolled);
        Assert.Equal("active", result.Subscription.State);
        await _client.Received(1).EnsureCustomerAsync(
            SubscriptionBillingService.CustomerReference(UserName),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await _client.Received(1).CreateSubscriptionAsync(
            CustomerId, PlanHandle,
            SubscriptionBillingService.SubscriptionReference(UserName, PlanHandle),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenUserAlreadyHasLiveSubscription_ReturnsItWithoutCreating()
    {
        var existing = Subscription("active");
        _client.GetCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<CustomerSubscription> { existing });

        var result = await _service.SubscribeAsync(UserName, PlanHandle);

        Assert.True(result.AlreadyEnrolled);
        Assert.Equal(existing.Id, result.Subscription.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenExistingSubscriptionIsCanceled_CreatesNewSubscription()
    {
        var canceled = Subscription("canceled");
        _client.GetCustomerSubscriptionsAsync(CustomerId, Arg.Any<CancellationToken>())
            .Returns(new List<CustomerSubscription> { canceled });
        _client.CreateSubscriptionAsync(CustomerId, PlanHandle,
                SubscriptionBillingService.SubscriptionReference(UserName, PlanHandle),
                Arg.Any<CancellationToken>())
            .Returns(Subscription("active"));

        var result = await _service.SubscribeAsync(UserName, PlanHandle);

        Assert.False(result.AlreadyEnrolled);
        Assert.Equal("active", result.Subscription.State);
        await _client.Received(1).CreateSubscriptionAsync(
            CustomerId, PlanHandle,
            SubscriptionBillingService.SubscriptionReference(UserName, PlanHandle),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenSubscriptionReferenceAlreadyTaken_RecoversByReadingItBack()
    {
        var raced = Subscription("active");
        _client.CreateSubscriptionAsync(CustomerId, PlanHandle,
                SubscriptionBillingService.SubscriptionReference(UserName, PlanHandle),
                Arg.Any<CancellationToken>())
            .Returns<Task<CustomerSubscription>>(_ =>
                throw new SubscriptionAlreadyExistsException(SubscriptionBillingService.SubscriptionReference(UserName, PlanHandle)));
        _client.FindSubscriptionByReferenceAsync(
                SubscriptionBillingService.SubscriptionReference(UserName, PlanHandle),
                Arg.Any<CancellationToken>())
            .Returns(raced);

        var result = await _service.SubscribeAsync(UserName, PlanHandle);

        Assert.True(result.AlreadyEnrolled);
        Assert.Equal(raced.Id, result.Subscription.Id);
    }

    [Fact]
    public async Task WhenPlanUnknown_ThrowsPlanNotFoundAndTouchesNoCustomer()
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => _service.SubscribeAsync(UserName, "no-such-plan"));

        await _client.DidNotReceive().EnsureCustomerAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenUserNameMissing_Throws()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _service.SubscribeAsync(" ", PlanHandle));
    }
}

public class GetMySubscriptionsAsync
{
    private const string UserName = "demouser@microsoft.com";

    private readonly IMaxioBillingClient _client = Substitute.For<IMaxioBillingClient>();
    private readonly SubscriptionBillingService _service;

    public GetMySubscriptionsAsync()
    {
        _service = new SubscriptionBillingService(_client);
    }

    [Fact]
    public async Task WhenNoCustomerExists_ReturnsEmptyList()
    {
        _client.FindCustomerByReferenceAsync(
                SubscriptionBillingService.CustomerReference(UserName),
                Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        var result = await _service.GetMySubscriptionsAsync(UserName);

        Assert.Empty(result);
        await _client.DidNotReceive().GetCustomerSubscriptionsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WhenCustomerExists_ReturnsTheirSubscriptions()
    {
        var customer = new MaxioCustomer { Id = 42, Reference = SubscriptionBillingService.CustomerReference(UserName) };
        var subscriptions = new List<CustomerSubscription>
        {
            new() { Id = 1, State = "active", PlanHandle = "pro-plan", CustomerId = 42 }
        };

        _client.FindCustomerByReferenceAsync(
                SubscriptionBillingService.CustomerReference(UserName),
                Arg.Any<CancellationToken>())
            .Returns(customer);
        _client.GetCustomerSubscriptionsAsync(42, Arg.Any<CancellationToken>()).Returns(subscriptions);

        var result = await _service.GetMySubscriptionsAsync(UserName);

        Assert.Single(result);
        Assert.Equal("pro-plan", result[0].PlanHandle);
    }
}

public class ReferenceDerivation
{
    [Fact]
    public void CustomerReference_IsDeterministicAndCaseInsensitive()
    {
        Assert.Equal(
            SubscriptionBillingService.CustomerReference("DemoUser@Microsoft.com"),
            SubscriptionBillingService.CustomerReference("demouser@microsoft.com"));
    }

    [Fact]
    public void SubscriptionReference_IsScopedToUserAndPlan()
    {
        var reference = SubscriptionBillingService.SubscriptionReference("demouser@microsoft.com", "pro-plan");

        Assert.NotEqual(reference, SubscriptionBillingService.SubscriptionReference("demouser@microsoft.com", "basic"));
        Assert.NotEqual(reference, SubscriptionBillingService.SubscriptionReference("other@microsoft.com", "pro-plan"));
    }

    [Fact]
    public void EmailFor_UsesAccountNameWhenItIsAlreadyAnEmail()
    {
        Assert.Equal("demouser@microsoft.com", SubscriptionBillingService.EmailFor("demouser@microsoft.com"));
    }
}