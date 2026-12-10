using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Checks that need no Mindbody call: identity, role and input handling at the edge.</summary>
[TestClass]
public class StudioEndpointsAuthTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesRequireASignedInCaller()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var body = new StringContent("{\"shopper\":\"x\",\"classId\":1}", System.Text.Encoding.UTF8, "application/json");
        var response = await As(ApiTokenHelper.GetNormalUserToken()).PostAsync("/api/studio/admin/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ABadDateAnswers400WithAReason()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=not-a-date");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "from");
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeAndDates()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/slots");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
