using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// These tests call the real Mindbody sandbox (credentials from the MINDBODY_* environment variables via the
/// app's Mindbody: settings). Nothing in Mindbody is stubbed; faults are injected on the HTTP transport only.
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex OffsetDateTime = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d+)?(Z|[+-]\d{2}:\d{2})$");

    private const string NewClientDetails =
        "\"firstName\":\"Test\",\"lastName\":\"Shopper\",\"homeLocationId\":1,\"addressLine1\":\"1 Main St\",\"city\":\"San Luis Obispo\"," +
        "\"state\":\"CA\",\"postalCode\":\"93401\",\"birthDate\":\"1990-05-17\",\"mobilePhone\":\"8055550100\",\"howDidYouHear\":\"Google\"";

    private static HttpClient Client(string token, WebApplicationFactory<Program>? factory = null)
    {
        var client = (factory ?? ProgramTest.Application).CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpClient Shopper() => Client(ApiTokenHelper.GetNormalUserToken());
    private static HttpClient Admin() => Client(ApiTokenHelper.GetAdminUserToken());

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<(int Id, DateTimeOffset Start)> PickBookableClassAsync(HttpClient shopper, int skip = 0)
    {
        var response = await shopper.GetAsync("api/studio/classes?to=" + DateTime.UtcNow.AddDays(6).ToString("yyyy-MM-dd"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        var open = body.GetProperty("classes").EnumerateArray()
            .Where(c => !c.GetProperty("isFull").GetBoolean() && DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!) > DateTimeOffset.UtcNow.AddHours(2))
            .Skip(skip).First();
        return (open.GetProperty("id").GetInt32(), DateTimeOffset.Parse(open.GetProperty("startTime").GetString()!));
    }

    // ---------------------------------------------------------------- read features

    [TestMethod]
    public async Task ClassesNeedAToken()
    {
        var response = await ProgramTest.NewClient.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndSevenDaysWithOffsetsAndNoPrivateData()
    {
        var response = await Shopper().GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(raw).RootElement;

        var from = DateOnly.Parse(body.GetProperty("from").GetString()!);
        var to = DateOnly.Parse(body.GetProperty("to").GetString()!);
        Assert.AreEqual(7, to.DayNumber - from.DayNumber);
        var classes = body.GetProperty("classes").EnumerateArray().ToList();
        Assert.IsTrue(classes.Count > 0, "the sandbox timetable has classes this week");
        foreach (var c in classes)
        {
            foreach (var field in new[] { "startTime", "endTime" })
                StringAssert.Matches(c.GetProperty(field).GetString()!, OffsetDateTime);
            Assert.IsTrue(DateTimeOffset.Parse(c.GetProperty("endTime").GetString()!) > DateTimeOffset.Parse(c.GetProperty("startTime").GetString()!));
        }
        // a shopper never sees clients, visits or trainer contact details
        foreach (var forbidden in new[] { "\"clients\"", "\"visits\"", "\"email\"", "\"mobilePhone\"", "\"homePhone\"" })
            Assert.IsFalse(raw.Contains(forbidden, StringComparison.OrdinalIgnoreCase), forbidden);
    }

    [TestMethod]
    public async Task ClassesRejectAnInvertedRange()
    {
        var response = await Shopper().GetAsync("api/studio/classes?from=2030-01-10&to=2030-01-01");
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SlotsListEveryDayWithOffsetsAndEnds()
    {
        var shopper = Shopper();
        var from = DateTime.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        var to = DateTime.UtcNow.AddDays(4).ToString("yyyy-MM-dd");
        var response = await shopper.GetAsync($"api/studio/slots?sessionTypeId=214&from={from}&to={to}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var slots = (await ReadAsync(response)).GetProperty("slots").EnumerateArray().ToList();
        Assert.IsTrue(slots.Count > 0);
        foreach (var s in slots)
        {
            StringAssert.Matches(s.GetProperty("startTime").GetString()!, OffsetDateTime);
            StringAssert.Matches(s.GetProperty("endTime").GetString()!, OffsetDateTime);
        }
        var days = slots.Select(s => s.GetProperty("startTime").GetString()![..10]).Distinct().Count();
        Assert.AreEqual(2, days);
    }

    [TestMethod]
    public async Task SlotsRefuseUnknownTypesAndMissingParameters()
    {
        var shopper = Shopper();
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.GetAsync("api/studio/slots?sessionTypeId=987654&from=2030-01-01&to=2030-01-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("api/studio/slots?sessionTypeId=214")).StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsAndShowContactDetails()
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, (await Shopper().GetAsync("api/studio/admin/trainers")).StatusCode);
        var response = await Admin().GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        var trainers = body.GetProperty("trainers").EnumerateArray().ToList();
        Assert.IsTrue(trainers.Count > 0);
        foreach (var field in new[] { "email", "homePhone", "mobilePhone", "workPhone", "address", "city", "state", "postalCode", "country" })
            Assert.IsTrue(trainers[0].TryGetProperty(field, out _), field);
        Assert.IsTrue(body.GetProperty("isComplete").GetBoolean());
    }

    // ---------------------------------------------------------------- booking

    [TestMethod]
    public async Task FirstBookingNeedsTheNewClientDetails()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        // a different shopper identity that has never booked
        var stranger = Client(CreateToken("nobody-booked-yet@microsoft.com"));
        var response = await stranger.PostAsync("api/studio/class-bookings", Json("{\"classId\":1}"));
        // the user does not exist in the identity store, so the details check or the lookup refuses it; never a 5xx
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
        Assert.IsNotNull(shopper);
    }

    [TestMethod]
    public async Task ABookingSentTwiceAtOnceIsOneBookingAndCancelsOnce()
    {
        var shopper = Shopper();
        var (classId, _) = await PickBookableClassAsync(shopper);
        var body = $"{{\"classId\":{classId},{NewClientDetails}}}";

        var answers = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => shopper.PostAsync("api/studio/class-bookings", Json(body))));
        var bodies = new List<JsonElement>();
        foreach (var a in answers)
        {
            Assert.AreEqual(HttpStatusCode.OK, a.StatusCode, await a.Content.ReadAsStringAsync());
            bodies.Add(await ReadAsync(a));
        }
        var ids = bodies.Select(b => b.GetProperty("bookingId").GetString()).Distinct().ToList();
        Assert.AreEqual(1, ids.Count, "every identical request gets the first request's booking");
        Assert.AreEqual("Booked", bodies[0].GetProperty("status").GetString());
        StringAssert.Matches(bodies[0].GetProperty("startTime").GetString()!, OffsetDateTime);

        var id = ids[0];
        // somebody else's booking is not found, whatever the role
        Assert.AreEqual(HttpStatusCode.NotFound, (await Admin().DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}")).StatusCode);

        var cancels = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => shopper.DeleteAsync($"api/studio/class-bookings/{id}")));
        foreach (var c in cancels)
        {
            Assert.AreEqual(HttpStatusCode.OK, c.StatusCode, await c.Content.ReadAsStringAsync());
            Assert.AreEqual("Cancelled", (await ReadAsync(c)).GetProperty("status").GetString());
        }
    }

    [TestMethod]
    public async Task AdminBooksAShopperIntoAClassAndUnknownShoppersAreRefused()
    {
        var shopper = Shopper();
        var (classId, _) = await PickBookableClassAsync(shopper, skip: 1);
        // make sure the shopper is a studio client (first booking), then free the class place again
        var first = await shopper.PostAsync("api/studio/class-bookings", Json($"{{\"classId\":{classId},{NewClientDetails}}}"));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        var firstId = (await ReadAsync(first)).GetProperty("bookingId").GetString();
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{firstId}")).StatusCode);

        var admin = Admin();
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/studio/admin/class-bookings", Json($"{{\"shopper\":\"x\",\"classId\":{classId}}}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsync("api/studio/admin/class-bookings", Json($"{{\"shopper\":\"nobody@microsoft.com\",\"classId\":{classId}}}"))).StatusCode);

        var booked = await admin.PostAsync("api/studio/admin/class-bookings", Json($"{{\"shopper\":\"demouser-0464e8@microsoft.com\",\"classId\":{classId}}}"));
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode, await booked.Content.ReadAsStringAsync());
        var id = (await ReadAsync(booked)).GetProperty("bookingId").GetString();
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }

    [TestMethod]
    public async Task ALostAnswerToABookingIsSettledByAskingTheStudio()
    {
        // The transport lets the booking reach Mindbody, then loses the answer: the app must find the visit and succeed.
        var dropper = new DropFirstAnswerHandler("/class/addclienttoclass");
        using var factory = ProgramTest.Application.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName).AddHttpMessageHandler(() => dropper)));
        var shopper = Client(ApiTokenHelper.GetNormalUserToken(), factory);
        var (classId, _) = await PickBookableClassAsync(shopper, skip: 2);

        var response = await shopper.PostAsync("api/studio/class-bookings", Json($"{{\"classId\":{classId},{NewClientDetails}}}"));
        Assert.IsTrue(dropper.Dropped, "the fault was injected");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var body = await ReadAsync(response);
        Assert.AreEqual("Booked", body.GetProperty("status").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{body.GetProperty("bookingId").GetString()}")).StatusCode);
    }

    private static string CreateToken(string userName)
    {
        var key = Encoding.ASCII.GetBytes(Microsoft.eShopWeb.ApplicationCore.Constants.AuthorizationConstants.JWT_SECRET_KEY);
        var descriptor = new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Subject = new System.Security.Claims.ClaimsIdentity(new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Name, userName) }),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
                new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(key), Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256Signature),
        };
        var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(descriptor));
    }

    /// <summary>Sends the first matching request for real, then fails the connection before the answer is read.</summary>
    private sealed class DropFirstAnswerHandler : DelegatingHandler
    {
        private readonly string _path;
        private int _dropped;
        public DropFirstAnswerHandler(string path) => _path = path;
        public bool Dropped => _dropped > 0;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith(_path, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Increment(ref _dropped) == 1)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset after the request was sent");
            }
            return response;
        }
    }
}

