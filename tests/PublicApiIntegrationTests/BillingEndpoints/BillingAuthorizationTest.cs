using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>Authorization rules of the billing endpoints; none of these reach Maxio.</summary>
[TestClass]
public class BillingAuthorizationTest
{
    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionsRequireAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForbiddenForShoppers()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var plan = await client.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"price\":1,\"brand\":1}"));
        var currency = await client.PostAsync("api/admin/plans/1/currency-prices", Json("{\"currency\":\"EUR\",\"price\":1}"));
        var billing = await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{\"date\":\"2030-01-01\"}"));

        Assert.AreEqual(HttpStatusCode.Forbidden, plan.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, currency.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, billing.StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRefusedBeforeMaxioIsCalled()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        var response = await client.PostAsync("api/admin/plans", Json("{\"name\":\"x\",\"price\":1,\"brand\":9999}"));
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
    }
}
