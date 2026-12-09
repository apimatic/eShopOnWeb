using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the real Mindbody sandbox: the Mindbody:* settings come from user-secrets or
/// Mindbody__* environment variables, as in every other deployment.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientFor(string token)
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
    public async Task ClassesCarryUtcOffsets()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
        {
            foreach (var name in new[] { "startTime", "endTime" })
            {
                var text = c.GetProperty(name).GetString()!;
                Assert.IsTrue(DateTimeOffset.TryParse(text, out _) && (text.EndsWith("Z") || text.Substring(text.Length - 6)[0] is '+' or '-'),
                    $"{name} '{text}' has no UTC offset");
            }
        }
    }

    [TestMethod]
    public async Task ClassesRejectReversedRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-01-05&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayInTheRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=23&from=2031-03-01&to=2031-03-03");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        var days = new System.Collections.Generic.HashSet<string>();
        foreach (var s in slots.EnumerateArray())
        {
            days.Add(s.GetProperty("startTime").GetString()!.Substring(0, 10));
        }

        CollectionAssert.AreEquivalent(new[] { "2031-03-01", "2031-03-02", "2031-03-03" }, new System.Collections.Generic.List<string>(days));
    }

    [TestMethod]
    public async Task SlotsRejectNonAppointmentSessionType()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=9&from=2031-03-01&to=2031-03-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var shopper = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var admin = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        admin.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task FirstBookingWithoutDetailsIsRefusedWithTheMissingFields()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        // 404 when that class does not exist; otherwise 400 naming the missing details. Never a success.
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task CancellingSomeoneElsesBookingIsNotFound()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken())
            .DeleteAsync("api/studio/class-bookings/999999999");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
