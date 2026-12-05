using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Runs against the real app and the Mindbody sandbox (settings come from user-secrets or the environment).</summary>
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
    public async Task ClassesCarryUtcOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _), text);
                Assert.IsTrue(text.EndsWith('Z') || text[^6] is '+' or '-', $"{text} has no UTC offset");
            }
        }
    }

    [TestMethod]
    public async Task SlotsRefuseAReversedRange()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken())
            .GetAsync("api/studio/slots?sessionTypeId=23&from=2030-01-02&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task FirstBookingWithoutDetailsIsRefusedWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/class-bookings",
            new StringContent("{\"classId\":0}", System.Text.Encoding.UTF8, "application/json"));
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(await response.Content.ReadAsStringAsync()));
    }
}
