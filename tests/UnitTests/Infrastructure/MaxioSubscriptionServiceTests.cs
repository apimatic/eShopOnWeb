using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscription;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioSubscriptionServiceTests
{
    private readonly IMaxioApiClient _client = Substitute.For<IMaxioApiClient>();
    private readonly MaxioSubscriptionService _service;

    public MaxioSubscriptionServiceTests()
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        });
        _service = new MaxioSubscriptionService(_client, options, NullLogger<MaxioSubscriptionService>.Instance);
    }

    [Fact]
    public async Task GetPlansAsync_MapsActiveProductsAndExcludesArchived()
    {
        _client.GetProductsForFamilyAsync("test-family", Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct>
            {
                new()
                {
                    Id = 1,
                    Handle = "pro",
                    Name = "Pro Plan",
                    PriceInCents = 29900,
                    Interval = 1,
                    IntervalUnit = "month",
                    RequireCreditCard = false
                },
                new()
                {
                    Id = 2,
                    Handle = "archived",
                    Name = "Archived Plan",
                    PriceInCents = 100,
                    ArchivedAt = DateTimeOffset.UtcNow
                }
            });

        var plans = await _service.GetPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal(1, plan.Id);
        Assert.Equal("pro", plan.Handle);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.Equal(299m, plan.Price);
        Assert.Equal(1, plan.Interval);
        Assert.Equal("month", plan.IntervalUnit);
    }

    [Fact]
    public async Task SubscribeAsync_CreatesCustomerAndSubscriptionWhenNoneExist()
    {
        var product = new MaxioProduct
        {
            Id = 10,
            Handle = "pro",
            Name = "Pro Plan",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month"
        };
        var customer = new MaxioCustomer { Id = 42, Reference = "eshop-user:user@example.com" };
        var subscription = new MaxioSubscription
        {
            Id = 99,
            State = "active",
            Reference = "eshop-user:user@example.com:plan:pro",
            ProductPriceInCents = 29900,
            CurrentPeriodEndsAt = new DateTimeOffset(2027, 1, 18, 0, 0, 0, TimeSpan.Zero),
            NextAssessmentAt = new DateTimeOffset(2027, 1, 18, 0, 0, 0, TimeSpan.Zero),
            Customer = customer,
            Product = product,
            Currency = "USD"
        };

        _client.GetProductsForFamilyAsync("test-family", Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { product });
        _client.GetCustomerByReferenceAsync("eshop-user:user@example.com", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);
        _client.CreateCustomerAsync(
                "eshop-user:user@example.com",
                "user@example.com",
                "user",
                "Customer",
                Arg.Any<CancellationToken>())
            .Returns(customer);
        _client.GetSubscriptionByReferenceAsync("eshop-user:user@example.com:plan:pro", Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null);
        _client.CreateSubscriptionAsync(
                "pro",
                42,
                "eshop-user:user@example.com:plan:pro",
                Arg.Any<CancellationToken>())
            .Returns(subscription);

        var result = await _service.SubscribeAsync("user@example.com", "pro");

        Assert.True(result.Created);
        Assert.Equal(99, result.Subscription.Id);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal("Pro Plan", result.Subscription.PlanName);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(subscription.CurrentPeriodEndsAt, result.Subscription.NextBillingDate);
        Assert.Equal(42, result.Subscription.CustomerId);
    }

    [Fact]
    public async Task SubscribeAsync_ReturnsExistingSubscriptionForDuplicateRequest()
    {
        var product = new MaxioProduct { Id = 10, Handle = "pro", Name = "Pro Plan", PriceInCents = 29900 };
        var customer = new MaxioCustomer { Id = 42 };
        var existing = new MaxioSubscription
        {
            Id = 77,
            State = "active",
            Reference = "eshop-user:user@example.com:plan:pro",
            ProductPriceInCents = 29900,
            Customer = customer,
            Product = product
        };

        _client.GetProductsForFamilyAsync("test-family", Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { product });
        _client.GetCustomerByReferenceAsync("eshop-user:user@example.com", Arg.Any<CancellationToken>())
            .Returns(customer);
        _client.GetSubscriptionByReferenceAsync("eshop-user:user@example.com:plan:pro", Arg.Any<CancellationToken>())
            .Returns(existing);

        var result = await _service.SubscribeAsync("user@example.com", "pro");

        Assert.False(result.Created);
        Assert.Equal(77, result.Subscription.Id);
        await _client.DidNotReceive().CreateSubscriptionAsync(
            Arg.Any<string>(),
            Arg.Any<int>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeAsync_RecoversFromConcurrentDuplicateSubscriptionCreation()
    {
        var product = new MaxioProduct { Id = 10, Handle = "pro", Name = "Pro Plan", PriceInCents = 29900 };
        var customer = new MaxioCustomer { Id = 42 };
        var existing = new MaxioSubscription
        {
            Id = 77,
            State = "active",
            Reference = "eshop-user:user@example.com:plan:pro",
            ProductPriceInCents = 29900,
            Customer = customer,
            Product = product
        };

        _client.GetProductsForFamilyAsync("test-family", Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct> { product });
        _client.GetCustomerByReferenceAsync("eshop-user:user@example.com", Arg.Any<CancellationToken>())
            .Returns(customer);
        _client.GetSubscriptionByReferenceAsync("eshop-user:user@example.com:plan:pro", Arg.Any<CancellationToken>())
            .Returns((MaxioSubscription?)null, existing);
        _client.CreateSubscriptionAsync(
                "pro",
                42,
                "eshop-user:user@example.com:plan:pro",
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new MaxioApiException(422, new[] { "Reference: must be unique - that value has been taken." }));

        var result = await _service.SubscribeAsync("user@example.com", "pro");

        Assert.False(result.Created);
        Assert.Equal(77, result.Subscription.Id);
    }

    [Fact]
    public async Task SubscribeAsync_ThrowsWhenPlanDoesNotExist()
    {
        _client.GetProductsForFamilyAsync("test-family", Arg.Any<CancellationToken>())
            .Returns(new List<MaxioProduct>());

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() =>
            _service.SubscribeAsync("user@example.com", "missing"));
    }

    [Fact]
    public async Task GetSubscriptionsAsync_ReturnsEmptyWhenCustomerDoesNotExist()
    {
        _client.GetCustomerByReferenceAsync("eshop-user:user@example.com", Arg.Any<CancellationToken>())
            .Returns((MaxioCustomer?)null);

        var subscriptions = await _service.GetSubscriptionsAsync("user@example.com");

        Assert.Empty(subscriptions);
        await _client.DidNotReceive().GetCustomerSubscriptionsAsync(Arg.Any<int>(), Arg.Any<CancellationToken>());
    }
}
