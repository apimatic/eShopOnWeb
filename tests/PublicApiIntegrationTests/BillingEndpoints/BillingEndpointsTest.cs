using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.BillingEndpoints;

/// <summary>
/// These tests talk to the real Maxio sandbox configured through the Maxio: settings (user-secrets).
/// </summary>
[TestClass]
public class BillingEndpointsTest
{
    private static HttpRequestMessage Request(HttpMethod method, string url, string? token, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (token != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body != null) request.Content = JsonContent.Create(body);
        return request;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Get, "api/plans", null));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ShopperListsPlansFromSandbox()
    {
        var response = await ProgramTest.NewClient.SendAsync(Request(HttpMethod.Get, "api/plans", ApiTokenHelper.GetNormalUserToken()));
        response.EnsureSuccessStatusCode();
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "\"plans\"");
    }

    [TestMethod]
    public async Task ShopperCannotCreatePlans()
    {
        var response = await ProgramTest.NewClient.SendAsync(
            Request(HttpMethod.Post, "api/admin/plans", ApiTokenHelper.GetNormalUserToken(), new { name = "x", monthlyPrice = 1, brandId = 1 }));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task PlanForUnknownBrandIsRefused()
    {
        var response = await ProgramTest.NewClient.SendAsync(
            Request(HttpMethod.Post, "api/admin/plans", ApiTokenHelper.GetAdminUserToken(), new { name = "x", monthlyPrice = 1, brandId = 9999 }));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UnknownSubscriptionIsNotFound()
    {
        var response = await ProgramTest.NewClient.SendAsync(
            Request(HttpMethod.Get, "api/subscriptions/1", ApiTokenHelper.GetNormalUserToken()));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
