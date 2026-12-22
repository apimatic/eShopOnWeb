using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MySubscriptionsEndpointTest : SubscriptionEndpointTestBase
{
    [TestMethod]
    public async Task ReturnsTheCustomersSubscriptionsFromTheProvider()
    {
        var user = UniqueUser();
        Authenticate(user);

        Factory.Stub.Responder = (request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;

            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioPayloads.Customer(555, "eshopweb:" + user, user));
            }

            if (request.Method == HttpMethod.Get && path.Contains("/subscriptions.json"))
            {
                var pending = "{\"subscription\":{\"id\":998,\"state\":\"pending\",\"reference\":\"eshopweb:" + user + ":basic-plan\",\"product_price_in_cents\":2900,\"currency\":\"USD\",\"product\":{\"id\":7126958,\"name\":\"Basic Plan\",\"handle\":\"basic-plan\"}}}";
                var active = MaxioPayloads.Subscription(999, "active", "eshopweb:" + user + ":eshop-pro");
                return MaxioStubHandler.Json(HttpStatusCode.OK, "[" + active + "," + pending + "]");
            }

            return null;
        };

        var response = await Client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await DeserializeAsync<MySubscriptionsResponse>(response);

        Assert.AreEqual(2, model.Subscriptions.Count);

        var activeSub = model.Subscriptions.Single(s => s.SubscriptionId == 999);
        Assert.AreEqual("active", activeSub.State);
        Assert.AreEqual("eshop-pro", activeSub.PlanHandle);
        Assert.AreEqual("Pro Plan", activeSub.PlanName);
        Assert.AreEqual(299.00m, activeSub.Price);
        Assert.AreEqual("USD", activeSub.Currency);
        Assert.IsNotNull(activeSub.NextBillingDate);

        var pendingSub = model.Subscriptions.Single(s => s.SubscriptionId == 998);
        Assert.AreEqual("pending", pendingSub.State);
        Assert.AreEqual("basic-plan", pendingSub.PlanHandle);
        Assert.AreEqual(29.00m, pendingSub.Price);

        // The list is read from the customer the lookup resolved — not from any client input.
        var listRequest = Factory.Stub.CapturedRequests.Single(r => r.RequestUri!.AbsolutePath.Contains("/customers/555/subscriptions.json"));
        Assert.AreEqual(HttpMethod.Get, listRequest.Method);
    }

    [TestMethod]
    public async Task ReturnsEmptyListWhenTheUserHasNoMaxioCustomer()
    {
        Authenticate(UniqueUser());

        // A definitive miss on the customer lookup: this user has never subscribed.
        Factory.Stub.Responder = (_, _) => null; // 404

        var response = await Client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await DeserializeAsync<MySubscriptionsResponse>(response);
        Assert.AreEqual(0, model.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        var anonymous = Factory.CreateClient();

        var response = await anonymous.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}