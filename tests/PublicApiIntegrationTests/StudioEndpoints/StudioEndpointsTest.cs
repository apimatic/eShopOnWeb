using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>These run against the Mindbody sandbox: the studio endpoints do not work without it.</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesListsTimesWithUtcOffset()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _), text);
                Assert.IsTrue(text.EndsWith("Z") || System.Text.RegularExpressions.Regex.IsMatch(text, @"[+-]\d\d:\d\d$"), $"{text} has no UTC offset");
            }
        }
    }

    [TestMethod]
    public async Task ClassesRefuseAnUpsideDownRange()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2030-02-02&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsRefuseASessionTypeThatIsNotOneToOne()
    {
        // 9 is a class type in the sandbox
        var response = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?sessionTypeId=9&from=2030-02-01&to=2030-02-01");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await As(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await As(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/admin/class-bookings", Json("{\"shopper\":\"x\",\"classId\":1}"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task BookingAnUnknownClassIsA4xxWithAReason()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/studio/class-bookings", Json("{\"classId\":1}"));
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(await response.Content.ReadAsStringAsync()));
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesBookingIsRefused()
    {
        var response = await As(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
