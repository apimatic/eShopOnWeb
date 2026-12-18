using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.ApplicationCore.Services.SubscriptionServiceTests;

public class SubscribeTests
{
    private readonly IMaxioBillingClient _billingClient = Substitute.For<IMaxioBillingClient>();
    private readonly IRepository<SubscriptionRecord> _records = Substitute.For<IRepository<SubscriptionRecord>>();
    private readonly IAppLogger<SubscriptionService> _logger = Substitute.For<IAppLogger<SubscriptionService>>();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family"
    };
    private readonly SubscriptionUser _user = new()
    {
        Key = "user-1",
        Email = "shopper@example.com",
        FirstName = "Test",
        LastName = "Shopper"
    };

    private SubscriptionService CreateService() =>
        new(_billingClient, _records, _options, new SubscriptionConcurrencyGate(), _logger);

    private void SetupPlan()
    {
        _billingClient.GetPlansAsync("test-family", Arg.Any<CancellationToken>())
            .Returns(new List<SubscriptionPlan>
            {
                new()
                {
                    Id = 10,
                    Handle = "pro",
                    Name = "Pro",
                    PriceInCents = 29900,
                    Interval = 1,
                    IntervalUnit = "month"
                }
            });
    }

    [Fact]
    public async Task SubscribeReturnsExistingSubscriptionWithoutCreatingAnother()
    {
        SetupPlan();
        var existing = new BillingSubscription
        {
            Id = 42,
            State = "active",
            PriceInCents = 29900,
            Reference = "eshop-sub:user-1:pro",
            CustomerId = 7,
            ProductId = 10,
            ProductHandle = "pro",
            ProductName = "Pro"
        };

        _billingClient.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(existing);

        var service = CreateService();
        var result = await service.SubscribeAsync(_user, "pro");

        Assert.True(result.AlreadySubscribed);
        Assert.Equal(42, result.Subscription.Id);
        await _billingClient.DidNotReceive().CreateCustomerAsync(Arg.Any<CreateMaxioCustomerRequest>(), Arg.Any<CancellationToken>());
        await _billingClient.DidNotReceive().CreateSubscriptionAsync(Arg.Any<CreateMaxioSubscriptionRequest>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeCreatesCustomerAndSubscription()
    {
        SetupPlan();
        _billingClient.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((BillingSubscription?)null);
        _billingClient.GetCustomerByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((BillingCustomer?)null);
        _billingClient.CreateCustomerAsync(Arg.Any<CreateMaxioCustomerRequest>(), Arg.Any<CancellationToken>())
            .Returns(new BillingCustomer { Id = 7, Email = _user.Email, Reference = "eshop-user:user-1" });
        _billingClient.CreateSubscriptionAsync(Arg.Any<CreateMaxioSubscriptionRequest>(), Arg.Any<CancellationToken>())
            .Returns(new BillingSubscription
            {
                Id = 99,
                State = "active",
                PriceInCents = 29900,
                Reference = "eshop-sub:user-1:pro",
                CustomerId = 7,
                ProductId = 10,
                ProductHandle = "pro",
                ProductName = "Pro"
            });

        var service = CreateService();
        var result = await service.SubscribeAsync(_user, "pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal(99, result.Subscription.Id);
        await _billingClient.Received(1).CreateCustomerAsync(
            Arg.Is<CreateMaxioCustomerRequest>(request => request.Reference == "eshop-user:user-1"),
            Arg.Any<CancellationToken>());
        await _billingClient.Received(1).CreateSubscriptionAsync(
            Arg.Is<CreateMaxioSubscriptionRequest>(request => request.CustomerId == 7 && request.ProductHandle == "pro"),
            Arg.Any<CancellationToken>());
        await _records.Received(1).AddAsync(Arg.Any<SubscriptionRecord>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscribeRejectsPlanOutsideConfiguredFamily()
    {
        SetupPlan();
        var service = CreateService();

        await Assert.ThrowsAsync<BillingRequestException>(() => service.SubscribeAsync(_user, "unknown"));
    }

    [Fact]
    public void BaseUrlOverrideIsUsedVerbatimWithTrailingSlash()
    {
        var options = new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "ignored",
            ProductFamilyHandle = "test-family",
            BaseUrl = "https://billing-proxy.example.test/api"
        };

        Assert.Equal(new Uri("https://billing-proxy.example.test/api/"), options.GetBaseUri());
    }

    [Fact]
    public void BaseUrlDefaultsToChargifySubdomain()
    {
        Assert.Equal(new Uri("https://test-site.chargify.com/"), _options.GetBaseUri());
    }
}
