using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

[TestClass]
public class BillingEndpointsAuthTest
{
    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ShopperRoutesRequireAToken()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscriptions/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseAShopper()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsync("api/admin/plans/1/currency-prices", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PutAsync("api/admin/subscriptions/1/next-billing-date", Json("{}"))).StatusCode);
    }

    [TestMethod]
    public async Task UsageRefusesAnImpossibleDateBeforeCallingMaxio()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/subscriptions/1/usage?date=2026-02-30");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public void SettingsValidatorRequiresKeyAndSubdomainUnlessBaseUrlIsSet()
    {
        var v = new MaxioSettingsValidator();
        Assert.IsTrue(v.Validate(null, new MaxioSettings()).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s", Environment = "Mars" }).Failed);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", Subdomain = "s", Environment = "us" }).Succeeded);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "https://example.test" }).Succeeded);
        Assert.IsTrue(v.Validate(null, new MaxioSettings { ApiKey = "k", BaseUrl = "not a url" }).Failed);
    }
}
