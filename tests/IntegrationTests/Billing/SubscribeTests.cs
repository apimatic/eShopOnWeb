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

public class SubscribeTests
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

    [Fact]
    public async Task ReportsPlanPriceStateAndNextBillingDate()
    {
        using var host = new BillingHost();

        var (subscription, created) = await host.SubscribeAsync();

        Assert.True(created);
        Assert.Equal("pro", subscription.PlanHandle);
        Assert.Equal(299m, subscription.Price);
        Assert.Equal("EUR", subscription.Currency);
        Assert.Equal("active", subscription.State);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 0, 0, 0, TimeSpan.Zero), subscription.NextBillingDate);
    }

    [Fact]
    public async Task SendsCredentialsAndEnrolsWithoutAutomaticCollection()
    {
        using var host = new BillingHost(baseUrl: "http://maxio.test/some/prefix");

        await host.SubscribeAsync();

        Assert.All(host.Maxio.Requests, r =>
        {
            Assert.StartsWith("http://maxio.test/some/prefix/", r.Uri.AbsoluteUri);
            Assert.Equal("Basic " + Convert.ToBase64String("test-key:x"u8), r.Authorization);
        });
        var sent = JsonNode.Parse(host.Maxio.Requests.Single(r => r.Method == "POST" && r.Uri.AbsolutePath.EndsWith(SubscriptionPath)).Body!)!["subscription"]!;
        Assert.Equal("remittance", sent["payment_collection_method"]!.GetValue<string>());
        Assert.EndsWith("-pro-1", sent["reference"]!.GetValue<string>());
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        using var host = new BillingHost();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => host.SubscribeAsync()));

        Assert.Equal(1, host.Maxio.Posts(CustomerPath));
        Assert.Equal(1, host.Maxio.Posts(SubscriptionPath));
        Assert.Single(results, r => r.Created);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
    }

    [Fact]
    public async Task ConcurrentRequestsForDifferentPlansShareOneCustomer()
    {
        using var host = new BillingHost();

        await Task.WhenAll(host.SubscribeAsync("pro"), host.SubscribeAsync("basic"));

        Assert.Equal(1, host.Maxio.Posts(CustomerPath));
        Assert.Equal(2, host.Maxio.Subscriptions.Count);
    }

    [Fact]
    public async Task TreatsUserNamesThatDifferInCasingAsOneShopper()
    {
        using var host = new BillingHost();

        var first = await host.SubscribeAsync();
        var second = await host.SubscribeAsync(shopper: BillingHost.Shopper with { UserName = "SHOPPER@Example.com" });

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
    }

    [Fact]
    public async Task FindsTheSubscriptionAgainAfterLosingTheDatabase()
    {
        var maxio = new FakeMaxio();
        using var before = new BillingHost(maxio);
        var original = await before.SubscribeAsync();

        using var after = new BillingHost(maxio);
        var mine = await after.RequestAsync(s => s.ListSubscriptionsAsync(BillingHost.Shopper.UserName));
        var again = await after.SubscribeAsync();

        Assert.Equal(original.Subscription.Id, Assert.Single(mine).Id);
        Assert.False(again.Created);
        Assert.Equal(1, maxio.Posts(SubscriptionPath));
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task CanSubscribeAgainOnceTheSubscriptionHasEnded(string endedState)
    {
        using var host = new BillingHost();
        await host.SubscribeAsync();
        host.Maxio.Subscriptions[0]["state"] = endedState;

        var second = await host.SubscribeAsync();

        Assert.True(second.Created);
        Assert.EndsWith("-pro-2", second.Subscription.Reference);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("a_state_from_the_future")]
    public async Task DoesNotSubscribeTwiceWhileTheSubscriptionIsStillHeld(string heldState)
    {
        using var host = new BillingHost();
        await host.SubscribeAsync();
        host.Maxio.Subscriptions[0]["state"] = heldState;

        var second = await host.SubscribeAsync();

        Assert.False(second.Created);
        Assert.Equal(heldState, second.Subscription.State);
    }

    [Fact]
    public async Task PassesOnWhyMaxioRefusedAndAllowsAnotherAttempt()
    {
        using var host = new BillingHost();
        host.Maxio.Before = r => IsPost(r, SubscriptionPath)
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, """{"errors":["A payment method is required."]}""") : null;
        var refusal = await FailsAsync(BillingFailure.Rejected, () => host.SubscribeAsync());
        Assert.Equal("A payment method is required.", Assert.Single(refusal.Details));

        host.Maxio.Before = null;
        Assert.True((await host.SubscribeAsync()).Created);
    }

    [Fact]
    public async Task DoesNotCreateACustomerWhenTheLookupAnswerIsUnreadable()
    {
        using var host = new BillingHost();
        host.Maxio.Before = r => r.RequestUri!.AbsolutePath.EndsWith("/customers/lookup.json")
            ? FakeMaxio.Json(HttpStatusCode.OK, """{"unexpected":true}""") : null;

        await FailsAsync(BillingFailure.Unavailable, () => host.SubscribeAsync());

        Assert.Equal(0, host.Maxio.Posts(CustomerPath));
    }

    [Theory]
    [InlineData("nope", BillingFailure.PlanNotFound)]
    [InlineData("PRO", BillingFailure.PlanNotFound)]
    [InlineData("retired", BillingFailure.PlanNotFound)]
    [InlineData(" ", BillingFailure.InvalidRequest)]
    public async Task RefusesAPlanThatIsNotOnOfferBeforeWritingAnything(string plan, BillingFailure expected)
    {
        using var host = new BillingHost();
        var retired = FakeMaxio.Product("retired", 100);
        retired["archived_at"] = "2020-01-01T00:00:00Z";
        host.Maxio.Products.Add(retired);

        await FailsAsync(expected, () => host.SubscribeAsync(plan));

        Assert.DoesNotContain(host.Maxio.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task RefusesAPlanThatRequiresAPaymentMethod()
    {
        using var host = new BillingHost();
        host.Maxio.Products[0]["require_credit_card"] = true;

        await FailsAsync(BillingFailure.Rejected, () => host.SubscribeAsync());

        Assert.DoesNotContain(host.Maxio.Requests, r => r.Method == "POST");
    }

    [Fact]
    public async Task TakesOverAClaimWhoseOwnerDied()
    {
        using var host = new BillingHost();
        var key = $"subscription:{SubscriptionService.CustomerReferenceFor(BillingHost.Shopper.UserName)}:pro";
        await host.WithClaimsAsync(claims => claims.TryAddAsync(new BillingClaim(key, host.Clock.GetUtcNow().AddMinutes(3))));

        host.Clock.Shift = TimeSpan.FromMinutes(4);

        Assert.True((await host.SubscribeAsync()).Created);
    }

    [Fact]
    public async Task ListsOnlySubscriptionsToOurOwnPlans()
    {
        using var host = new BillingHost();
        await host.SubscribeAsync();
        var customerId = host.Maxio.Customers.Values.Single()["id"]!.GetValue<int>();
        host.Maxio.AddSubscription(customerId, FakeMaxio.Product("other", 100, "another-family"), "other-1");

        var mine = await host.RequestAsync(s => s.ListSubscriptionsAsync(BillingHost.Shopper.UserName));
        var others = await host.RequestAsync(s => s.ListSubscriptionsAsync("somebody-else@example.com"));

        Assert.Equal("pro", Assert.Single(mine).PlanHandle);
        Assert.Empty(others);
    }

    [Fact]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        using var host = new BillingHost();
        host.Maxio.Products.AddRange(Enumerable.Range(0, 2000).Select(i => FakeMaxio.Product($"plan-{i}", 100)));

        var plans = await host.RequestAsync(s => s.ListPlansAsync());

        Assert.False(plans.IsComplete);
        Assert.Equal(2000, plans.Plans.Count);
        await FailsAsync(BillingFailure.Unavailable, () => host.SubscribeAsync("plan-1999"));
    }
}
