#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class SubscribeTests
{
    private readonly FakeMaxio _maxio = new();

    private static async Task<BillingException> FailsAsync(BillingError expected, Task action)
    {
        var ex = await Assert.ThrowsAsync<BillingException>(() => action);
        Assert.Equal(expected, ex.Error);
        return ex;
    }

    [Fact]
    public async Task CreatesCustomerAndSubscription()
    {
        using var host = new BillingHost(_maxio);

        var result = await host.Billing.SubscribeAsync(BillingHost.User, "pro");

        Assert.False(result.AlreadySubscribed);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal(299m, result.Subscription.Price);
        Assert.Equal("USD", result.Subscription.Currency);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 0, 0, 0, TimeSpan.Zero), result.Subscription.NextBillingDate);

        var customer = Assert.Single(_maxio.Customers);
        Assert.Equal("shopper", (string?)customer["first_name"]);
        Assert.Equal(BillingHost.User.Email, (string?)customer["email"]);
        Assert.DoesNotContain("shopper", (string?)customer["reference"]);

        var sent = JsonNode.Parse(_maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == "/subscriptions.json").Body!)!["subscription"]!;
        Assert.Equal((int)customer["id"]!, (int)sent["customer_id"]!);
        Assert.Equal("remittance", (string?)sent["payment_collection_method"]);
        Assert.All(host.StoredClaims(), claim => Assert.Equal(BillingClaimStatus.Completed, claim.Status));
    }

    [Fact]
    public async Task UsesInvoiceCollectionOnSitesWithoutRelationshipInvoicing()
    {
        _maxio.RelationshipInvoicing = false;
        using var host = new BillingHost(_maxio);

        await host.Billing.SubscribeAsync(BillingHost.User, "pro");

        Assert.Contains(_maxio.Requests, r => r.Body?.Contains("\"payment_collection_method\":\"invoice\"") == true);
    }

    [Fact]
    public async Task ReturnsExistingSubscriptionWhenRepeated()
    {
        using var host = new BillingHost(_maxio);
        var first = await host.Billing.SubscribeAsync(BillingHost.User, "pro");

        // Identity treats user names as case-insensitive.
        var second = await host.Billing.SubscribeAsync(new BillingUser("Shopper@Example.com", "shopper@example.com"), "pro");

        Assert.True(second.AlreadySubscribed);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, _maxio.SubscriptionPosts);
    }

    [Fact]
    public async Task ConcurrentRequestsOnTwoHostsCreateOneCustomerAndOneSubscription()
    {
        var database = Guid.NewGuid().ToString();
        using var host1 = new BillingHost(_maxio, database);
        using var host2 = new BillingHost(_maxio, database);
        _maxio.Before = async request =>
        {
            // Keep each write open long enough for all the others to arrive.
            await Task.Delay(request.Method == HttpMethod.Post ? 150 : 5);
            return null;
        };

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => Task.Run(() => (i % 2 == 0 ? host1 : host2).Billing.SubscribeAsync(BillingHost.User, "pro"))));

        Assert.Equal(1, _maxio.CustomerPosts);
        Assert.Equal(1, _maxio.SubscriptionPosts);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(results, r => !r.AlreadySubscribed);
    }

    [Fact]
    public async Task FindsCustomerAndSubscriptionWhenLocalDataIsLost()
    {
        using (var before = new BillingHost(_maxio))
        {
            await before.Billing.SubscribeAsync(BillingHost.User, "pro");
        }

        using var after = new BillingHost(_maxio);
        var result = await after.Billing.SubscribeAsync(BillingHost.User, "pro");

        Assert.True(result.AlreadySubscribed);
        Assert.Single(await after.Billing.ListSubscriptionsAsync(BillingHost.User));
        Assert.Equal(1, _maxio.CustomerPosts);
        Assert.Equal(1, _maxio.SubscriptionPosts);
    }

    [Fact]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        using var host = new BillingHost(_maxio);
        var first = await host.Billing.SubscribeAsync(BillingHost.User, "pro");
        _maxio.Subscriptions[0]["state"] = "canceled";

        var second = await host.Billing.SubscribeAsync(BillingHost.User, "pro");

        Assert.False(second.AlreadySubscribed);
        Assert.NotEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(2, _maxio.Subscriptions.Select(s => (string?)s["reference"]).Distinct().Count());
        Assert.Equal(2, (await host.Billing.ListSubscriptionsAsync(BillingHost.User)).Count);
    }

    [Fact]
    public async Task DuplicateRequestWaitsForPendingSubscriptionToStart()
    {
        using var host = new BillingHost(_maxio);
        await host.Billing.SubscribeAsync(BillingHost.User, "pro");
        _maxio.Subscriptions[0]["state"] = "pending";
        var lookups = 0;
        _maxio.Before = request =>
        {
            if (FakeMaxio.IsSubscriptionLookup(request) && ++lookups == 2)
            {
                _maxio.Subscriptions[0]["state"] = "active";
            }

            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var result = await host.Billing.SubscribeAsync(BillingHost.User, "pro");

        Assert.Equal("active", result.Subscription.State);
        Assert.NotNull(result.Subscription.NextBillingDate);
    }

    [Fact]
    public async Task RejectsPlansNotOnOffer()
    {
        _maxio.Products.Add(FakeMaxio.Product("old", 100, archived: true));
        _maxio.Products.Add(FakeMaxio.Product("card", 100, requiresCard: true));
        using var host = new BillingHost(_maxio);

        await FailsAsync(BillingError.PlanNotFound, host.Billing.SubscribeAsync(BillingHost.User, "elsewhere"));
        await FailsAsync(BillingError.PlanNotFound, host.Billing.SubscribeAsync(BillingHost.User, "old"));
        await FailsAsync(BillingError.Rejected, host.Billing.SubscribeAsync(BillingHost.User, "card"));

        Assert.DoesNotContain(_maxio.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task RefusedSubscriptionCanBeRetried()
    {
        using var host = new BillingHost(_maxio);
        _maxio.Before = r => Task.FromResult(FakeMaxio.IsSubscriptionPost(r) ? FakeMaxio.Refusal("secret provider detail") : null);

        var ex = await FailsAsync(BillingError.Rejected, host.Billing.SubscribeAsync(BillingHost.User, "pro"));
        Assert.DoesNotContain("secret", ex.Message);

        _maxio.Before = null;
        Assert.False((await host.Billing.SubscribeAsync(BillingHost.User, "pro")).AlreadySubscribed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubscriptionThatLandedDespiteAFailedConnectionIsConfirmed(bool connectionFails)
    {
        using var host = new BillingHost(_maxio);
        _maxio.After = Fail(FakeMaxio.IsSubscriptionPost, connectionFails);

        var result = await host.Billing.SubscribeAsync(BillingHost.User, "pro");

        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(1, _maxio.SubscriptionPosts);
        Assert.All(host.StoredClaims(), claim => Assert.Equal(BillingClaimStatus.Completed, claim.Status));
    }

    [Fact]
    public async Task CustomerThatLandedDespiteAFailedConnectionIsUsed()
    {
        using var host = new BillingHost(_maxio);
        _maxio.After = Fail(FakeMaxio.IsCustomerPost, connectionFails: true);

        Assert.False((await host.Billing.SubscribeAsync(BillingHost.User, "pro")).AlreadySubscribed);

        Assert.Equal(1, _maxio.CustomerPosts);
        Assert.Single(_maxio.Customers);
    }

    [Fact]
    public async Task UnconfirmedSubscriptionIsNotSentAgainUntilTheClaimExpires()
    {
        using var host = new BillingHost(_maxio);
        _maxio.Before = r => FakeMaxio.IsSubscriptionPost(r) ? throw new HttpRequestException("connection reset") : Task.FromResult<HttpResponseMessage?>(null);

        await FailsAsync(BillingError.OutcomeUnknown, host.Billing.SubscribeAsync(BillingHost.User, "pro"));
        _maxio.Before = null;
        await FailsAsync(BillingError.OutcomeUnknown, host.Billing.SubscribeAsync(BillingHost.User, "pro"));
        Assert.Equal(1, _maxio.SubscriptionPosts);

        host.AgeClaims();
        Assert.False((await host.Billing.SubscribeAsync(BillingHost.User, "pro")).AlreadySubscribed);
        Assert.Single(_maxio.Subscriptions);
    }

    [Fact]
    public async Task UnconfirmedSubscriptionThatLandedLateIsFound()
    {
        using var host = new BillingHost(_maxio);
        _maxio.Before = r => FakeMaxio.IsSubscriptionPost(r) ? throw new HttpRequestException("connection reset") : Task.FromResult<HttpResponseMessage?>(null);
        await FailsAsync(BillingError.OutcomeUnknown, host.Billing.SubscribeAsync(BillingHost.User, "pro"));
        _maxio.Before = null;
        var reference = host.StoredClaims().Single(c => c.Status == BillingClaimStatus.OutcomeUnknown).Reference;
        _maxio.AddSubscription((int)_maxio.Customers[0]["id"]!, "pro", reference, "active");

        Assert.True((await host.Billing.SubscribeAsync(BillingHost.User, "pro")).AlreadySubscribed);
        Assert.Equal(1, _maxio.SubscriptionPosts);
    }

    [Fact]
    public async Task ReportsInProgressWhenAnotherRequestHoldsTheClaim()
    {
        using var host = new BillingHost(_maxio);
        _maxio.Before = r => FakeMaxio.IsSubscriptionPost(r) ? throw new HttpRequestException("connection reset") : Task.FromResult<HttpResponseMessage?>(null);
        await FailsAsync(BillingError.OutcomeUnknown, host.Billing.SubscribeAsync(BillingHost.User, "pro"));
        _maxio.Before = null;
        var claim = host.StoredClaims().Single(c => c.Status == BillingClaimStatus.OutcomeUnknown);
        Assert.NotNull(await host.Claims.TryTakeOverAsync(claim));

        await FailsAsync(BillingError.InProgress, host.Billing.SubscribeAsync(BillingHost.User, "pro"));
        Assert.Equal(1, _maxio.SubscriptionPosts);
    }

    [Fact]
    public async Task WritesAreNeverResent()
    {
        using var host = new BillingHost(_maxio);
        _maxio.Before = r => Task.FromResult(FakeMaxio.IsSubscriptionPost(r) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null);

        await FailsAsync(BillingError.OutcomeUnknown, host.Billing.SubscribeAsync(BillingHost.User, "pro"));

        Assert.Equal(1, _maxio.SubscriptionPosts);
    }

    [Fact]
    public async Task ThrottledWriteReleasesTheClaim()
    {
        using var host = new BillingHost(_maxio);
        _maxio.Before = r => Task.FromResult(FakeMaxio.IsSubscriptionPost(r) ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : null);

        await FailsAsync(BillingError.Unavailable, host.Billing.SubscribeAsync(BillingHost.User, "pro"));

        Assert.Single(host.StoredClaims());   // only the customer's
    }

    [Fact]
    public async Task CallerDisconnectingDuringTheWriteDoesNotLoseIt()
    {
        using var host = new BillingHost(_maxio);
        using var caller = new CancellationTokenSource();
        _maxio.Before = r =>
        {
            if (FakeMaxio.IsSubscriptionPost(r))
            {
                caller.Cancel();
            }

            return Task.FromResult<HttpResponseMessage?>(null);
        };

        await host.Billing.SubscribeAsync(BillingHost.User, "pro", caller.Token);

        Assert.Single(_maxio.Subscriptions);
        Assert.All(host.StoredClaims(), claim => Assert.Equal(BillingClaimStatus.Completed, claim.Status));
    }

    private static Func<HttpRequestMessage, HttpResponseMessage?> Fail(Func<HttpRequestMessage, bool> on, bool connectionFails) => request =>
        !on(request) ? null
        : connectionFails ? throw new HttpRequestException("connection reset")
        : FakeMaxio.Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = "unreadable" });
}
