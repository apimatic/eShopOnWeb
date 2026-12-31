#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class UnconfirmedWriteTests
{
    private const string CustomerPath = "/customers.json";
    private const string SubscriptionPath = "/subscriptions.json";

    private static bool IsPost(HttpRequestMessage request, string path) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith(path);

    private static async Task<BillingException> FailsAsync(BillingFailure failure, Func<Task> action)
    {
        var exception = await Assert.ThrowsAsync<BillingException>(action);
        Assert.Equal(failure, exception.Failure);
        return exception;
    }

    [Theory]
    [InlineData(CustomerPath)]
    [InlineData(SubscriptionPath)]
    public async Task SucceedsWhenTheConnectionDropsAfterTheWriteLanded(string path)
    {
        using var host = new BillingHost();
        host.Maxio.After = r => { if (IsPost(r, path)) throw new HttpRequestException("connection reset"); };

        var result = await host.SubscribeAsync();

        Assert.True(result.Created);
        Assert.Equal(1, host.Maxio.Posts(path));
        Assert.Single(host.Maxio.Customers);
        Assert.Single(host.Maxio.Subscriptions);
    }

    [Theory]
    [InlineData(CustomerPath)]
    [InlineData(SubscriptionPath)]
    public async Task HoldsBackARetryUntilAnUnconfirmedWriteCanNoLongerLand(string path)
    {
        using var host = new BillingHost();
        host.Maxio.Before = r => IsPost(r, path) ? throw new HttpRequestException("connection reset") : null;
        await FailsAsync(BillingFailure.OutcomeUnknown, () => host.SubscribeAsync());

        host.Maxio.Before = null;
        await FailsAsync(BillingFailure.OutcomeUnknown, () => host.SubscribeAsync());
        Assert.Equal(1, host.Maxio.Posts(path));

        host.Clock.Shift = TimeSpan.FromMinutes(2);
        var result = await host.SubscribeAsync();

        Assert.True(result.Created);
        Assert.EndsWith("-pro-1", result.Subscription.Reference);
        Assert.Equal(2, host.Maxio.Posts(path));
    }

    [Fact]
    public async Task ReturnsAnUnconfirmedSubscriptionAsSoonAsItShowsUp()
    {
        using var host = new BillingHost();
        host.Maxio.Before = r => IsPost(r, SubscriptionPath) ? throw new HttpRequestException("connection reset") : null;
        await FailsAsync(BillingFailure.OutcomeUnknown, () => host.SubscribeAsync());

        var customer = host.Maxio.Customers.Single();
        host.Maxio.AddSubscription(customer.Value["id"]!.GetValue<int>(), host.Maxio.Products[0], customer.Key + "-pro-1");
        var result = await host.SubscribeAsync();

        Assert.False(result.Created);
        Assert.Equal(1, host.Maxio.Posts(SubscriptionPath));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, BillingFailure.OutcomeUnknown)]
    [InlineData(HttpStatusCode.InternalServerError, BillingFailure.OutcomeUnknown)]
    [InlineData(HttpStatusCode.TooManyRequests, BillingFailure.RateLimited)]
    [InlineData(HttpStatusCode.Unauthorized, BillingFailure.Unavailable)]
    public async Task NeverResendsAFailedWrite(HttpStatusCode status, BillingFailure expected)
    {
        using var host = new BillingHost();
        host.Maxio.Before = r => IsPost(r, SubscriptionPath) ? new HttpResponseMessage(status) : null;

        await FailsAsync(expected, () => host.SubscribeAsync());

        Assert.Equal(1, host.Maxio.Posts(SubscriptionPath));
    }
}
