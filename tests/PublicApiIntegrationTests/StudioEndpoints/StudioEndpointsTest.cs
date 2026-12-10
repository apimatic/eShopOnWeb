using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the Mindbody sandbox: needs the Mindbody:* settings (user-secrets or environment).</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesNeedSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministrators()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
    }

    [TestMethod]
    public async Task ClassTimesCarryAnOffset()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(DateTimeOffset.TryParse(c.GetProperty("startTime").GetString(), out _));
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$"));
        }
    }

    [TestMethod]
    public async Task ReversedRangeIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "must not be before");
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheClientDetails()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("/api/studio/class-bookings", new StringContent("{\"classId\":1}", System.Text.Encoding.UTF8, "application/json"));
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
    }
}
