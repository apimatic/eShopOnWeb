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
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// End-to-end tests of the studio endpoints against the Mindbody SANDBOX (credentials from the
/// MINDBODY_* environment variables). Nothing here stubs Mindbody.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2}$");

    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>A fresh shopper (unique email, confirmed) so every run starts from "never booked".</summary>
    private static async Task<(string UserName, HttpClient Client)> NewShopperAsync()
    {
        var name = $"shopper-{Guid.NewGuid():N}@example.com";
        using var scope = ProgramTest.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var result = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name, EmailConfirmed = true }, "Pass@word1");
        Assert.IsTrue(result.Succeeded, string.Join(",", result.Errors.Select(e => e.Description)));
        return (name, ClientFor(ApiTokenHelper.GetToken(name)));
    }

    private static object Details(int classId, string name) => new
    {
        classId,
        firstName = "Test",
        lastName = "Shopper" + name.Substring(8, 8),
        homeLocationId = 1,
        addressLine1 = "1 Test Street",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        birthDate = "1990-04-12",
        mobilePhone = "8055550100",
        referralSource = "Google",
    };

    private sealed record ClassItem(int ClassId, string StartTime, string EndTime, int? SpotsLeft);
    private sealed record ClassList(List<ClassItem> Classes, bool IsComplete);
    private sealed record Booking(long BookingId, string Kind, int? ClassId, string StartTime, string EndTime, string Status);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static async Task<T> ReadAsync<T>(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(text, Json)!;
    }

    private static async Task<List<ClassItem>> BookableClassesAsync(HttpClient client)
    {
        var r = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        return (await ReadAsync<ClassList>(r)).Classes;
    }

    // ------------------------------------------------------------------ classes

    [TestMethod]
    public async Task ClassesRequireSignIn()
    {
        var r = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndNextSevenDays()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var r = await client.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var list = await ReadAsync<ClassList>(r);
        Assert.IsTrue(list.Classes.Count > 0, "the sandbox has classes in the next week");
        Assert.IsTrue(list.IsComplete);

        var la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, la).DateTime);
        DateTimeOffset previous = DateTimeOffset.MinValue;
        foreach (var c in list.Classes)
        {
            StringAssert.Matches(c.StartTime, IsoWithOffset);
            StringAssert.Matches(c.EndTime, IsoWithOffset);
            var start = DateTimeOffset.Parse(c.StartTime);
            var end = DateTimeOffset.Parse(c.EndTime);
            Assert.IsTrue(end > start);
            Assert.IsTrue(start > DateTimeOffset.UtcNow, "only classes that can still be attended");
            Assert.IsTrue(start >= previous, "sorted by start");
            previous = start;
            // the offset is the site's (Pacific): -08:00 or -07:00, never the server's
            Assert.IsTrue(c.StartTime.EndsWith("-08:00") || c.StartTime.EndsWith("-07:00"), c.StartTime);
            var day = DateOnly.FromDateTime(start.DateTime);
            Assert.IsTrue(day >= today && day <= today.AddDays(7), c.StartTime);
        }
    }

    [TestMethod]
    public async Task ClassesForExplicitRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var from = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var r = await client.GetAsync($"api/studio/classes?from={from}&to={from}");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var list = await ReadAsync<ClassList>(r);
        Assert.IsTrue(list.Classes.All(c => c.StartTime.StartsWith(from) || c.StartTime.StartsWith(DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd")) || c.StartTime.StartsWith(DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd"))));
    }

    [TestMethod]
    public async Task ClassesRejectBadRanges()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=2030-01-01&to=2031-01-01")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/classes?from=notadate")).StatusCode);
    }

    // ------------------------------------------------------------------ slots

    [TestMethod]
    public async Task SlotsNeedSessionTypeAndRange()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.GetAsync("api/studio/slots?sessionTypeId=41")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/studio/slots?sessionTypeId=999999&from=2030-01-01&to=2030-01-02")).StatusCode);
    }

    [TestMethod]
    public async Task SlotsForAnAppointmentType()
    {
        var client = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var from = DateTime.UtcNow.AddDays(1).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var r = await client.GetAsync($"api/studio/slots?sessionTypeId=41&from={from}&to={to}");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        foreach (var slot in doc.RootElement.GetProperty("slots").EnumerateArray())
        {
            StringAssert.Matches(slot.GetProperty("startTime").GetString()!, IsoWithOffset);
            StringAssert.Matches(slot.GetProperty("endTime").GetString()!, IsoWithOffset);
        }
    }

    // ------------------------------------------------------------------ booking and cancelling

    [TestMethod]
    public async Task FirstBookingNeedsClientDetails()
    {
        var (_, client) = await NewShopperAsync();
        var classes = await BookableClassesAsync(client);
        var r = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = classes[0].ClassId });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), "client_details_required");
    }

    [TestMethod]
    public async Task BookRetryAndCancelAClass()
    {
        var (name, client) = await NewShopperAsync();
        var classes = await BookableClassesAsync(client);
        Assert.IsTrue(classes.Count > 1);

        HttpResponseMessage? first = null;
        ClassItem? chosen = null;
        foreach (var candidate in classes.Where(c => c.SpotsLeft is null or > 2).Take(8))
        {
            first = await client.PostAsJsonAsync("api/studio/class-bookings", Details(candidate.ClassId, name));
            if (first.StatusCode == HttpStatusCode.Created) { chosen = candidate; break; }
            // a class the studio will not take an unpaid booking for: try the next
            var text = await first.Content.ReadAsStringAsync();
            Console.WriteLine($"class {candidate.ClassId}: {(int)first.StatusCode} {text}");
        }
        Assert.IsNotNull(chosen, "no sandbox class accepted a booking");
        var booking = await ReadAsync<Booking>(first!);
        Assert.AreEqual("class", booking.Kind);
        Assert.AreEqual(chosen.ClassId, booking.ClassId);
        StringAssert.Matches(booking.StartTime, IsoWithOffset);
        StringAssert.Matches(booking.EndTime, IsoWithOffset);
        Assert.AreEqual(DateTimeOffset.Parse(chosen.StartTime), DateTimeOffset.Parse(booking.StartTime));

        try
        {
            // the app retries when it gets no answer: the same request is the same success
            var again = await client.PostAsJsonAsync("api/studio/class-bookings", Details(chosen.ClassId, name));
            Assert.AreEqual(HttpStatusCode.Created, again.StatusCode, await again.Content.ReadAsStringAsync());
            Assert.AreEqual(booking.BookingId, (await ReadAsync<Booking>(again)).BookingId);

            // a second class needs no details: the client already exists
            var second = classes.First(c => c.ClassId != chosen.ClassId && c.SpotsLeft is null or > 2);
            var r2 = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = second.ClassId });
            Console.WriteLine($"second class {second.ClassId}: {(int)r2.StatusCode} {await r2.Content.ReadAsStringAsync()}");
            Assert.IsTrue(r2.StatusCode is HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict);
            if (r2.StatusCode == HttpStatusCode.Created)
            {
                var b2 = await ReadAsync<Booking>(r2);
                Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/class-bookings/{b2.BookingId}")).StatusCode);
            }

            // someone else's booking, or none: 404
            var (_, other) = await NewShopperAsync();
            Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}")).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync($"api/studio/appointment-bookings/{booking.BookingId}")).StatusCode);
        }
        finally
        {
            var cancel = await client.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}");
            Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
            // cancelling twice is still a success
            var cancelAgain = await client.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}");
            Assert.AreEqual(HttpStatusCode.OK, cancelAgain.StatusCode);
        }
    }

    [TestMethod]
    public async Task ConcurrentFirstBookingsCreateOneClientAndOneBooking()
    {
        var (name, client) = await NewShopperAsync();
        var classes = await BookableClassesAsync(client);
        var target = classes.First(c => c.SpotsLeft is null or > 2);
        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsJsonAsync("api/studio/class-bookings", Details(target.ClassId, name))));
        var texts = await Task.WhenAll(responses.Select(r => r.Content.ReadAsStringAsync()));
        if (responses.All(r => r.StatusCode != HttpStatusCode.Created))
        {
            Assert.Inconclusive("sandbox class not bookable: " + texts[0]);
        }
        var created = responses.Where(r => r.StatusCode == HttpStatusCode.Created).ToList();
        Assert.IsTrue(created.Count >= 1);
        var ids = new HashSet<long>();
        foreach (var r in created) ids.Add((await ReadAsync<Booking>(r)).BookingId);
        Assert.AreEqual(1, ids.Count, "one booking");
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict), string.Join(" | ", texts));
        await client.DeleteAsync($"api/studio/class-bookings/{ids.First()}");
    }

    [TestMethod]
    public async Task AppointmentBookingChecksItsInput()
    {
        var (name, client) = await NewShopperAsync();
        var start = DateTimeOffset.UtcNow.AddDays(2);
        var r = await client.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 999999, locationId = 1, startTime = start });
        Assert.AreEqual(HttpStatusCode.NotFound, r.StatusCode);
        r = await client.PostAsJsonAsync("api/studio/appointment-bookings", new { locationId = 1, startTime = start });
        Assert.AreEqual(HttpStatusCode.BadRequest, r.StatusCode);
        r = await client.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 41, locationId = 1, startTime = start.AddDays(-30) });
        Assert.AreEqual(HttpStatusCode.Conflict, r.StatusCode);
        Assert.IsNotNull(name);
    }

    [TestMethod]
    public async Task BookRetryAndCancelAnAppointment()
    {
        var (name, client) = await NewShopperAsync();
        var from = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var r = await client.GetAsync($"api/studio/slots?sessionTypeId=264&from={from}&to={from}");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray().Select(x => x.GetProperty("startTime").GetString()!).ToList();
        Assert.IsTrue(slots.Count > 0, "the session type has a start-time grid");
        // the session length comes from the session type
        var firstSlot = doc.RootElement.GetProperty("slots")[0];
        Assert.IsTrue(DateTimeOffset.Parse(firstSlot.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(firstSlot.GetProperty("startTime").GetString()!));

        object Body(string start, int location) => new
        {
            sessionTypeId = 264, locationId = location, startTime = start,
            firstName = "Test", lastName = "Shopper" + name.Substring(8, 8), homeLocationId = 1,
            addressLine1 = "1 Test Street", city = "San Luis Obispo", state = "CA", postalCode = "93401",
            birthDate = "1990-04-12", mobilePhone = "8055550100", referralSource = "Google",
        };

        HttpResponseMessage? ok = null;
        string? usedStart = null; int usedLocation = 0;
        var tried = new List<string>();
        foreach (var start in slots.Where(x => string.Compare(x.Substring(11, 5), "08:00") >= 0).Take(12))
        {
            foreach (var location in new[] { 1, 2 })
            {
                var attempt = await client.PostAsJsonAsync("api/studio/appointment-bookings", Body(start, location));
                if (attempt.StatusCode == HttpStatusCode.Created) { ok = attempt; usedStart = start; usedLocation = location; break; }
                tried.Add($"{start}@{location}: {(int)attempt.StatusCode} {await attempt.Content.ReadAsStringAsync()}");
                if (attempt.StatusCode != HttpStatusCode.Conflict) break;
            }
            if (ok is not null) break;
        }
        Assert.IsNotNull(ok, "no sandbox slot accepted a booking: " + string.Join(" | ", tried.Take(6)));
        var booking = await ReadAsync<Booking>(ok);
        Assert.AreEqual("appointment", booking.Kind);
        StringAssert.Matches(booking.StartTime, IsoWithOffset);
        Assert.AreEqual(DateTimeOffset.Parse(usedStart!), DateTimeOffset.Parse(booking.StartTime));
        try
        {
            var again = await client.PostAsJsonAsync("api/studio/appointment-bookings", Body(usedStart!, usedLocation));
            Assert.AreEqual(HttpStatusCode.Created, again.StatusCode, await again.Content.ReadAsStringAsync());
            Assert.AreEqual(booking.BookingId, (await ReadAsync<Booking>(again)).BookingId);
            Assert.AreEqual(HttpStatusCode.NotFound, (await client.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}")).StatusCode);
        }
        finally
        {
            var cancel = await client.DeleteAsync($"api/studio/appointment-bookings/{booking.BookingId}");
            Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
            Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/appointment-bookings/{booking.BookingId}")).StatusCode);
        }
    }

    // ------------------------------------------------------------------ unknown outcomes

    /// <summary>
    /// Sends the request to the real sandbox, then fails the connection before the caller sees the answer:
    /// the write has happened at Mindbody but our side only sees a dropped connection.
    /// </summary>
    private sealed class DropAnswerHandler : DelegatingHandler
    {
        private readonly string _pathPart;
        public int Dropped;
        public DropAnswerHandler(string pathPart) => _pathPart = pathPart;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith(_pathPart, StringComparison.OrdinalIgnoreCase))
            {
                response.Dispose();
                System.Threading.Interlocked.Increment(ref Dropped);
                throw new HttpRequestException("connection reset after the request was sent");
            }
            return response;
        }
    }

    [TestMethod]
    public async Task AWriteWhoseAnswerIsLostIsSettledNotReportedAsFailed()
    {
        var drop = new DropAnswerHandler("addclienttoclass");
        var dropClient = new DropAnswerHandler("/client/addclient");
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(services =>
            {
                services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                    .AddHttpMessageHandler(() => drop)
                    .AddHttpMessageHandler(() => dropClient);
            }));
        var name = $"shopper-{Guid.NewGuid():N}@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.IsTrue((await users.CreateAsync(new ApplicationUser { UserName = name, Email = name, EmailConfirmed = true }, "Pass@word1")).Succeeded);
        }
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetToken(name));

        var classes = await BookableClassesAsync(client);
        var target = classes.First(c => c.SpotsLeft is null or > 2);
        // Both AddClient and AddClientToClass lose their answer; the booking must still come back as a success.
        var r = await client.PostAsJsonAsync("api/studio/class-bookings", Details(target.ClassId, name));
        var text = await r.Content.ReadAsStringAsync();
        if (r.StatusCode != HttpStatusCode.Created && drop.Dropped == 0) Assert.Inconclusive("sandbox class not bookable: " + text);
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode, text);
        Assert.IsTrue(dropClient.Dropped >= 1 && drop.Dropped >= 1, "both answers were dropped");
        var booking = JsonSerializer.Deserialize<Booking>(text, Json)!;
        Assert.AreEqual(target.ClassId, booking.ClassId);

        // the cancellation's answer is lost too (not for this handler: remove nothing, it only drops the two paths above),
        // so cancel normally and check it is recorded
        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
    }

    [TestMethod]
    public async Task ACancellationWhoseAnswerIsLostIsSettled()
    {
        var drop = new DropAnswerHandler("removeclientfromclass");
        using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(services =>
            {
                services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName).AddHttpMessageHandler(() => drop);
            }));
        var name = $"shopper-{Guid.NewGuid():N}@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            Assert.IsTrue((await users.CreateAsync(new ApplicationUser { UserName = name, Email = name, EmailConfirmed = true }, "Pass@word1")).Succeeded);
        }
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetToken(name));
        var classes = await BookableClassesAsync(client);
        var target = classes.First(c => c.SpotsLeft is null or > 2);
        var first = await client.PostAsJsonAsync("api/studio/class-bookings", Details(target.ClassId, name));
        if (first.StatusCode != HttpStatusCode.Created) Assert.Inconclusive("sandbox class not bookable: " + await first.Content.ReadAsStringAsync());
        var booking = JsonSerializer.Deserialize<Booking>(await first.Content.ReadAsStringAsync(), Json)!;

        var cancel = await client.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(1, drop.Dropped, "the cancel reached Mindbody exactly once; the answer was lost");
        Assert.AreEqual(HttpStatusCode.OK, (await client.DeleteAsync($"api/studio/class-bookings/{booking.BookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task AnUnreachableStudioIsAGatewayErrorNotACrash()
    {
        var previous = Environment.GetEnvironmentVariable("Mindbody__BaseUrl");
        Environment.SetEnvironmentVariable("Mindbody__BaseUrl", "http://127.0.0.1:1");
        try
        {
            using var factory = new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program>();
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
            var r = await client.GetAsync("api/studio/classes");
            Assert.IsTrue(r.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout, r.StatusCode.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("Mindbody__BaseUrl", previous);
        }
    }

    // ------------------------------------------------------------------ staff

    [TestMethod]
    public async Task TrainersAreForAdministrators()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await ProgramTest.NewClient.GetAsync("api/studio/admin/trainers")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers")).StatusCode);

        var r = await ClientFor(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 2);
        Assert.IsTrue(doc.RootElement.GetProperty("isComplete").GetBoolean());
        Assert.IsTrue(trainers.Any(t => t.GetProperty("email").ValueKind == JsonValueKind.String || t.GetProperty("mobilePhone").ValueKind == JsonValueKind.String),
            "contact details come back (a staff token is sent)");
    }

    [TestMethod]
    public async Task AdminBooksAShopperIntoAClass()
    {
        var admin = ClientFor(ApiTokenHelper.GetAdminUserToken());
        var (name, shopper) = await NewShopperAsync();
        var classes = await BookableClassesAsync(shopper);
        var target = classes.First(c => c.SpotsLeft is null or > 2);

        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = name, classId = target.ClassId })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = "nobody@example.com", classId = target.ClassId })).StatusCode);
        // a shopper who has never booked has no studio client yet
        Assert.AreEqual((HttpStatusCode)422, (await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = name, classId = target.ClassId })).StatusCode);

        // make the shopper a client with a first booking of their own, then book them into another class
        var first = await shopper.PostAsJsonAsync("api/studio/class-bookings", Details(target.ClassId, name));
        if (first.StatusCode != HttpStatusCode.Created) Assert.Inconclusive("sandbox class not bookable: " + await first.Content.ReadAsStringAsync());
        var firstBooking = await ReadAsync<Booking>(first);
        try
        {
            var other = classes.First(c => c.ClassId != target.ClassId && c.SpotsLeft is null or > 2);
            var r = await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = name, classId = other.ClassId });
            Console.WriteLine($"admin booking: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
            Assert.IsTrue(r.StatusCode is HttpStatusCode.Created or HttpStatusCode.UnprocessableEntity);
            if (r.StatusCode == HttpStatusCode.Created)
            {
                var b = await ReadAsync<Booking>(r);
                Assert.AreEqual(other.ClassId, b.ClassId);
                Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{b.BookingId}")).StatusCode);
            }
            Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync("api/studio/admin/class-bookings", new { shopper = name, classId = 1 })).StatusCode);
        }
        finally
        {
            await shopper.DeleteAsync($"api/studio/class-bookings/{firstBooking.BookingId}");
        }
    }
}
