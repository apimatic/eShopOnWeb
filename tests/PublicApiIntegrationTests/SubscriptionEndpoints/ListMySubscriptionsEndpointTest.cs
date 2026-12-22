using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class ListMySubscriptionsEndpointTest
{
    private static readonly FakeSubscriptionBillingService Fake = new();
    private static WebApplicationFactory<Program>? _factory;

    [TestInitialize]
    public void Initialize()
    {
        Fake.Reset();
        _factory ??= SubscriptionTestHost.CreateFactory(Fake);
    }

    private static HttpClient CreateAuthorizedClient()
        => SubscriptionTestHost.CreateClient(_factory!, ApiTokenHelper.GetNormalUserToken());

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        var client = SubscriptionTestHost.CreateClient(_factory!);

        var response = await client.GetAsync("/api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsSubscriptionsForTheAuthenticatedUser()
    {
        Fake.Subscriptions.Add(new SubscriptionInfo
        {
            Id = 95842969,
            State = "active",
            PlanName = "Pro Plan",
            PlanHandle = "eshop-pro",
            PriceInCents = 29900,
            Interval = 1,
            IntervalUnit = "month",
            NextBillingDate = new DateTimeOffset(2027, 1, 22, 0, 0, 0, TimeSpan.Zero),
            Currency = "USD"
        });
        Fake.Subscriptions.Add(new SubscriptionInfo
        {
            Id = 95842970,
            State = "canceled",
            PlanName = "Basic Plan",
            PlanHandle = "basic-plan",
            PriceInCents = 2900,
            Interval = 1,
            IntervalUnit = "month"
        });

        var client = CreateAuthorizedClient();

        var response = await client.GetAsync("/api/my-subscriptions");

        response.EnsureSuccessStatusCode();

        // The lookup must use the identity from the JWT name claim.
        CollectionAssert.AreEqual(new List<string> { "demouser@microsoft.com" }, Fake.GetSubscriptionsCalls);

        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ListMySubscriptionsResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(2, model!.Subscriptions.Count);

        var active = model.Subscriptions.Single(s => s.State == "active");
        Assert.AreEqual("eshop-pro", active.PlanHandle);
        Assert.AreEqual(29900, active.PriceInCents);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 22, 0, 0, 0, TimeSpan.Zero), active.NextBillingDate);
        Assert.AreEqual("USD", active.Currency);

        var canceled = model.Subscriptions.Single(s => s.State == "canceled");
        Assert.AreEqual("basic-plan", canceled.PlanHandle);
        Assert.IsNull(canceled.NextBillingDate);
    }

    [TestMethod]
    public async Task ReturnsEmptyListWhenUserHasNoCustomer()
    {
        var client = CreateAuthorizedClient();

        var response = await client.GetAsync("/api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ListMySubscriptionsResponse>();

        Assert.IsNotNull(model);
        Assert.AreEqual(0, model!.Subscriptions.Count);
    }
}