using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests call the real Mindbody sandbox (credentials come from user-secrets, Mindbody:*); nothing is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientWith(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    [DataRow("api/studio/classes")]
    [DataRow("api/studio/slots?sessionTypeId=200&from=2027-01-04&to=2027-01-04")]
    [DataRow("api/studio/admin/trainers")]
    public async Task RequiresAToken(string url)
    {
        var response = await ProgramTest.NewClient.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/admin/class-bookings",
            new StringContent("{\"shopper\":\"demouser-bb6163@microsoft.com\",\"classId\":1}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsTrainersWithContactDetailsForAnAdministrator()
    {
        var response = await ClientWith(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("items");
        Assert.IsTrue(items.GetArrayLength() > 0);
        var anyContact = false;
        foreach (var t in items.EnumerateArray())
            anyContact |= t.GetProperty("email").ValueKind == JsonValueKind.String || t.GetProperty("homePhone").ValueKind == JsonValueKind.String;
        Assert.IsTrue(anyContact, "no trainer carried contact details");
    }

    [TestMethod]
    public async Task ClassTimesCarryAnOffsetAndStayInTheRequestedRange()
    {
        var client = ClientWith(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/classes");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var c in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            // ISO-8601 with an explicit offset ("-08:00" / "Z"), never an offset-less time
            var start = c.GetProperty("startTime").GetString()!;
            Assert.IsTrue(DateTimeOffset.TryParse(start, out var s), start);
            Assert.IsTrue(start.EndsWith('Z') || start[^6] is '+' or '-', start);
            Assert.IsTrue(c.GetProperty("endTime").GetDateTimeOffset() > s);
            Assert.IsTrue(s > DateTimeOffset.UtcNow.AddMinutes(-1), "a class that already started was listed");
            Assert.IsTrue(s < DateTimeOffset.UtcNow.AddDays(9), "a class beyond today + 7 days was listed");
        }
    }

    [TestMethod]
    public async Task SlotsCoverEveryDayBetweenTwoDates()
    {
        var client = ClientWith(ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2027-01-04&to=2027-01-06");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var days = new System.Collections.Generic.HashSet<string>();
        foreach (var s in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var start = s.GetProperty("startTime").GetDateTimeOffset();
            Assert.IsTrue(s.GetProperty("endTime").GetDateTimeOffset() > start);
            days.Add(s.GetProperty("startTime").GetString()![..10]);
        }
        CollectionAssert.AreEquivalent(new[] { "2027-01-04", "2027-01-05", "2027-01-06" }, new System.Collections.Generic.List<string>(days));
    }

    [TestMethod]
    public async Task AnUnknownSessionTypeIsRefusedWithAReason()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/slots?sessionTypeId=987654&from=2027-01-04&to=2027-01-04");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "987654");
    }

    [TestMethod]
    public async Task AFirstBookingWithoutDetailsIsRefusedNamingWhatIsMissing()
    {
        var token = ApiTokenHelper.GetNormalUserToken();
        var client = ClientWith(token);
        var list = await client.GetAsync("api/studio/classes");
        list.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var first = doc.RootElement.GetProperty("items")[0].GetProperty("classId").GetInt32();

        var response = await client.PostAsync("api/studio/class-bookings",
            new StringContent("{\"classId\":" + first + "}", System.Text.Encoding.UTF8, "application/json"));
        // 422 when this shopper has no studio client yet; 200 when an earlier run already created it
        Assert.IsTrue(response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.OK, response.StatusCode.ToString());
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "dateOfBirth");
    }

    [TestMethod]
    public async Task ANonexistentBookingCannotBeCancelled()
    {
        var response = await ClientWith(ApiTokenHelper.GetNormalUserToken()).DeleteAsync("api/studio/class-bookings/1");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
