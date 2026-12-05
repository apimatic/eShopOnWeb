using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the real host and the Mindbody sandbox (credentials from user-secrets); nothing is stubbed.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesNeedSignIn()
    {
        var response = await Client(null).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesListWithOffsetTimes()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _), text);
                Assert.IsTrue(text.EndsWith("Z") || text.LastIndexOfAny(new[] { '+', '-' }) > 10, "must carry an offset: " + text);
            }
        }
    }

    [TestMethod]
    public async Task ClassesRangeMustBeOrdered()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsRefuseASessionTypeThatIsNotOffered()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsCarryTheSiteOffset()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?sessionTypeId=200&from=2030-01-07&to=2030-01-07");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        Assert.IsTrue(slots[0].GetProperty("startTime").GetString()!.EndsWith("-08:00"));
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var body = new StringContent("{\"classId\":1}", Encoding.UTF8, "application/json");
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/class-bookings", body);
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound, response.StatusCode.ToString());
    }

    [TestMethod]
    public async Task CancellingSomebodyElsesBookingIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/123456789");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
