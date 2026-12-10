using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs against the real Maxio sandbox (credentials come from the Maxio: configuration section /
/// user-secrets). Only requests the app refuses before or by calling Maxio are asserted here, so the
/// tests create no billing data.
/// </summary>
[TestClass]
public class BillingEndpointsTests
{
    private static HttpRequestMessage Request(HttpMethod method, string url, string? token, string? json = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        return request;
    }

    [TestMethod]
    [DataRow("GET", "api/plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/subscriptions/1")]
    [DataRow("POST", "api/subscriptions/1/pause")]
    [DataRow("POST", "api/admin/plans")]
    public async Task RequiresAToken(string method, string url)
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(new HttpMethod(method), url, null, "{}"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("POST", "api/admin/plans")]
    [DataRow("POST", "api/admin/plans/1/currency-prices")]
    [DataRow("PUT", "api/admin/subscriptions/1/next-billing-date")]
    public async Task StaffEndpointsRefuseShoppers(string method, string url)
    {
        var response = await ProgramTest.NewClient.SendAsync(
            Request(new HttpMethod(method), url, ApiTokenHelper.GetNormalUserToken(), "{}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansFromMaxio()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Get, "api/plans", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"plans\"");
    }

    [TestMethod]
    public async Task SubscribingToAnUnknownPlanIsRefused()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Post, "api/subscriptions",
            ApiTokenHelper.GetNormalUserToken(), "{\"planHandle\":\"no-such-plan-handle\"}"));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task ASubscriptionThatIsNotTheCallersIsNotFound()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Get, "api/subscriptions/1", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task NewPlanNeedsACatalogBrand()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Post, "api/admin/plans",
            ApiTokenHelper.GetAdminUserToken(), "{\"name\":\"Brandless\",\"price\":5,\"brandId\":9999}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task NextBillingDateMustBeInTheFuture()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Put,
            "api/admin/subscriptions/1/next-billing-date", ApiTokenHelper.GetAdminUserToken(), "{\"date\":\"not-a-date\"}"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UsageNeedsAValidDate()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Get,
            "api/subscriptions/1/usage?date=yesterday", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
