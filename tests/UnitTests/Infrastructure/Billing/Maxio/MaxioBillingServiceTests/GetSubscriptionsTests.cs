using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio.MaxioBillingServiceTests;

public class GetSubscriptionsTests
{
    private readonly IMaxioClient _client = Substitute.For<IMaxioClient>();
    private readonly MaxioUserProfile _user = new("user-id-1", "demouser@microsoft.com", "demouser@microsoft.com", "Demouser", "Demouser");

    private MaxioBillingService CreateService() => new(
        _client,
        Options.Create(new MaxioOptions { ApiKey = "test-key", Subdomain = "test-site", ProductFamilyHandle = "test-family" }),
        new MemoryCache(new MemoryCacheOptions()),
        NullLogger<MaxioBillingService>.Instance);

    [Fact]
    public async Task UnknownCustomerYieldsEmptyList()
    {
        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>()).Returns((MaxioCustomer?)null);

        var result = await CreateService().GetSubscriptionsAsync(_user);

        Assert.Empty(result);
        await _client.DidNotReceive().ListCustomerSubscriptionsAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SubscriptionsAreMappedAndSortedNewestFirst()
    {
        _client.FindCustomerByReferenceAsync("eshop-user-id-1", Arg.Any<CancellationToken>()).Returns(new MaxioCustomer { Id = 100 });
        _client.ListCustomerSubscriptionsAsync(100, Arg.Any<CancellationToken>()).Returns(new List<MaxioSubscription>
        {
            new()
            {
                Id = 1,
                State = "canceled",
                Customer = new MaxioCustomer { Id = 100 },
                Product = new MaxioProduct { Id = 7, Handle = "basic-plan", Name = "Basic Plan", PriceInCents = 2900 },
                CreatedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
            new()
            {
                Id = 2,
                State = "active",
                Customer = new MaxioCustomer { Id = 100 },
                Product = new MaxioProduct { Id = 8, Handle = "eshop-pro", Name = "Pro Plan", PriceInCents = 29900 },
                CreatedAt = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
                NextAssessmentAt = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero),
            },
        });

        var result = await CreateService().GetSubscriptionsAsync(_user);

        Assert.Equal(new long[] { 2, 1 }, new[] { result[0].Id, result[1].Id });
        Assert.Equal("eshop-pro", result[0].Plan?.Handle);
        Assert.Equal(29900, result[0].Plan?.PriceInCents);
        Assert.NotNull(result[0].NextAssessmentAt);
    }
}