using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the real Mindbody sandbox (credentials come from user-secrets / environment, never from the repo).</summary>
[TestClass]
public class StudioEndpointsTest
{
    private static System.Net.Http.HttpClient Client(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/admin/class-bookings",
            new System.Net.Http.StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ReversedRangeIsABadRequestWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "must not be before");
    }

    [TestMethod]
    public async Task ClassTimesCarryTheirUtcOffset()
    {
        var from = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync($"api/studio/classes?from={from}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            Assert.IsTrue(DateTimeOffset.TryParseExact(c.GetProperty("startTime").GetString(), "yyyy-MM-ddTHH:mm:sszzz",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
            Assert.IsTrue(DateTimeOffset.TryParseExact(c.GetProperty("endTime").GetString(), "yyyy-MM-ddTHH:mm:sszzz",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
        }
    }

    [TestMethod]
    public async Task SlotsNeedASessionType()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
