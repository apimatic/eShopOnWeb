using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.MaxioEndpoints;

[TestClass]
public class MaxioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansRequireAToken()
    {
        var response = await Client(null).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansFromTheSandbox()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "plans");
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministrators()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("api/admin/plans", new { name = "x", monthlyPrice = 1, brand = "Azure" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("api/admin/plans/1/currency-prices", new { currency = "EUR", price = 1 })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.PutAsJsonAsync("api/admin/subscriptions/1/next-billing-date", new { date = "2030-01-01" })).StatusCode);
    }

    [TestMethod]
    public async Task RefusesABrandThatIsNotInTheCatalog()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken())
            .PostAsJsonAsync("api/admin/plans", new { name = "No such brand", monthlyPrice = 5, brand = "NoSuchBrand" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [TestMethod]
    public async Task RefusesABadUsageDate()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1/usage?date=2026-02-31");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AnUnknownSubscriptionIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
