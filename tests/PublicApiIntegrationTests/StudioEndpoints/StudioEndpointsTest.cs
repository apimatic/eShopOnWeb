using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the real Mindbody sandbox (credentials come from the project's user-secrets).
/// Nothing in them stubs Mindbody.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EveryStudioRouteNeedsASignedInUser()
    {
        var client = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/studio/slots?sessionTypeId=23&from=2026-12-14&to=2026-12-14")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/studio/class-bookings", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("/api/studio/class-bookings/1")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/studio/admin/trainers")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesAreForAdministrators()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("/api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("/api/studio/admin/class-bookings", Json("{}"))).StatusCode);
    }

    [TestMethod]
    public async Task ClassesCarryIsoTimesWithAnOffset()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture, DateTimeStyles.None, out _), text);
            }
        }
    }

    [TestMethod]
    public async Task ClassRangeMustNotRunBackwards()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2026-12-12&to=2026-12-11");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsNeedASessionTypeThatIsOneToOne()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("/api/studio/slots?from=2026-12-14&to=2026-12-14")).StatusCode);
        // 4 is a studio (enrollment) session type: it is booked as a class, so it has no one-to-one session times.
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("/api/studio/slots?sessionTypeId=4&from=2026-12-14&to=2026-12-14")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersCarryContactDetailsForAdministrators()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
    }

    [TestMethod]
    public async Task ABookingForAnUnknownClassIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("/api/studio/class-bookings", Json("{\"classId\":1}"));
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    [TestMethod]
    public async Task ACancelOfAnIdThatIsNotTheCallersIsNotFound()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("/api/studio/class-bookings/1.AAAAAAAAAAAAAAAA");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
