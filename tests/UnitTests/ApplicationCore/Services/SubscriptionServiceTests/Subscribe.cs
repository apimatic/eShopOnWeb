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

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class Subscribe
{
    private readonly IMaxioBillingService _maxio = Substitute.For<IMaxioBillingService>();
    private readonly SubscriptionUser _user = new("user-1", "shopper@example.com");
    private readonly MaxioPlan _plan = new(
        1,
        "eshop-pro",
        "Pro Plan",
        "Pro plan",
        29900,
        1,
        "month",
        false,
        null);

    public Subscribe()
    {
        _maxio.GetPlansAsync(Arg.Any<CancellationToken>())
            .Returns(new List<MaxioPlan> { _plan });
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionWhenNoneExist()
    {
        var customer = new MaxioCustomer(10, "eshop:user-1", "shopper", "Customer", "shopper@example.com");
        var subscription = new MaxioSubscription(
            20,
            "eshop:user-1:eshop-pro",
            "active",
            "remittance",
            29900,
            1,
            "month",
            DateTimeOffset.UtcNow.AddMonths(1),
            DateTimeOffset.UtcNow.AddMonths(1),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            10,
            "eshop-pro",
            "Pro Plan",
            "USD");

        _maxio.GetCustomerByReferenceAsync("eshop:user-1", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        _maxio.CreateCustomerAsync(
                Arg.Is<MaxioCreateCustomerRequest>(r =>
                    r.Reference == "eshop:user-1" &&
                    r.Email == "shopper@example.com" &&
                    r.FirstName == "shopper" &&
                    r.LastName == "Customer"),
                Arg.Any<CancellationToken>())
            .Returns(customer);
        _maxio.FindSubscriptionByReferenceAsync("eshop:user-1:eshop-pro", Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);
        _maxio.GetCustomerSubscriptionsAsync(10, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription>());
        _maxio.CreateSubscriptionAsync(
                Arg.Is<MaxioCreateSubscriptionRequest>(r =>
                    r.CustomerId == 10 &&
                    r.ProductHandle == "eshop-pro" &&
                    r.Reference == "eshop:user-1:eshop-pro" &&
                    r.PaymentCollectionMethod == "remittance"),
                Arg.Any<CancellationToken>())
            .Returns(subscription);

        var service = new SubscriptionService(_maxio);
        var result = await service.SubscribeAsync(_user, "ESHOP-PRO");

        Assert.True(result.Created);
        Assert.Equal(20, result.Subscription.Id);
        Assert.Equal(10, result.Customer.Id);
        await _maxio.Received(1).CreateSubscriptionAsync(
            Arg.Any<MaxioCreateSubscriptionRequest>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ReturnsExistingActiveSubscriptionWithoutCreatingAnother()
    {
        var customer = new MaxioCustomer(10, "eshop:user-1", "shopper", "Customer", "shopper@example.com");
        var existing = new MaxioSubscription(
            20,
            "eshop:user-1:eshop-pro",
            "active",
            "remittance",
            29900,
            1,
            "month",
            DateTimeOffset.UtcNow.AddMonths(1),
            DateTimeOffset.UtcNow.AddMonths(1),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            10,
            "eshop-pro",
            "Pro Plan",
            "USD");

        _maxio.GetCustomerByReferenceAsync("eshop:user-1", Arg.Any<CancellationToken>())
            .Returns(customer);
        _maxio.FindSubscriptionByReferenceAsync("eshop:user-1:eshop-pro", Arg.Any<CancellationToken>())
            .Returns(existing);

        var service = new SubscriptionService(_maxio);
        var result = await service.SubscribeAsync(_user, "eshop-pro");

        Assert.False(result.Created);
        Assert.Equal(20, result.Subscription.Id);
        await _maxio.DidNotReceive().CreateSubscriptionAsync(
            Arg.Any<MaxioCreateSubscriptionRequest>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UsesNextReferenceGenerationWhenPreviousSubscriptionIsCanceled()
    {
        var customer = new MaxioCustomer(10, "eshop:user-1", "shopper", "Customer", "shopper@example.com");
        var canceled = new MaxioSubscription(
            20,
            "eshop:user-1:eshop-pro",
            "canceled",
            "remittance",
            29900,
            1,
            "month",
            null,
            null,
            DateTimeOffset.UtcNow.AddMonths(-1),
            null,
            10,
            "eshop-pro",
            "Pro Plan",
            "USD");
        var created = canceled with
        {
            Id = 21,
            State = "active",
            Reference = "eshop:user-1:eshop-pro:1",
            NextBillingDate = DateTimeOffset.UtcNow.AddMonths(1),
            CurrentPeriodEndsAt = DateTimeOffset.UtcNow.AddMonths(1)
        };

        _maxio.GetCustomerByReferenceAsync("eshop:user-1", Arg.Any<CancellationToken>())
            .Returns(customer);
        _maxio.FindSubscriptionByReferenceAsync("eshop:user-1:eshop-pro", Arg.Any<CancellationToken>())
            .Returns(canceled);
        _maxio.GetCustomerSubscriptionsAsync(10, Arg.Any<CancellationToken>())
            .Returns(new List<MaxioSubscription> { canceled });
        _maxio.CreateSubscriptionAsync(
                Arg.Is<MaxioCreateSubscriptionRequest>(r => r.Reference == "eshop:user-1:eshop-pro:1"),
                Arg.Any<CancellationToken>())
            .Returns(created);

        var service = new SubscriptionService(_maxio);
        var result = await service.SubscribeAsync(_user, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(21, result.Subscription.Id);
    }

    [Fact]
    public async Task ThrowsWhenPlanIsNotInConfiguredFamily()
    {
        var service = new SubscriptionService(_maxio);

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => service.SubscribeAsync(_user, "does-not-exist"));
    }

    [Fact]
    public async Task ReturnsEmptySubscriptionsWhenCustomerDoesNotExist()
    {
        _maxio.GetCustomerByReferenceAsync("eshop:user-1", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        var service = new SubscriptionService(_maxio);
        var result = await service.GetMySubscriptionsAsync(_user);

        Assert.Null(result.Customer);
        Assert.Empty(result.Subscriptions);
    }
}
