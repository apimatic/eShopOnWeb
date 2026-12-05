using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.BillingEndpoints;

[TestClass]
public class BillingAccessTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task PlansRequireSignIn()
    {
        var response = await Client(null).GetAsync("/api/plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionRequiresSignIn()
    {
        var response = await Client(null).GetAsync("/api/subscriptions/1");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminEndpointsRefuseShoppers()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var body = new StringContent("{}", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("/api/admin/plans", body)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PutAsync("/api/admin/subscriptions/1/next-billing-date", body)).StatusCode);
    }

    [TestMethod]
    public async Task UnknownBrandIsRefusedWithAReason()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var body = new StringContent("{\"name\":\"x\",\"monthlyPrice\":5,\"brandId\":9999}", Encoding.UTF8, "application/json");
        var response = await admin.PostAsync("/api/admin/plans", body);
        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Brand");
    }
}
