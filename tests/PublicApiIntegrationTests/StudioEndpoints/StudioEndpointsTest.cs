using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Checks the gates and request validation of the studio endpoints; none of these reach Mindbody.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientFor(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [DataTestMethod]
    [DataRow("api/studio/classes")]
    [DataRow("api/studio/slots?sessionTypeId=1&from=2030-01-01&to=2030-01-02")]
    [DataRow("api/studio/admin/trainers")]
    public async Task ReadRoutesRequireAToken(string route)
    {
        var response = await ClientFor(null).GetAsync(route);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var body = new StringContent("{\"shopperUsername\":\"a\",\"classId\":1}", Encoding.UTF8, "application/json");
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/admin/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task BadDateIsRejectedWith400()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=garbage");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionType()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task BookingNeedsAClass()
    {
        var body = new StringContent("{}", Encoding.UTF8, "application/json");
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/class-bookings", body);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
