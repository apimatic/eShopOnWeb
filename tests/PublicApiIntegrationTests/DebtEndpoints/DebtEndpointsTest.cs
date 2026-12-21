using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.DebtEndpoints;

[TestClass]
public class DebtEndpointsTest
{
    private static HttpClient SignedIn()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    [TestMethod]
    public async Task ListRequiresSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListAsksForALinkFirst()
    {
        var response = await SignedIn().GetAsync("api/debts");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task LinkNeedsAUserId()
    {
        var response = await SignedIn().PutAsync("api/debts/link", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // Needs the Spinwheel sandbox: the key must be configured (Spinwheel:ApiKey), and the call really goes out.
    [TestMethod]
    public async Task LinkingAnUnknownSpinwheelUserIsNotFound()
    {
        var body = new StringContent("{\"userId\":\"3f2b6a52-1c3d-4f55-9a43-0c2a7a1b9d11\"}", Encoding.UTF8, "application/json");
        var response = await SignedIn().PutAsync("api/debts/link", body);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
