using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.SubscriptionEndpoints;

public class SubscriptionServiceTests
{
    private const string UserName = "demouser@microsoft.com";
    private const string PlanHandle = "eshop-pro";
    private const string CustomerReference = "eshop-user:demouser@microsoft.com";
    private const string SubscriptionReference = "eshop-subscription:demouser@microsoft.com:eshop-pro";

    private readonly IMaxioClient _client = Substitute.For<IMaxioClient>();

    [Fact]
    public async Task GetPlansAsync_MapsActivePlansOnly()
    {
        var products = new List<MaxioProduct>
        {
            new()
            {
                Id = 1,
                Handle = PlanHandle,
                Name = "Pro Plan",
                Description = "Pro",
                PriceInCents = 29900,
                Interval = 1,
                IntervalUnit = "month",
                RequireCreditCard = false
            },
            new()
            {
                Id = 2,
                Handle = "archived-plan",
                Name = "Archived",
                PriceInCents = 100,
                ArchivedAt = DateTimeOffset.UtcNow
            }
        };
        _client.ListFamilyProductsAsync("eshop-subscribe", Arg.Any<CancellationToken>()).Returns(products);

        var plans = await CreateService().GetPlansAsync(CancellationToken.None);

        Assert.Single(plans);
        Assert.Equal(PlanHandle, plans[0].Handle);
        Assert.Equal(299m, plans[0].Price);
        Assert.Equal(29900, plans[0].PriceInCents);
        Assert.False(plans[0].RequiresPaymentMethod);
        await _client.Received(1).ListFamilyProductsAsync("eshop-subscribe", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_UsesStableReferencesAndCreatesOnce()
    {
        var customer = new MaxioCustomer { Id = 101, Reference = CustomerReference };
        var created = Subscription(202, "active");

        _client.ListFamilyProductsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(PlanHandle, "Pro Plan", 29900) });
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns((MaxioCustomer?)null);
        _client.CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(customer);
        _client.FindSubscriptionByReferenceAsync(SubscriptionReference, Arg.Any<CancellationToken>()).Returns((MaxioSubscription?)null);
        _client.ListCustomerSubscriptionsAsync(101, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>());
        _client.CreateSubscriptionAsync(101, PlanHandle, SubscriptionReference, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(created);

        var result = await CreateService().SubscribeAsync(UserName, PlanHandle, CancellationToken.None);

        Assert.True(result.CreatedNow);
        Assert.Equal(202, result.Subscription.MaxioSubscriptionId);
        Assert.Equal(299m, result.Subscription.Price);
        await _client.Received(1).CreateCustomerAsync(
            CustomerReference,
            "demouser@microsoft.com",
            "demouser",
            "Shopper",
            Arg.Is<string>(token => token.Length == 36),
            Arg.Any<CancellationToken>());
        await _client.Received(1).CreateSubscriptionAsync(
            101,
            PlanHandle,
            SubscriptionReference,
            Arg.Is<string>(token => token.Length == 36),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscriptionWithoutCreating()
    {
        var customer = new MaxioCustomer { Id = 101, Reference = CustomerReference };
        var existing = Subscription(202, "active");

        _client.ListFamilyProductsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(PlanHandle, "Pro Plan", 29900) });
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns(customer);
        _client.FindSubscriptionByReferenceAsync(SubscriptionReference, Arg.Any<CancellationToken>()).Returns(existing);

        var result = await CreateService().SubscribeAsync(UserName, PlanHandle, CancellationToken.None);

        Assert.False(result.CreatedNow);
        Assert.Equal(202, result.Subscription.Id);
        await _client.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!, default!, default!, default!, default);
        await _client.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default, default!, default!, default!, default);
    }

    [Fact]
    public async Task SubscribeAsync_RecoversWhenCustomerReferenceWasTaken()
    {
        var customer = new MaxioCustomer { Id = 101, Reference = CustomerReference };
        var existing = Subscription(202, "active");
        var duplicateError = new MaxioApiException(
            422,
            "duplicate",
            new[] { "Reference: must be unique - that value has been taken." });

        _client.ListFamilyProductsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(PlanHandle, "Pro Plan", 29900) });
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<MaxioCustomer?>(null), _ => Task.FromResult<MaxioCustomer?>(customer), _ => Task.FromResult<MaxioCustomer?>(customer));
        _client.CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<MaxioCustomer>(duplicateError));
        _client.FindSubscriptionByReferenceAsync(SubscriptionReference, Arg.Any<CancellationToken>()).Returns(existing);

        var result = await CreateService().SubscribeAsync(UserName, PlanHandle, CancellationToken.None);

        Assert.False(result.CreatedNow);
        Assert.Equal(202, result.Subscription.Id);
    }

    [Fact]
    public async Task SubscribeAsync_RecoversFromSpentUniquenessToken()
    {
        var customer = new MaxioCustomer { Id = 101, Reference = CustomerReference };
        var existing = Subscription(202, "active");

        _client.ListFamilyProductsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { Plan(PlanHandle, "Pro Plan", 29900) });
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns(customer);
        _client.FindSubscriptionByReferenceAsync(SubscriptionReference, Arg.Any<CancellationToken>()).Returns((MaxioSubscription?)null);
        _client.ListCustomerSubscriptionsAsync(101, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription> { existing });
        _client.CreateSubscriptionAsync(101, PlanHandle, SubscriptionReference, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<MaxioSubscription>(new MaxioDuplicateSubmissionException()));

        var result = await CreateService().SubscribeAsync(UserName, PlanHandle, CancellationToken.None);

        Assert.False(result.CreatedNow);
        Assert.Equal(202, result.Subscription.Id);
    }

    [Fact]
    public async Task GetMySubscriptionsAsync_ReturnsEmptyWhenNoCustomerExists()
    {
        _client.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>()).Returns((MaxioCustomer?)null);

        var subscriptions = await CreateService().GetMySubscriptionsAsync(UserName, CancellationToken.None);

        Assert.Empty(subscriptions);
    }

    [Theory]
    [InlineData("https://custom.example.com/api/", "cp-exp-1", "US", "https://custom.example.com/api/")]
    [InlineData(null, "cp-exp-1", "US", "https://cp-exp-1.chargify.com")]
    [InlineData(null, "cp-exp-1", "EU", "https://cp-exp-1.ebilling.maxio.com")]
    public void ResolveBaseUrl_UsesOverrideOtherwiseDerivesFromEnvironment(string? overrideUrl, string subdomain, string environment, string expected)
    {
        Assert.Equal(expected, MaxioSettings.ResolveBaseUrl(overrideUrl, subdomain, environment));
    }

    private SubscriptionService CreateService() => new(
        _client,
        new SubscriptionIdempotencyLock(),
        Options.Create(new MaxioSettings { ProductFamilyHandle = "eshop-subscribe" }));

    private static MaxioProduct Plan(string handle, string name, long priceInCents) => new()
    {
        Id = 1,
        Handle = handle,
        Name = name,
        PriceInCents = priceInCents,
        Interval = 1,
        IntervalUnit = "month",
        RequireCreditCard = false
    };

    private static MaxioSubscription Subscription(int id, string state) => new()
    {
        Id = id,
        State = state,
        Reference = SubscriptionReference,
        ProductPriceInCents = 29900,
        CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 21, 3, 45, 26, TimeSpan.FromHours(5)),
        Product = Plan(PlanHandle, "Pro Plan", 29900),
        Customer = new MaxioCustomer { Id = 101, Reference = CustomerReference }
    };
}
