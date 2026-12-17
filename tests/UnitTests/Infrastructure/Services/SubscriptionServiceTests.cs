using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Services;

public class SubscriptionServiceTests
{
    private const string CustomerReference = "eshop:demouser@microsoft.com";

    private readonly IMaxioBillingClient _maxioClient = Substitute.For<IMaxioBillingClient>();
    private readonly SubscriptionService _service;
    private readonly BillingCustomer _customer = new(CustomerReference, "demouser@microsoft.com", "demouser", "Customer");
    private readonly SubscriptionPlan _plan = new("eshop-pro", "Pro Plan", "Pro", 29900, 299m, 1, "month", "pp-handle");

    public SubscriptionServiceTests()
    {
        _service = new SubscriptionService(
            _maxioClient,
            new SubscriptionLockProvider(),
            NullLogger<SubscriptionService>.Instance);
    }

    [Fact]
    public async Task ReturnsExistingActiveSubscriptionWithoutCreatingAnother()
    {
        var existing = CreateSubscription(99, "eshop-pro", "active");
        _maxioClient.GetPlansAsync(Arg.Any<CancellationToken>()).Returns(new[] { _plan });
        _maxioClient.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomerInfo(10, CustomerReference, _customer.Email, "demouser", "Customer"));
        _maxioClient.ListCustomerSubscriptionsAsync(10, Arg.Any<CancellationToken>())
            .Returns(new[] { existing });

        var result = await _service.SubscribeAsync(_customer, "eshop-pro");

        Assert.Equal(99, result.Id);
        await _maxioClient.DidNotReceive().CreateCustomerAsync(Arg.Any<BillingCustomer>(), Arg.Any<CancellationToken>());
        await _maxioClient.DidNotReceive().CreateSubscriptionAsync(
            Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreatesCustomerAndSubscriptionWhenNoneExist()
    {
        var created = CreateSubscription(55, "eshop-pro", "active");
        _maxioClient.GetPlansAsync(Arg.Any<CancellationToken>()).Returns(new[] { _plan });
        _maxioClient.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomerInfo?)null);
        _maxioClient.CreateCustomerAsync(_customer, Arg.Any<CancellationToken>())
            .Returns(new MaxioCustomerInfo(10, CustomerReference, _customer.Email, "demouser", "Customer"));
        _maxioClient.ListCustomerSubscriptionsAsync(10, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SubscriptionInfo>());
        _maxioClient.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((SubscriptionInfo?)null);
        _maxioClient.CreateSubscriptionAsync(10, "eshop-pro", "eshop:demouser@microsoft.com:eshop-pro", Arg.Any<CancellationToken>())
            .Returns(created);

        var result = await _service.SubscribeAsync(_customer, "eshop-pro");

        Assert.Equal(55, result.Id);
        await _maxioClient.Received(1).CreateCustomerAsync(_customer, Arg.Any<CancellationToken>());
        await _maxioClient.Received(1).CreateSubscriptionAsync(
            10, "eshop-pro", "eshop:demouser@microsoft.com:eshop-pro", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RecoversFromDuplicateCustomerReferenceResponse()
    {
        var created = CreateSubscription(55, "eshop-pro", "active");
        var existingCustomer = new MaxioCustomerInfo(10, CustomerReference, _customer.Email, "demouser", "Customer");
        _maxioClient.GetPlansAsync(Arg.Any<CancellationToken>()).Returns(new[] { _plan });
        _maxioClient.FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>())
            .Returns((MaxioCustomerInfo?)null, existingCustomer);
        _maxioClient.CreateCustomerAsync(_customer, Arg.Any<CancellationToken>())
            .Returns<Task<MaxioCustomerInfo>>(_ => throw new MaxioApiException(
                HttpStatusCode.UnprocessableEntity,
                new[] { "Reference: must be unique - that value has been taken." },
                null,
                "/customers.json"));
        _maxioClient.ListCustomerSubscriptionsAsync(10, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<SubscriptionInfo>());
        _maxioClient.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((SubscriptionInfo?)null);
        _maxioClient.CreateSubscriptionAsync(10, "eshop-pro", "eshop:demouser@microsoft.com:eshop-pro", Arg.Any<CancellationToken>())
            .Returns(created);

        var result = await _service.SubscribeAsync(_customer, "eshop-pro");

        Assert.Equal(55, result.Id);
        await _maxioClient.Received(2).FindCustomerByReferenceAsync(CustomerReference, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ThrowsWhenPlanDoesNotExist()
    {
        _maxioClient.GetPlansAsync(Arg.Any<CancellationToken>()).Returns(new[] { _plan });

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() =>
            _service.SubscribeAsync(_customer, "missing-plan"));
    }

    private static SubscriptionInfo CreateSubscription(long id, string planHandle, string state)
    {
        return new SubscriptionInfo(
            id,
            "ref",
            state,
            planHandle,
            "Plan",
            29900,
            299m,
            1,
            "month",
            DateTimeOffset.UtcNow.AddMonths(1),
            DateTimeOffset.UtcNow.AddMonths(1),
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            null,
            10,
            "remittance");
    }
}
