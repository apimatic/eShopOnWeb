using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MySubscriptionsEndpointTest : SubscriptionTestBase
{
    [TestMethod]
    public async Task ReturnsTheUsersSubscriptionsFromTheProvider()
    {
        Stub.Responder = (request, _) =>
        {
            if (MaxioRoutes.IsCustomerLookup(request))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.Customer(42, Username));
            }

            if (MaxioRoutes.IsCustomerSubscriptions(request))
            {
                // The list operation returns an array of SubscriptionResponse envelopes.
                return MaxioStubHandler.Json(HttpStatusCode.OK,
                    "[" +
                    MaxioFixtures.Subscription(99, "ref-1", "eshop-pro", "Pro Plan", 29900) + "," +
                    MaxioFixtures.Subscription(98, "ref-2", "basic-plan", "Basic Plan", 2900) +
                    "]");
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };

        var response = await Host.Client.SendAsync(Host.Get("api/my-subscriptions", Token));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var subscriptions = doc.RootElement.GetProperty("subscriptions").EnumerateArray().ToList();

        Assert.AreEqual(2, subscriptions.Count);

        var pro = subscriptions.Single(s => s.GetProperty("productHandle").GetString() == "eshop-pro");
        Assert.AreEqual(99, pro.GetProperty("id").GetInt32());
        Assert.AreEqual("active", pro.GetProperty("state").GetString());
        Assert.AreEqual(29900, pro.GetProperty("productPriceInCents").GetInt64());

        // next_billing_at arrives through the provider's extension data and is read defensively.
        Assert.AreEqual(new DateTimeOffset(2027, 1, 22, 10, 0, 0, TimeSpan.Zero),
            pro.GetProperty("nextBillingAt").GetDateTimeOffset());
    }

    [TestMethod]
    public async Task ReturnsEmptyListWhenTheUserHasNoCustomerYet()
    {
        Stub.Responder = (request, _) =>
        {
            if (MaxioRoutes.IsCustomerLookup(request))
            {
                // Only a 404 counts as "no such customer".
                return MaxioStubHandler.Empty(HttpStatusCode.NotFound);
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };

        var response = await Host.Client.SendAsync(Host.Get("api/my-subscriptions", Token));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(0, doc.RootElement.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, Stub.CountCalls(MaxioRoutes.IsCustomerSubscriptions));
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        Stub.Responder = (request, _) =>
            throw new System.InvalidOperationException("No Maxio call should happen without a token.");

        var response = await Host.Client.SendAsync(Host.Get("api/my-subscriptions"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, Stub.Requests.Count);
    }
}