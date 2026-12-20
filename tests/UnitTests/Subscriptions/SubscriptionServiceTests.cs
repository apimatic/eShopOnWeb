using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public class SubscriptionServiceTests
{
    private static readonly MaxioProduct ProPlan = new()
    {
        Id = 7130997,
        Handle = "eshop-pro",
        Name = "Pro Plan",
        PriceInCents = 29900,
        Interval = 1,
        IntervalUnit = "month"
    };

    private static readonly SubscriptionShopper Shopper = new("user-1", "shopper@example.com", "shopper@example.com");

    [Fact]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnce()
    {
        var maxio = Substitute.For<IMaxioClient>();
        maxio.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new[] { ProPlan });
        maxio.FindCustomerByReferenceAsync("eshop:user-1", Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<MaxioCustomer?>(null));
        maxio.CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(NewCustomer());
        maxio.ListSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<MaxioSubscription>());
        maxio.CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(NewSubscription());

        var service = new SubscriptionService(maxio, NullLogger<SubscriptionService>.Instance);
        var result = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.True(result.Created);
        Assert.Equal(95816419, result.Subscription.Id);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal("2027-01-21T01:20:53+05:00", result.Subscription.NextBillingAt);
        await maxio.Received(1).CreateCustomerAsync("eshop:user-1", "shopper@example.com", "shopper", "Shopper",
            Arg.Any<string>(), Arg.Any<CancellationToken>());
        await maxio.Received(1).CreateSubscriptionAsync(42, "eshop-pro",
            "eshop:user-1:eshop-pro", Arg.Is<string>(token => token.StartsWith("eshop-", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RepeatSubscribeReturnsExistingSubscriptionWithoutCreatingAnother()
    {
        var maxio = Substitute.For<IMaxioClient>();
        maxio.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new[] { ProPlan });
        maxio.FindCustomerByReferenceAsync("eshop:user-1", Arg.Any<CancellationToken>())
            .Returns(NewCustomer());
        maxio.ListSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new[] { NewSubscription() });

        var service = new SubscriptionService(maxio, NullLogger<SubscriptionService>.Instance);
        var result = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.False(result.Created);
        Assert.Equal(95816419, result.Subscription.Id);
        await maxio.DidNotReceive().CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await maxio.DidNotReceive().CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownPlanIsRejectedBeforeCallingMaxioWriteEndpoints()
    {
        var maxio = Substitute.For<IMaxioClient>();
        maxio.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new[] { ProPlan });

        var service = new SubscriptionService(maxio, NullLogger<SubscriptionService>.Instance);

        await Assert.ThrowsAsync<PlanNotFoundException>(() =>
            service.SubscribeAsync(Shopper, "not-a-plan", CancellationToken.None));
        await maxio.DidNotReceive().CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DuplicateSubmissionReconcilesAgainstMaxio()
    {
        var maxio = Substitute.For<IMaxioClient>();
        maxio.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new[] { ProPlan });
        maxio.FindCustomerByReferenceAsync("eshop:user-1", Arg.Any<CancellationToken>())
            .Returns(NewCustomer());
        maxio.ListSubscriptionsAsync(42, Arg.Any<CancellationToken>())
            .Returns(new[] { NewSubscription() });
        maxio.CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<MaxioSubscription>(new MaxioDuplicateSubmissionException()));

        var service = new SubscriptionService(maxio, NullLogger<SubscriptionService>.Instance);
        var result = await service.SubscribeAsync(Shopper, "eshop-pro", CancellationToken.None);

        Assert.False(result.Created);
        Assert.Equal(95816419, result.Subscription.Id);
    }

    private static MaxioCustomer NewCustomer() => new()
    {
        Id = 42,
        Reference = "eshop:user-1",
        Email = "shopper@example.com"
    };

    private static MaxioSubscription NewSubscription() => new()
    {
        Id = 95816419,
        State = "active",
        Reference = "eshop:user-1:eshop-pro",
        Product = ProPlan,
        ProductPriceInCents = 29900,
        NextAssessmentAt = "2027-01-21T01:20:53+05:00",
        Customer = NewCustomer()
    };
}
