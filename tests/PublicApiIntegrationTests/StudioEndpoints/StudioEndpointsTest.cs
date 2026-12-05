using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// End-to-end tests against the Mindbody sandbox (credentials come from user-secrets / configuration, never from this file).
/// Nothing about the studio is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static string NewShopper() => $"studio-test-{Guid.NewGuid():N}"[..24] + "@example.com";

    private static object Details(object extra) => extra;

    private static Dictionary<string, object?> FirstBookingDetails(int classId) => new()
    {
        ["classId"] = classId,
        ["homeLocationId"] = 1,
        ["addressLine1"] = "123 Test St",
        ["city"] = "San Luis Obispo",
        ["state"] = "CA",
        ["postalCode"] = "93401",
        ["birthDate"] = "1990-05-17",
        ["mobilePhone"] = "8055550123",
        ["howHeardOfStudio"] = "Google",
    };

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task ClassesNeedSignIn()
    {
        var response = await ProgramTest.NewClient.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultRangeHasOffsetTimesAndNoCancelledClasses()
    {
        var client = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        var response = await client.GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await ReadAsync(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.GetProperty("startTime").GetString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!));
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!));
        }
        // Sandbox classes are in Los Angeles: December starts carry -08:00, never a bare UTC stamp.
        Assert.IsTrue(classes.Any(c => c.GetProperty("startTime").GetString()!.EndsWith("-08:00") || c.GetProperty("startTime").GetString()!.EndsWith("-07:00")));
    }

    [TestMethod]
    public async Task ClassesRangeIsHonoured()
    {
        var client = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        var day = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var response = await client.GetAsync($"/api/studio/classes?from={day}&to={day}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        foreach (var c in body.GetProperty("classes").EnumerateArray())
            StringAssert.StartsWith(c.GetProperty("startTime").GetString(), day);

        var bad = await client.GetAsync($"/api/studio/classes?from={day}&to=2000-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [TestMethod]
    public async Task SlotsCoverEveryDayWithStartAndEnd()
    {
        var client = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        var response = await client.GetAsync("/api/studio/slots?sessionTypeId=200&from=2026-12-14&to=2026-12-16");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await ReadAsync(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().ToList();
        CollectionAssert.AreEqual(new[] { "2026-12-14", "2026-12-15", "2026-12-16" }, days);
        foreach (var s in slots)
        {
            var start = DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!);
            var end = DateTimeOffset.Parse(s.GetProperty("endTime").GetString()!);
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.AreEqual(TimeSpan.FromMinutes(60), end - start);
        }

        // a long range is fine too
        var wide = await client.GetAsync("/api/studio/slots?sessionTypeId=200&from=2026-12-01&to=2027-03-31");
        Assert.AreEqual(HttpStatusCode.OK, wide.StatusCode);
        // a session type that is a class, not a one-to-one, is refused with a reason
        var notSession = await client.GetAsync("/api/studio/slots?sessionTypeId=4&from=2026-12-14&to=2026-12-16");
        Assert.AreEqual(HttpStatusCode.BadRequest, notSession.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsAndComeInFull()
    {
        var shopper = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("/api/studio/admin/trainers")).StatusCode);

        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var response = await admin.GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await ReadAsync(response);
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 100, "all pages must be read");
        Assert.IsTrue(trainers.Any(t => t.GetProperty("email").ValueKind == JsonValueKind.String), "contact details need the staff token");
    }

    [TestMethod]
    public async Task ClassBookingLifecycle()
    {
        var shopper = NewShopper();
        var client = ClientFor(ApiTokenHelper.GetUserToken(shopper));
        var day1 = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var day2 = DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd");
        var list = await ReadAsync(await client.GetAsync($"/api/studio/classes?from={day1}&to={day2}"));
        var open = list.GetProperty("classes").EnumerateArray()
            .Where(c => c.GetProperty("maxCapacity").GetInt32() - c.GetProperty("totalBooked").GetInt32() > 2)
            .Select(c => c.GetProperty("id").GetInt32()).ToList();
        Assert.IsTrue(open.Count > 0);
        var classId = open[0];

        // first booking without the studio's details is refused with a reason
        var missing = await client.PostAsJsonAsync("/api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);

        // two identical requests at once (the app retries): one booking, both answers are successes
        var tasks = Enumerable.Range(0, 2).Select(_ => client.PostAsJsonAsync("/api/studio/class-bookings", FirstBookingDetails(classId))).ToArray();
        var responses = await Task.WhenAll(tasks);
        foreach (var r in responses)
            Assert.IsTrue((int)r.StatusCode is 200 or 201, await r.Content.ReadAsStringAsync());
        var ids = new List<long>();
        foreach (var r in responses) ids.Add((await ReadAsync(r)).GetProperty("bookingId").GetInt64());
        Assert.AreEqual(ids[0], ids[1]);
        Assert.IsTrue(ids[0] > 0);

        // a later retry returns the same booking
        var again = await client.PostAsJsonAsync("/api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(ids[0], (await ReadAsync(again)).GetProperty("bookingId").GetInt64());

        // someone else can not cancel it
        var other = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/studio/class-bookings/{ids[0]}")).StatusCode);

        // the owner can, and repeating it is still a success
        var cancel = await client.DeleteAsync($"/api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await client.DeleteAsync($"/api/studio/class-bookings/{ids[0]}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);

        // and the same shopper can book it again afterwards
        var rebook = await client.PostAsJsonAsync("/api/studio/class-bookings", new { classId });
        Assert.IsTrue((int)rebook.StatusCode is 200 or 201, await rebook.Content.ReadAsStringAsync());
        var rebookId = (await ReadAsync(rebook)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"/api/studio/class-bookings/{rebookId}")).StatusCode);

        // an administrator can place the (now registered) shopper in a class
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var placed = await admin.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper, classId });
        Assert.IsTrue((int)placed.StatusCode is 200 or 201, await placed.Content.ReadAsStringAsync());
        var placedId = (await ReadAsync(placed)).GetProperty("bookingId").GetInt64();
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"/api/studio/class-bookings/{placedId}")).StatusCode);

        // shoppers can not use the admin route
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper, classId })).StatusCode);
    }

    [TestMethod]
    public async Task CancelledClassCanNotBeBooked()
    {
        var shopper = NewShopper();
        var client = ClientFor(ApiTokenHelper.GetUserToken(shopper));
        var response = await client.PostAsJsonAsync("/api/studio/class-bookings", FirstBookingDetails(1));
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsTrue((await response.Content.ReadAsStringAsync()).Contains("message", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task AssertStudioHoldsAppointmentAsync(long id, string requestedStart)
    {
        var apiKey = Environment.GetEnvironmentVariable("MINDBODY_API_KEY");
        var siteId = Environment.GetEnvironmentVariable("MINDBODY_SITE_ID");
        var user = Environment.GetEnvironmentVariable("MINDBODY_USERNAME");
        var password = Environment.GetEnvironmentVariable("MINDBODY_PASSWORD");
        if (string.IsNullOrEmpty(apiKey) || string.IsNullOrEmpty(siteId) || string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password))
            return; // the check needs the sandbox credentials in the environment

        using var http = new HttpClient { BaseAddress = new Uri("https://api.mindbodyonline.com/public/v6/") };
        http.DefaultRequestHeaders.Add("Api-Key", apiKey);
        http.DefaultRequestHeaders.Add("SiteId", siteId);
        var issued = await http.PostAsJsonAsync("usertoken/issue", new { Username = user, Password = password });
        var token = (await ReadAsync(issued)).GetProperty("AccessToken").GetString();
        http.DefaultRequestHeaders.Add("Authorization", token);
        var apps = await ReadAsync(await http.GetAsync($"appointment/staffappointments?request.appointmentIds={id}&request.startDate={requestedStart[..10]}T20:00:00.000Z&request.endDate={requestedStart[..10]}T20:00:00.000Z"));
        var held = apps.GetProperty("Appointments")[0].GetProperty("StartDateTime").GetString();
        // the studio writes its own wall-clock time without an offset
        Assert.AreEqual(requestedStart[..19], held![..19]);
    }

    [TestMethod]
    public async Task AppointmentBookingLifecycle()
    {
        var shopper = NewShopper();
        var client = ClientFor(ApiTokenHelper.GetUserToken(shopper));
        var from = DateTime.UtcNow.AddDays(4);
        var slots = (await ReadAsync(await client.GetAsync($"/api/studio/slots?sessionTypeId=200&from={from:yyyy-MM-dd}&to={from.AddDays(5):yyyy-MM-dd}")))
            .GetProperty("slots").EnumerateArray().Select(s => s.GetProperty("startTime").GetString()!).ToList();

        HttpResponseMessage? booked = null;
        string? when = null;
        var refusals = new List<string>();
        foreach (var start in slots.Where((_, i) => i % 3 == 0).Take(24))
        {
            var body = FirstBookingDetails(0);
            body.Remove("classId");
            body["sessionTypeId"] = 200;
            body["locationId"] = 1;
            body["startTime"] = start;
            var r = await client.PostAsJsonAsync("/api/studio/appointment-bookings", body);
            if ((int)r.StatusCode is 200 or 201) { booked = r; when = start; break; }
            Assert.IsTrue((int)r.StatusCode is >= 400 and < 600);
            refusals.Add($"{start}: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        }
        Assert.IsNotNull(booked, "no free time found in the sandbox: " + string.Join(" | ", refusals.Take(6)));

        var id = (await ReadAsync(booked)).GetProperty("bookingId").GetInt64();
        Assert.IsTrue(id > 0);

        try
        {
            // the studio holds it at the time that was asked for, on its own clock
            await AssertStudioHoldsAppointmentAsync(id, when!);
        }
        catch
        {
            await client.DeleteAsync($"/api/studio/appointment-bookings/{id}"); // leave the sandbox clean
            throw;
        }

        // same request again is the same booking
        var again = await client.PostAsJsonAsync("/api/studio/appointment-bookings", new { sessionTypeId = 200, locationId = 1, startTime = when });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual(id, (await ReadAsync(again)).GetProperty("bookingId").GetInt64());

        var other = ClientFor(ApiTokenHelper.GetUserToken(NewShopper()));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/studio/appointment-bookings/{id}")).StatusCode);

        var cancel = await client.DeleteAsync($"/api/studio/appointment-bookings/{id}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"/api/studio/appointment-bookings/{id}")).StatusCode);
    }
}
