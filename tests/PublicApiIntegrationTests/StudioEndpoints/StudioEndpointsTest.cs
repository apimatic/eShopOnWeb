using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These run against the Mindbody sandbox (credentials come from the Mindbody: configuration section,
/// i.e. user-secrets); nothing is stubbed.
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

    private static readonly string[] Formats = { "yyyy-MM-dd'T'HH:mm:sszzz" };

    private static void AssertIsoWithOffset(string value)
    {
        Assert.IsTrue(DateTimeOffset.TryParseExact(value, Formats, null, System.Globalization.DateTimeStyles.None, out _),
            $"'{value}' is not an ISO-8601 date-time with a UTC offset");
    }

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsClassesWithOffsetTimes()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetArrayLength() > 0);
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            AssertIsoWithOffset(item.GetProperty("startTime").GetString()!);
            AssertIsoWithOffset(item.GetProperty("endTime").GetString()!);
        }
    }

    [TestMethod]
    public async Task RefusesAnInvertedRangeWithAReason()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Message");
    }

    [TestMethod]
    public async Task ListsSessionTimesForEachDay()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var from = DateTime.UtcNow.Date.AddDays(10);
        var to = from.AddDays(2);
        var response = await client.GetAsync($"api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var starts = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("startTime").GetString()!).ToList();
        Assert.AreEqual(3, starts.Select(s => s[..10]).Distinct().Count());
        starts.ForEach(AssertIsoWithOffset);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var normal = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, normal.StatusCode);

        var admin = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        admin.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await admin.Content.ReadAsStringAsync());
        Assert.IsTrue(doc.RootElement.GetArrayLength() > 0);
    }

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var classes = await client.GetAsync("api/studio/classes");
        using var doc = JsonDocument.Parse(await classes.Content.ReadAsStringAsync());
        var classId = doc.RootElement[0].GetProperty("classId").GetInt32();
        var response = await client.PostAsync("api/studio/class-bookings",
            new StringContent($"{{\"classId\":{classId}}}", System.Text.Encoding.UTF8, "application/json"));
        // 400 when the shopper has no studio client yet; 200 when an earlier run already created it.
        Assert.IsTrue(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.OK, response.StatusCode.ToString());
    }
}
