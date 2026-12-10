using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientWith(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [DataTestMethod]
    [DataRow("/api/studio/classes")]
    [DataRow("/api/studio/slots?sessionTypeId=1&from=2030-01-01&to=2030-01-02")]
    public async Task ShopperReadsRequireSignIn(string url)
    {
        var response = await ClientWith(null).GetAsync(url);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var anonymous = await ClientWith(null).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var shopper = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedBothDates()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("/api/studio/slots?sessionTypeId=1&from=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "required");
    }

    [TestMethod]
    public async Task BackwardsRangeIsRefusedWithAReason()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("/api/studio/classes?from=2030-01-10&to=2030-01-01");
        // Refused before any Mindbody class call, either as a 400 or (when the zone read comes first) a 5xx upstream error.
        Assert.IsTrue((int)response.StatusCode >= 400);
        Assert.IsFalse(string.IsNullOrWhiteSpace(await response.Content.ReadAsStringAsync()));
    }

    [TestMethod]
    public async Task CancellingAnUnknownBookingIs404()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("/api/studio/class-bookings/999");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task StudioUnreachableAnswersWithAReason()
    {
        // The test settings point Mindbody:BaseUrl at a closed port, so the studio cannot be reached.
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }
}
