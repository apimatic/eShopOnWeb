using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MySubscriptionListEndpointTest
{
    private readonly FakeMaxio _maxio = new();

    [TestMethod]
    public async Task ReturnsNothingForShopperWithoutCustomer()
    {
        using var api = new SubscriptionApi(_maxio);

        var model = await ReadAsync(await api.GetMySubscriptionsAsync());

        Assert.AreEqual(0, model.Subscriptions.Count);
        Assert.AreEqual(0, model.PendingSubscriptions.Count);
        Assert.AreEqual(0, _maxio.Count(FakeMaxio.CREATE_CUSTOMER));
    }

    [TestMethod]
    public async Task ReturnsOnlyTheCallersSubscriptions()
    {
        using var api = new SubscriptionApi(_maxio);
        await api.SubscribeAsync("pro");
        await api.SubscribeAsync("basic", "admin@microsoft.com");

        var mine = await ReadAsync(await api.GetMySubscriptionsAsync());
        var theirs = await ReadAsync(await api.GetMySubscriptionsAsync("admin@microsoft.com"));

        Assert.AreEqual("pro", mine.Subscriptions.Single().PlanHandle);
        Assert.AreEqual("basic", theirs.Subscriptions.Single().PlanHandle);
    }

    [TestMethod]
    public async Task ShowsEndedSubscriptionWithoutNextBillingDate()
    {
        using var api = new SubscriptionApi(_maxio);
        await api.SubscribeAsync("pro");
        _maxio.Subscriptions[0]["state"] = "canceled";

        var subscription = (await ReadAsync(await api.GetMySubscriptionsAsync())).Subscriptions.Single();

        Assert.AreEqual("canceled", subscription.State);
        Assert.IsNull(subscription.NextBillingDate);
    }

    [TestMethod]
    public async Task ReportsOutageInsteadOfAnEmptyList()
    {
        _maxio.Faults[FakeMaxio.FIND_CUSTOMER] = _ => throw new HttpRequestException("connection refused");
        using var api = new SubscriptionApi(_maxio);

        var response = await api.GetMySubscriptionsAsync();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private static async Task<ListMySubscriptionsResponse> ReadAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
    }
}
