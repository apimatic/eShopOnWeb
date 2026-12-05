using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient Client(string? token)
    {
        var client = ProgramTest.NewClient;
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    [TestMethod]
    [DataRow("GET", "api/studio/classes")]
    [DataRow("GET", "api/studio/slots?sessionTypeId=1&from=2030-01-01&to=2030-01-02")]
    [DataRow("POST", "api/studio/class-bookings")]
    [DataRow("DELETE", "api/studio/class-bookings/abc")]
    [DataRow("GET", "api/studio/admin/trainers")]
    public async Task RequiresSignIn(string method, string url)
    {
        var response = await Client(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    [DataRow("GET", "api/studio/admin/trainers")]
    [DataRow("POST", "api/studio/admin/class-bookings")]
    public async Task StaffFeaturesAreForAdministratorsOnly(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task RefusesAnUnknownBookingWithAReason()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/does-not-exist");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual("booking_not_found", body.RootElement.GetProperty("code").GetString());
    }

    [TestMethod]
    public async Task ClassesAreListedWithOffsetTimes()
    {
        if (!ProgramTest.HasMindbodyCredentials)
        {
            Assert.Inconclusive("The MINDBODY_* sandbox variables are not set.");
        }

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in body.RootElement.GetProperty("classes").EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            Assert.IsTrue(DateTimeOffset.TryParse(start, out _), start);
            Assert.IsTrue(start.EndsWith('Z') || start[^6] is '+' or '-', $"{start} has no offset");
            Assert.IsTrue(c.GetProperty("endTime").GetString()!.Length > 19);
        }
    }

    [TestMethod]
    public async Task RejectsAReversedRange()
    {
        if (!ProgramTest.HasMindbodyCredentials)
        {
            Assert.Inconclusive("The MINDBODY_* sandbox variables are not set.");
        }

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/classes?from=2030-02-01&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
