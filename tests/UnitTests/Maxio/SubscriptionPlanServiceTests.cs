using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class SubscriptionPlanServiceTests
{
    [Fact]
    public async Task ListPlans_WalksEveryPage_StopsAtShortPage()
    {
        // 103 products: a full first page (100) and a short second page (3).
        var site = new FakeMaxioSite().AddProducts(103);
        var client = MaxioTestHelpers.CreateClient(site, out var handler);
        var service = new SubscriptionPlanService(client, MaxioTestHelpers.Settings(), NullLogger<SubscriptionPlanService>.Instance);

        var plans = await service.ListPlansAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(103, plans.Count);

        // The SDK fetches one response per call: the service drives page/per_page itself.
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("page=1", handler.Requests[0].RequestUri!.Query);
        Assert.Contains("page=2", handler.Requests[1].RequestUri!.Query);
        Assert.Contains("per_page=100", handler.Requests[0].RequestUri!.Query);
        Assert.Contains("eshop-subscribe", handler.Requests[0].RequestUri!.AbsolutePath);

        var first = plans[0];
        Assert.Equal("plan-1", first.Handle);
        Assert.Equal("Plan 1", first.Name);
        Assert.Equal(29900, first.PriceInCents);
        Assert.Equal(1, first.Interval);
        Assert.Equal("month", first.IntervalUnit);
    }

    [Fact]
    public async Task ListPlans_EmptyFamily_ReturnsEmptyAfterOnePage()
    {
        var site = new FakeMaxioSite(); // no products: the first page is empty (0 < per_page)
        var client = MaxioTestHelpers.CreateClient(site, out var handler);
        var service = new SubscriptionPlanService(client, MaxioTestHelpers.Settings(), NullLogger<SubscriptionPlanService>.Instance);

        var plans = await service.ListPlansAsync(Guid.NewGuid(), CancellationToken.None);

        Assert.Empty(plans);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task ListPlans_ConfiguredFamilyNotFound_Throws500NamingTheSetting()
    {
        var site = new FakeMaxioSite { FamilyNotFound = true };
        site.AddProducts(5);
        var client = MaxioTestHelpers.CreateClient(site, out _);
        var service = new SubscriptionPlanService(client, MaxioTestHelpers.Settings(), NullLogger<SubscriptionPlanService>.Instance);

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => service.ListPlansAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(500, ex.StatusCode);
        Assert.Contains("Maxio:ProductFamilyHandle", ex.Message);
    }

    [Fact]
    public async Task ListPlans_ProviderUnreachable_Throws502()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("connection reset"));
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-api-key", Password = "x" },
        };
        var client = new MaxioAdvancedBillingClient(httpClient, options);
        var service = new SubscriptionPlanService(client, MaxioTestHelpers.Settings(), NullLogger<SubscriptionPlanService>.Instance);

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => service.ListPlansAsync(Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(502, ex.StatusCode);
    }
}