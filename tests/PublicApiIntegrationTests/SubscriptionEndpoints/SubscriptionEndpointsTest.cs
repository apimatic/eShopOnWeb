using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static FakeMaxioHandler Maxio => FakeMaxioHandler.Instance;

    private static (HttpClient Client, string UserName) NewUser()
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(userName));
        return (client, userName);
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle) =>
        client.PostAsync("api/subscriptions",
            new StringContent($"{{\"planHandle\":\"{planHandle}\"}}", Encoding.UTF8, "application/json"));

    [TestMethod]
    [DataRow("api/subscription-plans")]
    [DataRow("api/my-subscriptions")]
    public async Task ReadEndpointsRequireAToken(string route)
    {
        var response = await ProgramTest.NewClient.GetAsync(route);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRequiresAToken()
    {
        var response = await Subscribe(ProgramTest.NewClient, "fake-basic");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsTheConfiguredFamilysPlans()
    {
        var (client, _) = NewUser();

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;

        CollectionAssert.AreEquivalent(FakeMaxioHandler.Plans.Select(p => p.Handle).ToArray(), model.Plans.Select(p => p.Handle).ToArray());
        var pro = model.Plans.Single(p => p.Handle == "fake-pro");
        Assert.AreEqual(29900L, pro.PriceInCents);
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.IsFalse(model.Truncated);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndConfirmsTheDetails()
    {
        var (client, userName) = NewUser();

        var response = await Subscribe(client, "fake-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsTrue(model.Created);
        Assert.AreEqual("fake-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(29900L, model.Subscription.PriceInCents);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-12T09:00:00-05:00"), model.Subscription.NextBillingAt);

        var customerRef = MaxioSubscriptionBillingService.CustomerReference(userName);
        Assert.IsTrue(Maxio.HasCustomer(customerRef));
        Assert.AreEqual(1, Maxio.SubscriptionPosts(MaxioSubscriptionBillingService.SubscriptionReference(customerRef, "fake-pro")));
    }

    [TestMethod]
    public async Task ConcurrentDoubleSubmitsAllSucceedWithOneCustomerAndOneSubscription()
    {
        var (client, userName) = NewUser();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "fake-basic")));

        foreach (var r in responses)
        {
            Assert.IsTrue(r.IsSuccessStatusCode, $"HTTP {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        }

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        var ids = responses.Select(r => r.Content.ReadAsStringAsync().Result.FromJson<CreateSubscriptionResponse>()!.Subscription.Id).Distinct().ToList();
        Assert.AreEqual(1, ids.Count);

        var customerRef = MaxioSubscriptionBillingService.CustomerReference(userName);
        Assert.AreEqual(1, Maxio.CustomerPosts(customerRef));
        Assert.AreEqual(1, Maxio.SubscriptionPosts(MaxioSubscriptionBillingService.SubscriptionReference(customerRef, "fake-basic")));
    }

    [TestMethod]
    public async Task ARepeatAfterSuccessReturnsTheExistingSubscription()
    {
        var (client, userName) = NewUser();
        var first = await Subscribe(client, "fake-basic");
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);

        var second = await Subscribe(client, "fake-basic");

        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var model = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsFalse(model.Created);
        var customerRef = MaxioSubscriptionBillingService.CustomerReference(userName);
        Assert.AreEqual(1, Maxio.SubscriptionPosts(MaxioSubscriptionBillingService.SubscriptionReference(customerRef, "fake-basic")));
    }

    [TestMethod]
    public async Task ADroppedConnectionAfterTheProviderActedIsReportedAsSuccess()
    {
        var (client, userName) = NewUser();

        var response = await Subscribe(client, "fake-drop");

        Assert.IsTrue(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual("fake-drop", model.Subscription.PlanHandle);
        var subRef = MaxioSubscriptionBillingService.SubscriptionReference(MaxioSubscriptionBillingService.CustomerReference(userName), "fake-drop");
        Assert.AreEqual(1, Maxio.SubscriptionPosts(subRef), "the write must not be re-sent");

        var again = await Subscribe(client, "fake-drop");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(1, Maxio.SubscriptionPosts(subRef));
    }

    [TestMethod]
    public async Task AnUnofferedPlanIsRejectedBeforeAnyWrite()
    {
        var (client, userName) = NewUser();

        var response = await Subscribe(client, "not-a-plan");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, Maxio.CustomerPosts(MaxioSubscriptionBillingService.CustomerReference(userName)));
    }

    [TestMethod]
    public async Task AMissingPlanHandleIsABadRequest()
    {
        var (client, _) = NewUser();

        var response = await client.PostAsync("api/subscriptions", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AProviderRefusalIsA422WithTheProvidersReason()
    {
        var (client, _) = NewUser();

        var response = await Subscribe(client, "fake-refused");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file");
    }

    [TestMethod]
    public async Task RejectedProviderCredentialsAreABadGatewayNotAnAuthFailureForTheShopper()
    {
        var (client, _) = NewUser();

        var response = await Subscribe(client, "fake-unauthorized");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForANewUserAndCreatesNothing()
    {
        var (client, userName) = NewUser();

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;

        Assert.AreEqual(0, model.Subscriptions.Count);
        Assert.IsFalse(Maxio.HasCustomer(MaxioSubscriptionBillingService.CustomerReference(userName)));
    }

    [TestMethod]
    public async Task MySubscriptionsReflectsASubscribe()
    {
        var (client, _) = NewUser();
        (await Subscribe(client, "fake-pro")).EnsureSuccessStatusCode();

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;

        var only = model.Subscriptions.Single();
        Assert.AreEqual("fake-pro", only.PlanHandle);
        Assert.AreEqual("active", only.State);
        Assert.IsFalse(model.PossiblyTruncated);
    }
}
