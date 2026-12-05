using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// End-to-end tests against the Mindbody sandbox (credentials come from user-secrets / the Mindbody__* environment variables).
/// </summary>
[TestClass]
public class StudioSandboxTests
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}([+-]\d{2}:\d{2})$");

    private static string Token(string name, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, name) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)), SecurityAlgorithms.HmacSha256Signature),
        };
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    private static HttpClient As(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object o) => new(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Body(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [TestMethod]
    public async Task Studio_requires_a_signed_in_user_and_admins_for_staff_features()
    {
        var anonymous = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/studio/classes")).StatusCode);

        var shopper = As(Token("shopper-" + Guid.NewGuid().ToString("N") + "@example.com"));
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/studio/admin/class-bookings", Json(new { shopper = "x", classId = 1 }))).StatusCode);
    }

    [TestMethod]
    public async Task Classes_default_range_and_slots_return_times_with_utc_offsets()
    {
        var client = As(Token("shopper-" + Guid.NewGuid().ToString("N") + "@example.com"));

        var res = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode, await res.Content.ReadAsStringAsync());
        var classes = (await Body(res)).GetProperty("classes");
        foreach (var c in classes.EnumerateArray())
        {
            // the studio is in America/Los_Angeles
            StringAssert.Matches(c.GetProperty("startTime").GetString()!, new Regex(@"-0[78]:00$"));
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("startTime").GetString()!), c.ToString());
            Assert.IsTrue(IsoWithOffset.IsMatch(c.GetProperty("endTime").GetString()!), c.ToString());
        }

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=2026-12-10&to=2026-12-01")).StatusCode);

        // 60 Min 1on1: a range wider than any API window, answered without trainers being checked
        res = await client.GetAsync("api/studio/slots?sessionTypeId=200&from=2027-01-01&to=2027-03-15");
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode, await res.Content.ReadAsStringAsync());
        var slots = (await Body(res)).GetProperty("slots");
        Assert.AreEqual(31 * 74, slots.GetArrayLength());
        Assert.IsTrue(slots[0].GetProperty("startTime").GetString()!.StartsWith("2027-01-01T06:00:00-08:00"));
        Assert.IsTrue(slots[0].GetProperty("endTime").GetString()!.StartsWith("2027-01-01T07:00:00-08:00"));

        // a class session type is not a one-to-one session type
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=4&from=2027-01-01&to=2027-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?from=2027-01-01&to=2027-01-02")).StatusCode);
    }

    [TestMethod]
    public async Task A_shopper_books_and_cancels_a_class_once_even_when_the_app_resends()
    {
        var name = "shopper-" + Guid.NewGuid().ToString("N") + "@example.com";
        var client = As(Token(name));

        var list = await Body(await client.GetAsync("api/studio/classes?from=" + DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd") + "&to=" + DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd")));
        var classId = list.GetProperty("classes").EnumerateArray().First().GetProperty("classId").GetInt32();

        // first booking without the new-client details is refused with the reason
        var refused = await client.PostAsync("api/studio/class-bookings", Json(new { classId }));
        Assert.AreEqual(HttpStatusCode.BadRequest, refused.StatusCode);
        StringAssert.Contains((await Body(refused)).GetProperty("message").GetString(), "dateOfBirth");

        var details = new
        {
            classId,
            homeLocationId = 1,
            streetAddress = "1 Main St",
            city = "Austin",
            state = "TX",
            postalCode = "78701",
            dateOfBirth = "1990-05-06",
            mobilePhone = "5125550100",
            referredBy = "Google",
        };

        // the app resends because it got no answer in time: both requests are successes with the same booking
        var both = await Task.WhenAll(client.PostAsync("api/studio/class-bookings", Json(details)), client.PostAsync("api/studio/class-bookings", Json(details)));
        foreach (var r in both) Assert.IsTrue(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        var first = await Body(both[0]);
        var second = await Body(both[1]);
        Assert.AreEqual(first.GetProperty("bookingId").GetString(), second.GetProperty("bookingId").GetString());
        Assert.IsTrue(IsoWithOffset.IsMatch(first.GetProperty("startTime").GetString()!));

        var again = await client.PostAsync("api/studio/class-bookings", Json(new { classId }));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var bookingId = first.GetProperty("bookingId").GetString();
        Assert.AreEqual(bookingId, (await Body(again)).GetProperty("bookingId").GetString());

        // someone else cannot cancel it
        var stranger = As(Token("stranger-" + Guid.NewGuid().ToString("N") + "@example.com"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);

        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        var cancelAgain = await client.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);

        // after a cancellation the same class can be booked again
        var rebook = await client.PostAsync("api/studio/class-bookings", Json(new { classId }));
        Assert.IsTrue(rebook.IsSuccessStatusCode, await rebook.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/class-bookings/{(await Body(rebook)).GetProperty("bookingId").GetString()}")).StatusCode);
    }

    [TestMethod]
    public async Task A_shopper_books_and_cancels_a_one_to_one_session()
    {
        var name = "shopper-" + Guid.NewGuid().ToString("N") + "@example.com";
        var client = As(Token(name));

        var day = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var slots = (await Body(await client.GetAsync($"api/studio/slots?sessionTypeId=200&from={day}&to={day}"))).GetProperty("slots");

        var details = new Dictionary<string, object>
        {
            ["sessionTypeId"] = 200,
            ["homeLocationId"] = 2,
            ["streetAddress"] = "1 Main St",
            ["city"] = "Austin",
            ["state"] = "TX",
            ["postalCode"] = "78701",
            ["dateOfBirth"] = "1990-05-06",
            ["mobilePhone"] = "5125550100",
            ["referredBy"] = "Flyer",
        };

        JsonElement? booked = null;
        foreach (var slot in slots.EnumerateArray())
        {
            details["startTime"] = slot.GetProperty("startTime").GetString()!;
            var res = await client.PostAsync("api/studio/appointment-bookings", Json(details));
            if (res.IsSuccessStatusCode) { booked = await Body(res); break; }
            Assert.AreEqual(HttpStatusCode.Conflict, res.StatusCode, await res.Content.ReadAsStringAsync());
        }
        Assert.IsNotNull(booked, "no bookable time was found");
        // the session starts exactly when it was asked for
        Assert.AreEqual(details["startTime"], booked!.Value.GetProperty("startTime").GetString());

        var resend = await client.PostAsync("api/studio/appointment-bookings", Json(details));
        Assert.AreEqual(HttpStatusCode.OK, resend.StatusCode, await resend.Content.ReadAsStringAsync());
        var bookingId = booked.Value.GetProperty("bookingId").GetString();
        Assert.AreEqual(bookingId, (await Body(resend)).GetProperty("bookingId").GetString());

        var stranger = As(Token("stranger-" + Guid.NewGuid().ToString("N") + "@example.com"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);

        var cancel = await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task Front_desk_lists_trainers_and_books_a_shopper_into_a_class()
    {
        var admin = As(ApiTokenHelper.GetAdminUserToken());
        var res = await admin.GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, res.StatusCode, await res.Content.ReadAsStringAsync());
        var trainers = (await Body(res)).GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
        Assert.IsFalse(trainers[0].TryGetProperty("defaultClassPayRate", out _));

        var name = "shopper-" + Guid.NewGuid().ToString("N") + "@example.com";
        var shopper = As(Token(name));
        var from = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(9).ToString("yyyy-MM-dd");
        var classes = (await Body(await shopper.GetAsync($"api/studio/classes?from={from}&to={to}"))).GetProperty("classes").EnumerateArray().Take(2).ToList();

        // the shopper has to be a studio client first
        var notClient = await admin.PostAsync("api/studio/admin/class-bookings", Json(new { shopper = "nobody@example.com", classId = classes[0].GetProperty("classId").GetInt32() }));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, notClient.StatusCode);

        // a seeded eShop identity becomes a studio client with its first booking...
        var seeded = As(Token("demouser-a76747@microsoft.com"));
        var first = await seeded.PostAsync("api/studio/class-bookings", Json(new
        {
            classId = classes[0].GetProperty("classId").GetInt32(),
            homeLocationId = 1, streetAddress = "1 Main St", city = "Austin", state = "TX", postalCode = "78701",
            dateOfBirth = "1990-05-06", mobilePhone = "5125550100", referredBy = "Google",
        }));
        Assert.IsTrue(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());

        // ...and the front desk can then place them in another class, any number of times
        var booking = await admin.PostAsync("api/studio/admin/class-bookings", Json(new { shopper = "demouser-a76747@microsoft.com", classId = classes[1].GetProperty("classId").GetInt32() }));
        Assert.IsTrue(booking.IsSuccessStatusCode, await booking.Content.ReadAsStringAsync());
        var again = await admin.PostAsync("api/studio/admin/class-bookings", Json(new { shopper = "demouser-a76747@microsoft.com", classId = classes[1].GetProperty("classId").GetInt32() }));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode, await again.Content.ReadAsStringAsync());
        Assert.AreEqual((await Body(booking)).GetProperty("bookingId").GetString(), (await Body(again)).GetProperty("bookingId").GetString());

        foreach (var r in new[] { first, booking })
            await seeded.DeleteAsync("api/studio/class-bookings/" + (await Body(r)).GetProperty("bookingId").GetString());
    }
}
