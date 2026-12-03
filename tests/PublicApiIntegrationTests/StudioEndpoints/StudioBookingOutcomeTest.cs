using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Real-sandbox tests for one-to-one sessions, and for a write whose connection fails after Mindbody has acted.</summary>
[TestClass]
public class StudioBookingOutcomeTest
{
    private const int SandboxAppointmentSessionType = 23;

    /// <summary>Lets the first matching request through to the real sandbox, then fails the connection as if the reply was lost.</summary>
    private sealed class LoseTheReplyOnce : DelegatingHandler
    {
        private int _armed = 1;
        public int Lost;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.RequestUri!.AbsolutePath.EndsWith("/addclienttoclass", StringComparison.OrdinalIgnoreCase) && Interlocked.Exchange(ref _armed, 0) == 1)
            {
                Interlocked.Increment(ref Lost);
                throw new HttpRequestException("connection reset after the request was processed");
            }
            return response;
        }
    }

    private static async Task<string> NewShopper(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var name = $"studio-{Guid.NewGuid():N}@example.com";
        var created = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, "Pass@word1");
        Assert.IsTrue(created.Succeeded);
        return name;
    }

    private static HttpClient As(WebApplicationFactory<Program> app, string token)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static object Details() => new
    {
        firstName = "Outcome", lastName = "Shopper", homeLocationId = 1, addressLine1 = "1 Main St", city = "San Luis Obispo", state = "CA",
        postalCode = "93401", birthDate = "1990-04-05", mobilePhone = "8055550100", referredBy = "Google"
    };

    [TestMethod]
    public async Task ALostReplyOnABookingIsSettledNotReportedAsAFailure()
    {
        var handler = new LoseTheReplyOnce();
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
            s.AddHttpClient("Mindbody").AddHttpMessageHandler(() => handler)));
        var shopper = await NewShopper(app.Services);
        var client = As(app, ApiTokenHelper.GetUserToken(shopper));

        var classes = await JsonDocument.ParseAsync(await (await client.GetAsync("api/studio/classes")).Content.ReadAsStreamAsync());
        var classId = classes.RootElement.GetProperty("classes").EnumerateArray()
            .First(c => c.GetProperty("spotsLeft").ValueKind == JsonValueKind.Null || c.GetProperty("spotsLeft").GetInt32() > 2).GetProperty("id").GetInt32();

        var response = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId, client = Details() });
        Assert.AreEqual(1, handler.Lost, "the reply to the booking was lost once");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var bookingId = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetInt64();

        // Exactly one booking exists at the studio: the retry the app sends next gets the same one.
        var retry = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(bookingId, JsonDocument.Parse(await retry.Content.ReadAsStringAsync()).RootElement.GetProperty("bookingId").GetInt64());
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/class-bookings/{bookingId}")).StatusCode);
    }

    [TestMethod]
    public async Task BooksAndCancelsAOneToOneSession()
    {
        await using var app = new WebApplicationFactory<Program>();
        var shopper = await NewShopper(app.Services);
        var client = As(app, ApiTokenHelper.GetUserToken(shopper));

        // Find a time the studio really offers, straight from the sandbox.
        var mindbody = app.Services.GetRequiredService<MindbodyPublicApiClient>();
        var tokens = app.Services.GetRequiredService<Microsoft.eShopWeb.PublicApi.Studio.StaffTokenProvider>();
        var auth = await tokens.GetAsync(CancellationToken.None);
        var site = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.eShopWeb.PublicApi.Studio.MindbodySettings>>().Value.SiteId!;
        MindbodyPublicApi.Models.Availability? slot = null;
        for (var d = 3; d < 20 && slot is null; d++)
        {
            var day = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(d), TimeSpan.Zero);
            var open = await mindbody.AppointmentApi.GetBookableItems(new GetBookableItemsOperationRequest
            {
                SiteId = site, Authorization = auth, RequestSessionTypeIds = [SandboxAppointmentSessionType], RequestStartDate = day, RequestEndDate = day,
            });
            // A time on the session type's start grid (noon is on it) that the trainer's open window covers.
            slot = open.Availabilities?.FirstOrDefault(a => a.Staff?.Id is not null && a.Location?.Id is not null && a.StartDateTime is { } s0
                && s0.DateTime.TimeOfDay <= TimeSpan.FromHours(12) && (a.BookableEndDateTime ?? a.EndDateTime)!.Value.DateTime.TimeOfDay >= TimeSpan.FromHours(12));
        }
        Assert.IsNotNull(slot, "the sandbox offers a one-to-one time in the next weeks");

        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var start = Microsoft.eShopWeb.PublicApi.Studio.SiteClock.FromWallClock(zone, slot.StartDateTime!.Value.DateTime.Date.AddHours(12));
        var body = new
        {
            sessionTypeId = SandboxAppointmentSessionType, staffId = slot.Staff!.Id, locationId = slot.Location!.Id,
            startTime = start.ToString("o"), client = Details(),
        };

        var both = await Task.WhenAll(client.PostAsJsonAsync("api/studio/appointment-bookings", body), client.PostAsJsonAsync("api/studio/appointment-bookings", body));
        foreach (var r in both) Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        var first = JsonDocument.Parse(await both[0].Content.ReadAsStringAsync()).RootElement;
        var second = JsonDocument.Parse(await both[1].Content.ReadAsStringAsync()).RootElement;
        Assert.AreEqual(first.GetProperty("bookingId").GetInt64(), second.GetProperty("bookingId").GetInt64());
        Assert.AreEqual(start, first.GetProperty("startTime").GetDateTimeOffset());
        var bookingId = first.GetProperty("bookingId").GetInt64();

        // A time the trainer is not free is refused, with a reason.
        var night = await client.PostAsJsonAsync("api/studio/appointment-bookings", new { body.sessionTypeId, body.staffId, body.locationId, startTime = start.AddHours(-start.Hour + 3).ToString("o") });
        Assert.AreEqual(HttpStatusCode.Conflict, night.StatusCode, await night.Content.ReadAsStringAsync());

        Assert.AreEqual(HttpStatusCode.NotFound, (await As(app, ApiTokenHelper.GetNormalUserToken()).DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.DeleteAsync($"api/studio/appointment-bookings/{bookingId}")).StatusCode);
    }
}