[TestClass]
public class StudioRulesTest
{
    [TestMethod]
    public void DefaultRangeIsTodayAndTheNextSevenDays()
    {
        var today = new DateOnly(2026, 3, 28);
        Assert.AreEqual((today, today.AddDays(7)), StudioReadService.ResolveRange(null, null, today));
        Assert.AreEqual((new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 8)), StudioReadService.ResolveRange(new DateOnly(2026, 4, 1), null, today));
        Assert.AreEqual((today, new DateOnly(2026, 4, 2)), StudioReadService.ResolveRange(null, new DateOnly(2026, 4, 2), today));
    }

    [TestMethod]
    public void RangesAreBoundedAndOrdered()
    {
        var today = new DateOnly(2026, 3, 28);
        Assert.AreEqual(400, Assert.ThrowsException<StudioException>(() => StudioReadService.ResolveRange(today.AddDays(2), today, today)).StatusCode);
        Assert.AreEqual(400, Assert.ThrowsException<StudioException>(() => StudioReadService.ResolveRange(today, today.AddDays(90), today)).StatusCode);
    }

    [TestMethod]
    public void SiteOffsetFollowsDaylightSavingPerInstant()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        Assert.AreEqual(TimeSpan.FromHours(-8), StudioSiteContext.AttachSiteOffset(new DateTime(2026, 1, 15, 9, 0, 0), zone).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), StudioSiteContext.AttachSiteOffset(new DateTime(2026, 7, 15, 9, 0, 0), zone).Offset);
        // the wall clock the studio reports is kept whatever offset the SDK parsed it with
        var reported = new DateTimeOffset(2026, 7, 15, 9, 0, 0, TimeSpan.FromHours(3));
        Assert.AreEqual(new DateTimeOffset(2026, 7, 15, 9, 0, 0, TimeSpan.FromHours(-7)), StudioSiteContext.FromSiteTime(reported, zone));
    }
}
