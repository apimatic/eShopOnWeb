using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the real Mindbody sandbox; credentials come from user-secrets / environment (Mindbody:*).</summary>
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
    public async Task ClassesCarryIsoTimesWithOffset()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            Assert.IsTrue(DateTimeOffset.TryParse(start, out _));
            Assert.IsTrue(start.EndsWith("Z") || start[^6] == '+' || start[^6] == '-', start);
        }
    }

    [TestMethod]
    public async Task InvalidRangeIsAClientError()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes?from=2026-12-20&to=2026-12-10");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var user = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, user.StatusCode);

        var admin = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, admin.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingWithoutDetailsIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("/api/studio/class-bookings",
            new StringContent("{\"classId\":1}", System.Text.Encoding.UTF8, "application/json"));
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500);
    }
}
