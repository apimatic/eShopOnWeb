using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The studio service against a stubbed HTTP transport (no network).</summary>
[TestClass]
public class StudioServiceTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Monitor : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue { get; } = new()
        {
            ApiKey = "test-key", SiteId = "4321", Username = "user", Password = "pass",
        };
        public MindbodySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private sealed class Stub : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Auth)> Calls { get; } = new();
        public Func<HttpRequestMessage, int, HttpResponseMessage> Respond { get; set; } = (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);
        private readonly Dictionary<string, int> _counts = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.ToLowerInvariant();
            _counts[path] = _counts.GetValueOrDefault(path) + 1;
            Calls.Add((request.Method, path, request.Headers.TryGetValues("authorization", out var v) ? v.First() : null));
            var response = Respond(request, _counts[path]);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }

        public int Count(string path) => Calls.Count(c => c.Path.EndsWith(path));
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Token(DateTimeOffset expires, string token = "token-1") =>
        Json(HttpStatusCode.OK, $$"""{"TokenType":"Bearer","AccessToken":"{{token}}","Expires":"{{expires:O}}"}""");

    private const string Sites = """{"Sites":[{"Id":4321,"TimeZone":"America/Los_Angeles"}]}""";

    private static (MindbodyGateway Gateway, Clock Clock) NewGateway(Stub stub)
    {
        var clock = new Clock();
        var client = new MindbodyPublicApiClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan },
            new MindbodyPublicApiClientOptions { ApiKey = "test-key", Retry = RetryOptions.Disabled() });
        var gateway = new MindbodyGateway(client, new Monitor(), Options.Create(new StudioOptions { ClaimWaitSeconds = 1 }),
            clock, NullLogger<MindbodyGateway>.Instance);
        return (gateway, clock);
    }

    private static StudioService NewService(MindbodyGateway gateway, out CatalogContext db)
    {
        db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        // the shopper already is a studio client, so the identity store is never asked
        db.StudioClients.Add(new StudioClient { UserName = "shopper", State = StudioClientState.Created, MindbodyClientId = "100" });
        db.SaveChanges();
        return new StudioService(gateway, db, null!, new MemoryCache(new MemoryCacheOptions()), NullLogger<StudioService>.Instance);
    }

    [TestMethod]
    public async Task StaffTokenIsReissuedBeforeItExpires_AndOnlyThen()
    {
        var stub = new Stub();
        var issued = 0;
        var (gateway, clock) = NewGateway(stub);
        stub.Respond = (req, _) => req.RequestUri!.AbsolutePath.EndsWith("usertoken/issue")
            ? Token(clock.Now.AddHours(24), "token-" + (++issued))
            : Json(HttpStatusCode.OK, """{"PaginationResponse":{"PageSize":0,"TotalResults":0},"StaffMembers":[]}""");
        var service = NewService(gateway, out _);

        await service.ListTrainersAsync(Guid.NewGuid(), default);
        var afterFirst = issued;
        clock.Now = clock.Now.AddHours(10); // 14 hours left: more than the margin
        await service.ListTrainersAsync(Guid.NewGuid(), default);
        Assert.AreEqual(afterFirst, issued, "a token that still lives long enough is reused");

        clock.Now = clock.Now.AddHours(13.9); // inside the margin
        await service.ListTrainersAsync(Guid.NewGuid(), default);
        Assert.AreEqual(afterFirst + 1, issued, "a token about to expire is re-issued");
    }

    [TestMethod]
    public async Task RefusedStaffTokenIsReissuedOnce_AndTheCallSentAgain()
    {
        var stub = new Stub();
        var (gateway, clock) = NewGateway(stub);
        var issued = 0;
        stub.Respond = (req, n) =>
        {
            var path = req.RequestUri!.AbsolutePath.ToLowerInvariant();
            if (path.EndsWith("usertoken/issue")) return Token(clock.Now.AddHours(24), "token-" + (++issued));
            if (path.EndsWith("staff/staff"))
                return req.Headers.GetValues("authorization").First() == "token-1"
                    ? Json(HttpStatusCode.Unauthorized, """{"Error":{"Message":"expired","Code":"InvalidToken"}}""")
                    : Json(HttpStatusCode.OK, """{"PaginationResponse":{"PageSize":0,"TotalResults":0},"StaffMembers":[]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var service = NewService(gateway, out _);

        var trainers = await service.ListTrainersAsync(Guid.NewGuid(), default);

        Assert.AreEqual(0, trainers.Trainers.Count);
        Assert.AreEqual(2, issued);
        Assert.AreEqual(2, stub.Count("staff/staff"));
    }

    [TestMethod]
    public async Task SlotTimesCarryTheStudiosOwnOffset_AcrossTheDstChange()
    {
        var stub = new Stub();
        var (gateway, clock) = NewGateway(stub);
        stub.Respond = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath.ToLowerInvariant();
            if (path.EndsWith("usertoken/issue")) return Token(clock.Now.AddHours(24));
            if (path.EndsWith("site/sites")) return Json(HttpStatusCode.OK, Sites);
            if (path.EndsWith("site/sessiontypes"))
                return Json(HttpStatusCode.OK, """{"PaginationResponse":{"PageSize":1,"TotalResults":1},"SessionTypes":[{"Id":7,"Name":"One to one","Type":"Appointment","DefaultTimeLength":60}]}""");
            if (path.EndsWith("activesessiontimes"))
                return Json(HttpStatusCode.OK, """{"SessionTypeActiveSessionTimes":[{"SessionTypeId":7,"ActiveSessionTimes":["01:30:00","02:30:00","03:00:00"]}]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var service = NewService(gateway, out _);

        var slots = await service.ListSlotsAsync(7, new DateOnly(2027, 3, 13), new DateOnly(2027, 3, 14), Guid.NewGuid(), default);

        var text = slots.Slots.Select(s => s.StartTime.ToString("O")).ToList();
        CollectionAssert.AreEqual(new[]
        {
            "2027-03-13T01:30:00.0000000-08:00", "2027-03-13T02:30:00.0000000-08:00", "2027-03-13T03:00:00.0000000-08:00",
            "2027-03-14T01:30:00.0000000-08:00", /* 02:30 does not exist on 14 March */ "2027-03-14T03:00:00.0000000-07:00",
        }, text);
        Assert.AreEqual(TimeSpan.FromMinutes(60), slots.Slots[0].EndTime - slots.Slots[0].StartTime);
        // what the mobile app receives is ISO-8601 with its offset
        StringAssert.Contains(JsonSerializer.Serialize(slots.Slots[0]), "-08:00");
    }

    private static HttpResponseMessage ClassTimetable(Clock clock) => Json(HttpStatusCode.OK,
        """{"PaginationResponse":{"PageSize":1,"TotalResults":1},"Classes":[{"Id":55,"Active":true,"IsCanceled":false,"MaxCapacity":10,"TotalBooked":1,"WebCapacity":10,"WebBooked":1,"StartDateTime":"2026-12-07T07:00:00","EndDateTime":"2026-12-07T08:00:00","Location":{"Id":1,"Name":"Clubville"}}]}""");

    [TestMethod]
    public async Task ABookingWhoseConnectionFailsIsSettledByReReading_AndSentOnlyOnce()
    {
        var stub = new Stub();
        var (gateway, clock) = NewGateway(stub);
        stub.Respond = (req, n) =>
        {
            var path = req.RequestUri!.AbsolutePath.ToLowerInvariant();
            if (path.EndsWith("usertoken/issue")) return Token(clock.Now.AddHours(24));
            if (path.EndsWith("site/sites")) return Json(HttpStatusCode.OK, Sites);
            if (path.EndsWith("class/classes")) return ClassTimetable(clock);
            if (path.EndsWith("addclienttoclass")) throw new HttpRequestException("connection reset");
            if (path.EndsWith("client/clientschedule")) // empty before the write, the visit after it
                return Json(HttpStatusCode.OK, n == 1
                    ? """{"PaginationResponse":{"PageSize":0,"TotalResults":0},"Visits":[]}"""
                    : """{"PaginationResponse":{"PageSize":1,"TotalResults":1},"Visits":[{"Id":900,"ClassId":55,"ClientId":"100","LateCancelled":false}]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var service = NewService(gateway, out var db);

        var booking = await service.BookClassAsync("shopper", 55, null, false, Guid.NewGuid(), default);

        Assert.AreEqual(900, booking.BookingId);
        Assert.AreEqual("2026-12-07T07:00:00.0000000-08:00", booking.StartTime.ToString("O"));
        Assert.AreEqual(1, stub.Count("addclienttoclass"), "the write is never sent twice");
        Assert.AreEqual(StudioBookingState.Booked, (await db.StudioBookings.SingleAsync()).State);
    }

    [TestMethod]
    public async Task ARetriedBookingIsAnsweredWithTheFirstOne_WithoutCallingTheStudioAgain()
    {
        var stub = new Stub();
        var (gateway, clock) = NewGateway(stub);
        stub.Respond = (req, n) =>
        {
            var path = req.RequestUri!.AbsolutePath.ToLowerInvariant();
            if (path.EndsWith("usertoken/issue")) return Token(clock.Now.AddHours(24));
            if (path.EndsWith("site/sites")) return Json(HttpStatusCode.OK, Sites);
            if (path.EndsWith("class/classes")) return ClassTimetable(clock);
            if (path.EndsWith("client/clientschedule")) return Json(HttpStatusCode.OK, """{"PaginationResponse":{"PageSize":0,"TotalResults":0},"Visits":[]}""");
            if (path.EndsWith("addclienttoclass")) return Json(HttpStatusCode.OK, """{"Visit":{"Id":901,"ClassId":55,"ClientId":"100"}}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var service = NewService(gateway, out _);

        var first = await service.BookClassAsync("shopper", 55, null, false, Guid.NewGuid(), default);
        var again = await service.BookClassAsync("shopper", 55, null, false, Guid.NewGuid(), default);

        Assert.AreEqual(901, first.BookingId);
        Assert.AreEqual(901, again.BookingId);
        Assert.AreEqual(1, stub.Count("addclienttoclass"));
    }

    [TestMethod]
    public async Task ACancelWhoseReplyCannotBeReadIsSettledByReReading()
    {
        var stub = new Stub();
        var (gateway, clock) = NewGateway(stub);
        stub.Respond = (req, n) =>
        {
            var path = req.RequestUri!.AbsolutePath.ToLowerInvariant();
            if (path.EndsWith("usertoken/issue")) return Token(clock.Now.AddHours(24));
            if (path.EndsWith("site/sites")) return Json(HttpStatusCode.OK, Sites);
            if (path.EndsWith("removeclientfromclass")) return Json(HttpStatusCode.OK, "this is not json");
            if (path.EndsWith("client/clientschedule")) return Json(HttpStatusCode.OK, """{"PaginationResponse":{"PageSize":0,"TotalResults":0},"Visits":[]}""");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var service = NewService(gateway, out var db);
        db.StudioBookings.Add(new StudioBooking
        {
            Key = "class:100:55", UserName = "shopper", Kind = StudioBookingKind.Class, State = StudioBookingState.Booked,
            MindbodyClientId = "100", MindbodyBookingId = 900, ClassId = 55,
            StartTime = new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.FromHours(-8)),
        });
        db.SaveChanges();

        var result = await service.CancelAsync("shopper", StudioBookingKind.Class, 900, Guid.NewGuid(), default);

        Assert.AreEqual("Cancelled", result.Status);
        Assert.AreEqual(1, stub.Count("removeclientfromclass"));
        Assert.AreEqual(StudioBookingState.Cancelled, (await db.StudioBookings.SingleAsync()).State);
    }

    [TestMethod]
    public async Task ABookingOfAnotherShopperCannotBeCancelled()
    {
        var (gateway, _) = NewGateway(new Stub());
        var service = NewService(gateway, out var db);
        db.StudioBookings.Add(new StudioBooking
        {
            Key = "class:200:55", UserName = "someone-else", Kind = StudioBookingKind.Class, State = StudioBookingState.Booked,
            MindbodyClientId = "200", MindbodyBookingId = 77, ClassId = 55,
        });
        db.SaveChanges();

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() =>
            service.CancelAsync("shopper", StudioBookingKind.Class, 77, Guid.NewGuid(), default));

        Assert.AreEqual(HttpStatusCode.NotFound, ex.StatusCode);
    }

    [TestMethod]
    public async Task TheHostRefusesToStartWithABlankMindbodyCredential()
    {
        var validator = new MindbodySettingsValidator();
        var result = validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = " ", Username = "u", Password = "p" });
        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Mindbody:SiteId");
        Assert.IsFalse(result.FailureMessage.Contains("Mindbody:ApiKey"));
        await Task.CompletedTask;
    }
}
