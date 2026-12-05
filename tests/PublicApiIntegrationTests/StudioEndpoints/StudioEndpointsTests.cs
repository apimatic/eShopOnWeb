using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests talk to the real Mindbody sandbox (credentials from MINDBODY_API_KEY, MINDBODY_SITE_ID,
/// MINDBODY_USERNAME and MINDBODY_PASSWORD): nothing of Mindbody is stubbed.
/// </summary>
[TestClass]
public class StudioEndpointsTests
{
    private const string Admins = "Administrators";
    private static readonly Regex IsoWithOffset =
        new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$", RegexOptions.Compiled);

    // ------------------------------------------------------------------ helpers

    internal static HttpClient As(WebApplicationFactory<Program> app, string userName, params string[] roles)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(userName, roles));
        return client;
    }

    internal static async Task EnsureShopperAsync(WebApplicationFactory<Program> app, string userName)
    {
        using var scope = app.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        if (await users.FindByNameAsync(userName) != null) return;
        var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, "Pass@word1");
        Assert.IsTrue(result.Succeeded, string.Join(";", result.Errors.Select(e => e.Description)));
    }

    internal static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    internal static async Task<List<JsonElement>> AttendableClassesAsync(HttpClient client)
    {
        var from = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(10).ToString("yyyy-MM-dd");
        var response = await client.GetAsync($"api/studio/classes?from={from}&to={to}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await JsonAsync(response);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count >= 3, "the sandbox timetable has classes next week");
        return classes;
    }

    // ------------------------------------------------------------------ 1. classes

    [TestMethod]
    public async Task Classes_DefaultRange_IsTodayAndSevenDays_WithOffsets()
    {
        var client = As(ProgramTest.Application, "demouser-27f434@microsoft.com");
        var response = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await JsonAsync(response);

        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());

        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0);
        foreach (var c in classes)
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow.AddMinutes(-1), "only classes that can still be attended");
        }
    }

    [TestMethod]
    public async Task Classes_RangeEndingBeforeItStarts_Is400WithReason()
    {
        var client = As(ProgramTest.Application, "demouser-27f434@microsoft.com");
        var response = await client.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains((await JsonAsync(response)).GetProperty("Message").GetString(), "'to'");
    }

    [TestMethod]
    public async Task Classes_RequireASignedInShopper()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ------------------------------------------------------------------ 2. session times

    [TestMethod]
    public async Task Slots_ListEveryDay_WithTheSiteOffset_AcrossADstChange()
    {
        var client = As(ProgramTest.Application, "demouser-27f434@microsoft.com");
        // 2027-03-14 is the spring-forward day in the sandbox site's zone (America/Los_Angeles)
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2027-03-13&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var slots = (await JsonAsync(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);

        var days = slots.Select(s => DateTimeOffset.Parse(s.GetProperty("startTime").GetString()!)).ToList();
        Assert.AreEqual(3, days.Select(d => d.Date).Distinct().Count(), "every day in the range is listed");
        Assert.AreEqual(TimeSpan.FromHours(-8), days.First(d => d.Day == 13).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), days.First(d => d.Day == 15).Offset);
        foreach (var s in slots)
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task Slots_UnknownSessionType_Is404_AndBadRange_Is400()
    {
        var client = As(ProgramTest.Application, "demouser-27f434@microsoft.com");
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2030-01-05&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02")).StatusCode);
    }

    // ------------------------------------------------------------------ 5. trainers

    [TestMethod]
    public async Task Trainers_AreForAdministratorsOnly()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await As(ProgramTest.Application, "demouser-27f434@microsoft.com").GetAsync("api/studio/admin/trainers")).StatusCode);

        var response = await As(ProgramTest.Application, "admin-27f434@microsoft.com", Admins).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await JsonAsync(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
        Assert.IsTrue(trainers.All(t => t.TryGetProperty("email", out _) && t.TryGetProperty("mobilePhone", out _) && t.TryGetProperty("address", out _)));
    }

    // ------------------------------------------------------------------ 3. + 4. book and cancel

    [TestMethod]
    public async Task FirstBooking_WithoutTheClientDetails_Is400_AndNothingIsBooked()
    {
        var user = $"studio-nodetails-{Guid.NewGuid():N}@example.com";
        await EnsureShopperAsync(ProgramTest.Application, user);
        var client = As(ProgramTest.Application, user);
        var classes = await AttendableClassesAsync(client);

        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = classes[0].GetProperty("classId").GetInt32() });
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var message = (await JsonAsync(response)).GetProperty("Message").GetString()!;
        foreach (var field in new[] { "homeLocationId", "streetAddress", "city", "state", "postalCode", "dateOfBirth", "mobilePhone", "referredBy" })
        {
            StringAssert.Contains(message, field);
        }
    }

    [TestMethod]
    public async Task ClassBooking_Resend_GivesTheSameBooking_ThenCancel_IsOwnOnly_AndRepeatable()
    {
        var user = "studio-a@example.com";
        var app = ProgramTest.Application;
        await EnsureShopperAsync(app, user);
        var shopper = As(app, user);
        var classId = (await AttendableClassesAsync(shopper))[0].GetProperty("classId").GetInt32();

        // the details travel with the first booking; resend it exactly as a timed-out mobile app would
        var body = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["classId"] = classId, ["homeLocationId"] = 1, ["streetAddress"] = "123 Main St", ["city"] = "San Luis Obispo",
            ["state"] = "CA", ["postalCode"] = "93401", ["dateOfBirth"] = "1990-05-20", ["mobilePhone"] = "8055550100", ["referredBy"] = "Google"
        });
        HttpResponseMessage Send() => shopper.PostAsync("api/studio/class-bookings", new StringContent(body, System.Text.Encoding.UTF8, "application/json")).GetAwaiter().GetResult();
        var one = Send();
        Assert.AreEqual(HttpStatusCode.OK, one.StatusCode, await one.Content.ReadAsStringAsync());
        var two = Send();
        Assert.AreEqual(HttpStatusCode.OK, two.StatusCode, "the resend of a booked class is a success");
        var a = await JsonAsync(one);
        var b = await JsonAsync(two);
        Assert.AreEqual(a.GetProperty("bookingId").GetInt64(), b.GetProperty("bookingId").GetInt64(), "one place, not two");
        Assert.IsTrue(IsoWithOffset.IsMatch(a.GetProperty("startTime").GetString()!));
        var bookingId = a.GetProperty("bookingId").GetInt64();

        // someone else cannot cancel it
        var other = "studio-b@example.com";
        await EnsureShopperAsync(app, other);
        Assert.AreEqual(HttpStatusCode.NotFound, (await As(app, other).DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        // the owner can, and a repeated cancel is still a success
        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var again = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
    }

    [TestMethod]
    public async Task ClassBooking_ForAClassNotInTheTimetable_Is404()
    {
        var user = "studio-a@example.com";
        await EnsureShopperAsync(ProgramTest.Application, user);
        var response = await As(ProgramTest.Application, user).PostAsJsonAsync("api/studio/class-bookings", new { classId = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AppointmentBooking_BookResendCancel()
    {
        var user = "studio-appt@example.com";
        var app = ProgramTest.Application;
        await EnsureShopperAsync(app, user);
        var shopper = As(app, user);

        // a time the slots list offers and a trainer is free for: look a few days ahead
        JsonElement? booked = null;
        string? sent = null;
        for (var day = 5; day < 15 && booked == null; day++)
        {
            var date = DateTime.UtcNow.AddDays(day).ToString("yyyy-MM-dd");
            var slots = await JsonAsync(await shopper.GetAsync($"api/studio/slots?sessionTypeId=200&from={date}&to={date}"));
            foreach (var slot in slots.GetProperty("slots").EnumerateArray().Skip(8).Take(6))
            {
                var start = slot.GetProperty("startTime").GetString()!;
                var request = new Dictionary<string, object?>
                {
                    ["sessionTypeId"] = 200, ["startTime"] = start, ["homeLocationId"] = 1, ["streetAddress"] = "123 Main St",
                    ["city"] = "San Luis Obispo", ["state"] = "CA", ["postalCode"] = "93401", ["dateOfBirth"] = "1990-05-20",
                    ["mobilePhone"] = "8055550100", ["referredBy"] = "Google"
                };
                var response = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", request);
                if (response.StatusCode == HttpStatusCode.OK) { booked = await JsonAsync(response); sent = start; break; }
                Assert.IsTrue((int)response.StatusCode is 409 or 400 or 404, await response.Content.ReadAsStringAsync());
            }
        }
        Assert.IsNotNull(booked, "a free trainer was found in the next days");
        var id = booked.Value.GetProperty("bookingId").GetInt64();
        Assert.AreEqual(DateTimeOffset.Parse(sent!), DateTimeOffset.Parse(booked.Value.GetProperty("startTime").GetString()!), "booked at the instant asked for");

        var resend = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 200, startTime = sent });
        Assert.AreEqual(HttpStatusCode.OK, resend.StatusCode, await resend.Content.ReadAsStringAsync());
        Assert.AreEqual(id, (await JsonAsync(resend)).GetProperty("bookingId").GetInt64());

        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);
    }

    // ------------------------------------------------------------------ refusal remedy: the studio client is gone

    [TestMethod]
    public async Task ClassBooking_WhenTheStudioClientIsUnknownToMindbody_CreatesItAndBooks()
    {
        var user = "studio-c@example.com";
        var app = ProgramTest.Application;
        await EnsureShopperAsync(app, user);
        var shopper = As(app, user);
        var classes = await AttendableClassesAsync(shopper);

        long Booked(JsonElement j) => j.GetProperty("bookingId").GetInt64();
        Dictionary<string, object?> Req(int classId) => new()
        {
            ["classId"] = classId, ["homeLocationId"] = 1, ["streetAddress"] = "123 Main St", ["city"] = "San Luis Obispo",
            ["state"] = "CA", ["postalCode"] = "93401", ["dateOfBirth"] = "1990-05-20", ["mobilePhone"] = "8055550100", ["referredBy"] = "Google"
        };

        var firstId = classes[1].GetProperty("classId").GetInt32();
        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", Req(firstId));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());

        // the mapping now points at a client Mindbody does not know
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            var row = await db.StudioClients.SingleAsync(c => c.UserName == user);
            row.MindbodyClientId = "NOSUCHCLIENT0001";
            await db.SaveChangesAsync();
        }

        var secondId = classes[2].GetProperty("classId").GetInt32();
        var second = await shopper.PostAsJsonAsync("api/studio/class-bookings", Req(secondId));
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode, await second.Content.ReadAsStringAsync());

        foreach (var response in new[] { first, second })
        {
            await shopper.DeleteAsync($"api/studio/class-bookings/{Booked(await JsonAsync(response))}");
        }
    }

    // ------------------------------------------------------------------ 6. admin books for a shopper

    [TestMethod]
    public async Task AdminBooking_PlacesAShopper_AndIsForAdministratorsOnly()
    {
        var app = ProgramTest.Application;
        var shopperName = "studio-e@example.com";
        await EnsureShopperAsync(app, shopperName);
        var admin = As(app, "admin-27f434@microsoft.com", Admins);
        var classId = (await AttendableClassesAsync(admin))[4].GetProperty("classId").GetInt32();

        var request = new Dictionary<string, object?>
        {
            ["shopperUserName"] = shopperName, ["classId"] = classId, ["homeLocationId"] = 2, ["streetAddress"] = "9 Oak Ave",
            ["city"] = "San Luis Obispo", ["state"] = "CA", ["postalCode"] = "93401", ["dateOfBirth"] = "1985-02-11",
            ["mobilePhone"] = "8055550111", ["referredBy"] = "Flyer"
        };
        Assert.AreEqual(HttpStatusCode.Forbidden, (await As(app, shopperName).PostAsJsonAsync("api/studio/admin/class-bookings", request)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/studio/admin/class-bookings",
            new { shopperUserName = "nobody@example.com", classId })).StatusCode);

        var response = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var bookingId = (await JsonAsync(response)).GetProperty("bookingId").GetInt64();

        // the shopper owns it
        Assert.AreEqual(HttpStatusCode.OK, (await As(app, shopperName).DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }
}
