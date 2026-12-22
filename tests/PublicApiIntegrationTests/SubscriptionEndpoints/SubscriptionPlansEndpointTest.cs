using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionPlansEndpointTest : SubscriptionEndpointTestBase
{
    [TestMethod]
    public async Task ReturnsPlansOfTheConfiguredProductFamily()
    {
        Authenticate(UniqueUser());
        Factory.Stub.Responder = (request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, MaxioPayloads.Products(
                    (7126957, "Pro Plan", "eshop-pro", 29900),
                    (7126958, "Basic Plan", "basic-plan", 2900)));
            }
            return null;
        };

        var response = await Client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = await DeserializeAsync<ListSubscriptionPlansResponse>(response);
        Assert.AreEqual(2, model.SubscriptionPlans.Count);

        var pro = model.SubscriptionPlans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(7126957, pro.Id);
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299.00m, pro.Price);
        Assert.AreEqual(1, pro.Interval);
        Assert.AreEqual("month", pro.IntervalUnit);

        // The family is addressed by the configured handle, with the "handle:" prefix the
        // operation documents, and the page parameters are sent.
        var productsRequest = Factory.Stub.CapturedRequests.Single(r => r.RequestUri!.AbsolutePath.EndsWith("/products.json"));
        StringAssert.Contains(productsRequest.RequestUri!.AbsolutePath, "eshop-subscribe");
        StringAssert.Contains(productsRequest.RequestUri!.Query, "page=1");
    }

    [TestMethod]
    public async Task PagesUntilAShortPageEndsTheListing()
    {
        Authenticate(UniqueUser());

        // 200 products = a full page (the operation's max per_page), so another page may exist;
        // the second page is short and ends the walk. The endpoint's answer is never cut short.
        var fullPage = Enumerable.Range(1, 200)
            .Select(i => (i, $"Plan {i}", $"plan-{i}", (long)i * 100))
            .ToArray();

        Factory.Stub.Responder = (request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                // Parse "page" properly — a naive substring check also matches "per_page=200".
                var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
                var page = int.TryParse(query["page"], out var p) ? p : 1;
                return MaxioStubHandler.Json(HttpStatusCode.OK,
                    page == 1
                        ? MaxioPayloads.Products(fullPage)
                        : MaxioPayloads.Products((201, "Last Plan", "last-plan", 100)));
            }
            return null;
        };

        var response = await Client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = await DeserializeAsync<ListSubscriptionPlansResponse>(response);
        Assert.AreEqual(201, model.SubscriptionPlans.Count);
        Assert.AreEqual(2, Factory.Stub.CountRequests(HttpMethod.Get, "/products.json"));
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        var anonymous = Factory.CreateClient();

        var response = await anonymous.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SurfacesProviderUnreachabilityAs503()
    {
        Authenticate(UniqueUser());
        Factory.Stub.Responder = (request, _) =>
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/products.json"))
            {
                throw new HttpRequestException("connection reset");
            }
            return null;
        };

        var response = await Client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}