using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static StringContent Body(string? planHandle) => new(
        planHandle is null ? "{}" : "{\"planHandle\":\"" + planHandle + "\"}", Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        using var host = new SubscriptionTestHost();
        var client = host.Client();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body("pro"))).StatusCode);
        Assert.AreEqual(0, host.Maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        using var host = new SubscriptionTestHost();
        var response = await host.Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;
        CollectionAssert.AreEquivalent(new[] { "pro", "basic", "card-only" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.IsFalse(model.Truncated);
        var pro = model.Plans.Single(p => p.Handle == "pro");
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnceAndRepeatReturnsIt()
    {
        using var host = new SubscriptionTestHost();
        var client = host.Client(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Body("pro"));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsTrue(created.Created);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual("pro", created.Subscription.PlanHandle);
        Assert.AreEqual(299.00m, created.Subscription.Price);
        Assert.IsNotNull(created.Subscription.NextBillingAt);

        var repeat = await client.PostAsync("api/subscriptions", Body("pro"));
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        var again = (await repeat.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsFalse(again.Created);
        Assert.AreEqual(created.Subscription.Id, again.Subscription.Id);

        Assert.AreEqual(1, host.Maxio.CustomerPosts);
        Assert.AreEqual(1, host.Maxio.SubscriptionPosts);

        // Sent the way the plan requires: keyed by user + plan, non-charging collection on an RI site.
        var sent = host.Maxio.SubscriptionBodies.Single();
        StringAssert.Contains(sent, "\"reference\":\"demouser@microsoft.com:pro\"");
        StringAssert.Contains(sent, "\"product_handle\":\"pro\"");
        StringAssert.Contains(sent, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task ConcurrentDoubleSubmitProducesOneSubscriptionAndEverySucceeds()
    {
        using var host = new SubscriptionTestHost();
        host.Maxio.CreateDelay = TimeSpan.FromMilliseconds(200);
        var client = host.Client(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.PostAsync("api/subscriptions", Body("pro"))));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), string.Join(",", responses.Select(r => (int)r.StatusCode)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        var ids = await Task.WhenAll(responses.Select(async r =>
            (await r.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription.Id));
        Assert.AreEqual(1, ids.Distinct().Count());
        Assert.AreEqual(1, host.Maxio.CustomerPosts);
        Assert.AreEqual(1, host.Maxio.SubscriptionPosts);
        Assert.AreEqual(1, host.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task DroppedConnectionAfterProviderActedIsSettledAsSuccess()
    {
        using var host = new SubscriptionTestHost();
        host.Maxio.DropNextSubscriptionResponse = true;
        var client = host.Client(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Body("basic"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, host.Maxio.SubscriptionPosts, "the SDK must not resend the write");
        Assert.AreEqual(1, host.Maxio.SubscriptionCount);

        var repeat = await client.PostAsync("api/subscriptions", Body("basic"));
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(1, host.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task MySubscriptionsShowsWhatTheUserSubscribedTo()
    {
        using var host = new SubscriptionTestHost();
        var client = host.Client(ApiTokenHelper.GetNormalUserToken());

        var empty = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync())
            .FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, empty.Subscriptions.Count);
        Assert.AreEqual(0, host.Maxio.CustomerPosts, "reading must not create a customer");

        (await client.PostAsync("api/subscriptions", Body("pro"))).EnsureSuccessStatusCode();
        (await client.PostAsync("api/subscriptions", Body("basic"))).EnsureSuccessStatusCode();

        var mine = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync())
            .FromJson<ListMySubscriptionsResponse>()!;
        CollectionAssert.AreEquivalent(new[] { "pro", "basic" }, mine.Subscriptions.Select(s => s.PlanHandle).ToArray());
        Assert.IsTrue(mine.Subscriptions.All(s => s.State == "active" && s.NextBillingAt is not null));
        Assert.AreEqual(1, host.Maxio.CustomerPosts);

        // Another user sees none of them.
        var admin = host.Client(ApiTokenHelper.GetAdminUserToken());
        var theirs = (await (await admin.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync())
            .FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, theirs.Subscriptions.Count);
    }

    [TestMethod]
    public async Task UnknownPlanMissingPlanAndCardOnlyPlanAreRefusedBeforeAnyWrite()
    {
        using var host = new SubscriptionTestHost();
        var client = host.Client(ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", Body("eshop-elsewhere"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", Body(null))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", Body("card-only"))).StatusCode);
        Assert.AreEqual(0, host.Maxio.CustomerPosts);
        Assert.AreEqual(0, host.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnknownSiteArchitectureIsNeverGuessed()
    {
        using var host = new SubscriptionTestHost();
        host.Maxio.RelationshipInvoicing = null;
        var client = host.Client(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Body("pro"));

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(0, host.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ProviderRejectionIsReturnedWithItsReasons()
    {
        using var host = new SubscriptionTestHost();
        host.Maxio.RejectSubscriptionWith = "No payment method was on file for the $299.00 balance";
        var client = host.Client(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Body("pro"));

        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        var error = (await response.Content.ReadAsStringAsync()).FromJson<BillingErrorResponse>()!;
        CollectionAssert.Contains(error.Errors, "No payment method was on file for the $299.00 balance");
        Assert.AreEqual(0, host.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task ProviderAuthFailureIsA502WithoutLeakingProviderDetails()
    {
        using var host = new SubscriptionTestHost();
        host.Maxio.ForceStatus = HttpStatusCode.Unauthorized;
        var client = host.Client(ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");
        var text = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse(text.Contains("chargify", StringComparison.OrdinalIgnoreCase), text);
        Assert.IsFalse(text.Contains("http", StringComparison.OrdinalIgnoreCase), text);
    }
}
