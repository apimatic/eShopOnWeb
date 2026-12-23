using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using NSubstitute;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public abstract class SubscriptionServiceTestBase
{
    protected const string UserName = "demouser@microsoft.com";
    protected const long CustomerId = 4242;

    protected static readonly SubscriptionPlan ProPlan = new()
    {
        Id = 1,
        Handle = "pro",
        Name = "Pro Plan",
        PriceInCents = 29900,
        Interval = 1,
        IntervalUnit = "month"
    };

    protected static readonly SubscriptionPlan BasicPlan = new()
    {
        Id = 2,
        Handle = "basic",
        Name = "Basic Plan",
        PriceInCents = 2900,
        Interval = 1,
        IntervalUnit = "month"
    };

    protected readonly ISubscriptionBillingGateway Gateway = Substitute.For<ISubscriptionBillingGateway>();
    protected readonly ISubscriberDirectory Directory = Substitute.For<ISubscriberDirectory>();
    protected readonly SubscriptionService Service;

    protected SubscriptionServiceTestBase()
    {
        Directory.FindByUserNameAsync(UserName).Returns(new Subscriber(UserName, UserName));
        Gateway.ListPlansAsync(default).ReturnsForAnyArgs(new[] { BasicPlan, ProPlan });

        Service = new SubscriptionService(Gateway, Directory, new KeyedAsyncLock(), Substitute.For<IAppLogger<SubscriptionService>>());
    }

    protected void GivenExistingCustomer(params CustomerSubscription[] subscriptions)
    {
        Gateway.FindCustomerByReferenceAsync(UserName, default).ReturnsForAnyArgs(new BillingCustomer(CustomerId, UserName));
        Gateway.ListCustomerSubscriptionsAsync(CustomerId, default).ReturnsForAnyArgs(subscriptions);
    }

    protected static CustomerSubscription Subscription(long id, string planHandle, string state, string? reference = null, int createdDaysAgo = 0)
    {
        return new CustomerSubscription
        {
            Id = id,
            State = state,
            Reference = reference,
            CustomerId = CustomerId,
            PlanHandle = planHandle,
            CreatedAt = new DateTimeOffset(2026, 1, 31, 0, 0, 0, TimeSpan.Zero).AddDays(-createdDaysAgo)
        };
    }
}
