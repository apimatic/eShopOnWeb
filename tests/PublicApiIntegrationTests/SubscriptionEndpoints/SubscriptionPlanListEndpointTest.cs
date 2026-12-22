using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionPlanListEndpointTest : SubscriptionTestBase
{
    [TestMethod]
    public async Task ReturnsPlansFromTheConfiguredFamily()
    {
        Stub.Responder = (request, _) =>
        {
            Assert.IsTrue(MaxioRoutes.IsFamilyProducts(request), $"Unexpected request: {request.Method} {request.RequestUri}");

            // The family handle comes from configuration, prefixed the way the operation expects.
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            Assert.IsTrue(path.Contains("handle:test-family"),
                $"Expected the configured family handle in the path, got: {path}");

            return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.TwoPlans);
        };

        var response = await Host.Client.SendAsync(Host.Get("api/subscription-plans", Token));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        Assert.IsFalse(root.GetProperty("truncated").GetBoolean());
        var plans = root.GetProperty("subscriptionPlans").EnumerateArray().ToList();
        Assert.AreEqual(2, plans.Count);

        var pro = plans.Single(p => p.GetProperty("handle").GetString() == "eshop-pro");
        Assert.AreEqual("Pro Plan", pro.GetProperty("name").GetString());
        Assert.AreEqual(29900, pro.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual("month", pro.GetProperty("intervalUnit").GetString());
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        Stub.Responder = (request, _) =>
            throw new System.InvalidOperationException("No Maxio call should happen without a token.");

        var response = await Host.Client.SendAsync(Host.Get("api/subscription-plans"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, Stub.Requests.Count);
    }

    [TestMethod]
    public async Task ReportsTruncatedWhenThePageLoopHitsItsCap()
    {
        var productsCalls = 0;
        Stub.Responder = (request, _) =>
        {
            if (MaxioRoutes.IsFamilyProducts(request))
            {
                productsCalls++;
                // A full page (200 = the requested PerPage) every time: the loop must stop at
                // its own cap and say so, rather than spinning or silently truncating.
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioFixtures.ProductsPage(200));
            }

            throw new System.InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
        };

        var response = await Host.Client.SendAsync(Host.Get("api/subscription-plans", Token));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(10, productsCalls, "The page loop must stop at its cap.");

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.IsTrue(root.GetProperty("truncated").GetBoolean(),
            "A full page at the cap must be reported as a possibly-truncated answer.");
        Assert.AreEqual(2000, root.GetProperty("subscriptionPlans").GetArrayLength());
    }
}