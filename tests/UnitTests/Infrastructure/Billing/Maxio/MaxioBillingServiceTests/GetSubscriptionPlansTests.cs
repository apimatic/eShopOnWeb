using System;
using System.Collections.Generic;
using System.Linq;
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

public class GetSubscriptionPlansTests
{
    private readonly IMaxioClient _client = Substitute.For<IMaxioClient>();

    private MaxioBillingService CreateService(string? familyHandle = "test-family") => new(
        _client,
        Options.Create(new MaxioOptions { ApiKey = "test-key", Subdomain = "test-site", ProductFamilyHandle = familyHandle }),
        new MemoryCache(new MemoryCacheOptions()),
        NullLogger<MaxioBillingService>.Instance);

    private static MaxioProduct Product(long id, string handle, string familyHandle, int priceInCents, DateTimeOffset? archivedAt = null) => new()
    {
        Id = id,
        Handle = handle,
        Name = handle,
        PriceInCents = priceInCents,
        Interval = 1,
        IntervalUnit = "month",
        ArchivedAt = archivedAt,
        ProductFamily = new MaxioProductFamily { Id = 1, Handle = familyHandle, Name = familyHandle },
    };

    [Fact]
    public async Task ReturnsOnlyProductsOfConfiguredFamilyOrderedByPrice()
    {
        _client.ListProductsAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct>
        {
            Product(1, "eshop-pro", "test-family", 29900),
            Product(2, "other-family-plan", "other-family", 100),
            Product(3, "basic-plan", "test-family", 2900),
            Product(4, "archived-plan", "test-family", 500, archivedAt: DateTimeOffset.UtcNow),
            // Products without a handle are not subscribable and are skipped.
            new MaxioProduct
            {
                Id = 5,
                Handle = null,
                Name = "no-handle-plan",
                PriceInCents = 600,
                ProductFamily = new MaxioProductFamily { Id = 1, Handle = "test-family", Name = "test-family" },
            },
        });

        _client.ListProductsAsync(2, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct>());

        var plans = await CreateService().GetSubscriptionPlansAsync();

        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, plans.Select(p => p.Handle).ToArray());
        Assert.Equal(2900, plans[0].PriceInCents);
    }

    [Fact]
    public async Task PagesThroughProductsUntilExhausted()
    {
        var fullPage = Enumerable.Range(1, 100)
            .Select(i => Product(i, $"plan-{i}", "test-family", i))
            .ToList();

        _client.ListProductsAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(fullPage);
        _client.ListProductsAsync(2, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct>
        {
            Product(101, "plan-101", "test-family", 101),
        });

        var plans = await CreateService().GetSubscriptionPlansAsync();

        Assert.Equal(101, plans.Count);
        await _client.Received(1).ListProductsAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>());
        await _client.Received(1).ListProductsAsync(2, Arg.Any<int>(), Arg.Any<CancellationToken>());
        // Page 2 returned fewer than a full page, so paging stops there.
        await _client.DidNotReceive().ListProductsAsync(3, Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResultsAreCachedAcrossCalls()
    {
        _client.ListProductsAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new List<MaxioProduct>
        {
            Product(1, "eshop-pro", "test-family", 29900),
        });

        var service = CreateService();

        var first = await service.GetSubscriptionPlansAsync();
        var second = await service.GetSubscriptionPlansAsync();

        Assert.Equal(first.Count, second.Count);
        await _client.Received(1).ListProductsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MissingProductFamilyHandleIsRejected()
    {
        var service = CreateService(familyHandle: null);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetSubscriptionPlansAsync());
    }
}