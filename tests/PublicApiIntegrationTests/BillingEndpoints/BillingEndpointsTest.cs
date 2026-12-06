using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// Runs against the Maxio sandbox named by the Maxio:* settings (user-secrets or MAXIO_* variables).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpRequestMessage Request(HttpMethod method, string url, string? token, string? json = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return request;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Get, "api/plans", null));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromMaxio()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Get, "api/plans", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "plans");
    }

    [TestMethod]
    public async Task ShopperCannotUseStaffRoutes()
    {
        var token = ApiTokenHelper.GetNormalUserToken();
        var create = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Post, "api/admin/plans", token, "{}"));
        var price = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Post, "api/admin/plans/1/currency-prices", token, "{}"));
        var date = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Put, "api/admin/subscriptions/1/next-billing-date", token, "{}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, create.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, price.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, date.StatusCode);
    }

    [TestMethod]
    public async Task PlanForUnknownBrandIsRefusedWithAReason()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Post, "api/admin/plans",
            ApiTokenHelper.GetAdminUserToken(), """{"name":"Nope","monthlyPrice":5,"brandId":9999}"""));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    [TestMethod]
    public async Task SubscribingToAPlanTheShopDoesNotOfferIsRefused()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Post, "api/subscriptions",
            ApiTokenHelper.GetNormalUserToken(), """{"planHandle":"no-such-plan-handle"}"""));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsARealDate()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Get, "api/subscriptions/1/usage?date=2026-02-31",
            ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
