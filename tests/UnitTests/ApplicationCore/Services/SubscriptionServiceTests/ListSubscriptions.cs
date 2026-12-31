using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using NSubstitute.ReturnsExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class ListSubscriptions
{
    private const string USER = "shopper@example.com";
    private readonly IBillingGateway _billing = Substitute.For<IBillingGateway>();
    private readonly SubscriptionService _service;

    public ListSubscriptions()
    {
        var subscribers = Substitute.For<ISubscriberDirectory>();
        subscribers.FindByUserNameAsync(USER).Returns(new Subscriber(USER, USER));
        _service = new SubscriptionService(_billing, subscribers, Substitute.For<IAppLogger<SubscriptionService>>());
    }

    [Fact]
    public async Task IsEmptyForUserWithoutBillingCustomer()
    {
        _billing.FindCustomerIdAsync(default!, default).ReturnsNullForAnyArgs();

        Assert.Empty(await _service.ListSubscriptionsAsync(USER));
    }

    [Fact]
    public async Task PutsCurrentSubscriptionsFirstThenNewest()
    {
        static Subscription Sub(long id, string state, int day)
            => new() { Id = id, State = state, CreatedAt = new DateTimeOffset(2026, 1, day, 0, 0, 0, TimeSpan.Zero) };
        _billing.FindCustomerIdAsync(default!, default).ReturnsForAnyArgs(1L);
        _billing.ListSubscriptionsAsync(default, default).ReturnsForAnyArgs(
            new[] { Sub(1, "canceled", 9), Sub(2, "active", 1), Sub(3, "active", 2) });

        Assert.Equal(new long[] { 3, 2, 1 }, (await _service.ListSubscriptionsAsync(USER)).Select(s => s.Id));
    }

    [Theory]
    [InlineData("active", false, true)]
    [InlineData("active", true, false)]
    [InlineData("canceled", false, false)]
    public void HasNextBillingDateOnlyWhenItWillBill(string state, bool cancelAtEndOfPeriod, bool expected)
    {
        var subscription = new Subscription { Id = 1, State = state, CancelAtEndOfPeriod = cancelAtEndOfPeriod, NextAssessmentAt = DateTimeOffset.UtcNow };

        Assert.Equal(expected, subscription.NextBillingDate.HasValue);
    }

    [Fact]
    public void CustomerReferenceIgnoresUserNameCaseAndHidesIt()
    {
        var reference = BillingReferences.ForCustomer(USER);

        Assert.Equal(reference, BillingReferences.ForCustomer("Shopper@Example.com"));
        Assert.NotEqual(reference, BillingReferences.ForCustomer("other@example.com"));
        Assert.DoesNotContain("shopper", reference);
    }
}
