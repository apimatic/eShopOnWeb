using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The failure paths a live sandbox cannot be made to produce on demand (a dropped connection, a refusal, an expiring
/// token). The real SDK client runs over a stubbed HTTP transport; nothing about Mindbody's answers is invented
/// beyond the failure being injected.
/// </summary>
[TestClass]
public class StudioServiceFailureTest
{
    private const string Shopper = "shopper@example.com";

    private sealed class Router : HttpMessageHandler
    {
        public ConcurrentQueue<(HttpMethod Method, string Path)> Requests { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue((request.Method, request.RequestUri!.AbsolutePath));
            var response = Respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }

        public int Count(HttpMethod method, string pathEnd) =>
            Requests.Count(r => r.Method == method && r.Path.EndsWith(pathEnd, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // The routes every scenario needs, answered the way the sandbox answers them.
    private static HttpResponseMessage Standard(HttpRequestMessage r, ManualClock clock, Router router)
    {
        var path = r.RequestUri!.AbsolutePath;
        if (path.EndsWith("/usertoken/issue"))
        {
            return Json($$"""{"TokenType":"Bearer","AccessToken":"tok-{{router.Count(HttpMethod.Post, "/usertoken/issue")}}","Expires":"{{clock.Now.AddHours(24):O}}"}""");
        }

        if (path.EndsWith("/site/sites"))
        {
            return Json("""{"Sites":[{"Id":12345,"TimeZone":"America/Los_Angeles"}]}""");
        }

        if (path.EndsWith("/class/classes"))
        {
            return Json("""
                {"PaginationResponse":{"RequestedLimit":100,"RequestedOffset":0,"PageSize":1,"TotalResults":1},
                 "Classes":[{"Id":4242,"IsCanceled":false,"Active":true,
                   "StartDateTime":"2099-01-02T07:00:00","EndDateTime":"2099-01-02T08:00:00",
                   "Location":{"Id":1,"Name":"Clubville"},"ClassDescription":{"Name":"Yoga"}}]}
                """);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static (StudioService Service, Router Router, CatalogContext Db, MindbodyApi Api, ManualClock Clock) Build(Func<HttpRequestMessage, ManualClock, Router, HttpResponseMessage?> custom)
    {
        var clock = new ManualClock();
        var router = new Router();
        router.Respond = r => custom(r, clock, router) ?? Standard(r, clock, router);

        var settings = new MindbodySettings { ApiKey = "test", SiteId = "12345", Username = "u", Password = "p" };
        var client = new MindbodyPublicApiClient(new HttpClient(router) { Timeout = Timeout.InfiniteTimeSpan }, new MindbodyPublicApiClientOptions
        {
            ApiKey = "test",
            TimeProvider = clock,
            Retry = MindbodyPublicApi.Core.Configuration.RetryOptions.Disabled(),
        });
        var api = new MindbodyApi(client, settings, clock, NullLogger<MindbodyApi>.Instance);
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.StudioClients.Add(new StudioClient
        {
            ShopperUserName = Shopper,
            MindbodyClientId = "100",
            HomeLocationId = 1,
            Status = StudioClient.ReadyStatus,
            CreatedUtc = clock.Now.UtcDateTime,
        });
        db.SaveChanges();

        var service = new StudioService(db, api, new SiteClock(api, clock), NullLogger<StudioService>.Instance);
        return (service, router, db, api, clock);
    }

    [TestMethod]
    public async Task ADroppedConnectionOnABookingIsSettledByReadingMindbodyBack()
    {
        var (service, router, db, _, _) = Build((r, _, _) =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.EndsWith("/class/addclienttoclass"))
            {
                throw new HttpRequestException("connection reset");
            }

            if (path.EndsWith("/client/clientschedule"))
            {
                return Json("""{"Visits":[{"ClassId":4242,"Id":55,"LateCancelled":false}]}""");
            }

            return null;
        });

        var (booking, created) = await service.BookClassAsync(Shopper, new ClassBookingRequest { ClassId = 4242 }, CancellationToken.None);

        Assert.IsTrue(created);
        Assert.AreEqual("Booked", booking.Status);
        Assert.AreEqual(1, router.Count(HttpMethod.Post, "/class/addclienttoclass"), "the write is sent at most once");
        Assert.AreEqual(1, router.Count(HttpMethod.Get, "/client/clientschedule"), "the outcome was settled by re-reading");
        var row = await db.StudioBookings.SingleAsync();
        Assert.AreEqual(StudioBooking.BookedStatus, row.Status);
        Assert.AreEqual(55L, row.MindbodyReferenceId);
    }

    [TestMethod]
    public async Task ADroppedConnectionThatLeftNoBookingReleasesTheClaim()
    {
        var (service, _, db, _, _) = Build((r, _, _) =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.EndsWith("/class/addclienttoclass"))
            {
                throw new HttpRequestException("connection reset");
            }

            return path.EndsWith("/client/clientschedule") ? Json("""{"Visits":[]}""") : null;
        });

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(
            () => service.BookClassAsync(Shopper, new ClassBookingRequest { ClassId = 4242 }, CancellationToken.None));

        Assert.AreEqual(503, ex.StatusCode);
        Assert.AreEqual(0, await db.StudioBookings.CountAsync(), "the shopper can simply try again");
    }

    [TestMethod]
    public async Task AnUnreadableBookingStillSettlesWhenMindbodyCannotBeReadEither()
    {
        var (service, _, db, _, _) = Build((r, _, _) =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.EndsWith("/class/addclienttoclass"))
            {
                throw new HttpRequestException("connection reset");
            }

            return path.EndsWith("/client/clientschedule") ? Json("{}", HttpStatusCode.ServiceUnavailable) : null;
        });

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(
            () => service.BookClassAsync(Shopper, new ClassBookingRequest { ClassId = 4242 }, CancellationToken.None));

        // Unknown, not failed: the claim stays so that the repeat request settles it instead of booking twice.
        Assert.AreEqual(503, ex.StatusCode);
        Assert.AreEqual(StudioBooking.PendingStatus, (await db.StudioBookings.SingleAsync()).Status);
    }

    [TestMethod]
    public async Task AMindbodyRefusalAnswers422WithItsReasonAndReleasesTheClaim()
    {
        var (service, router, db, _, _) = Build((r, _, _) =>
            r.RequestUri!.AbsolutePath.EndsWith("/class/addclienttoclass")
                ? Json("""{"Error":{"Message":"The class is full.","Code":"ClassFull"}}""", HttpStatusCode.BadRequest)
                : null);

        var ex = await Assert.ThrowsExceptionAsync<MindbodyRefusedException>(
            () => service.BookClassAsync(Shopper, new ClassBookingRequest { ClassId = 4242 }, CancellationToken.None));

        Assert.AreEqual(422, ex.StatusCode);
        StringAssert.Contains(ex.Message, "The class is full.");
        Assert.AreEqual(1, router.Count(HttpMethod.Post, "/class/addclienttoclass"));
        Assert.AreEqual(0, await db.StudioBookings.CountAsync());
    }

    [TestMethod]
    public async Task ARepeatedBookingDoesNotCallMindbodyAgain()
    {
        var (service, router, _, _, _) = Build((r, _, _) =>
            r.RequestUri!.AbsolutePath.EndsWith("/class/addclienttoclass")
                ? Json("""{"Visit":{"Id":77,"ClassId":4242,"ClientId":"100"}}""")
                : null);

        var first = await service.BookClassAsync(Shopper, new ClassBookingRequest { ClassId = 4242 }, CancellationToken.None);
        var second = await service.BookClassAsync(Shopper, new ClassBookingRequest { ClassId = 4242 }, CancellationToken.None);

        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Booking.BookingId, second.Booking.BookingId);
        Assert.AreEqual(1, router.Count(HttpMethod.Post, "/class/addclienttoclass"));
    }

    [TestMethod]
    public async Task TheStaffTokenIsSharedThenReplacedAfterItExpires()
    {
        var (service, router, _, _, clock) = Build((_, _, _) => null);

        await service.ListClassesAsync(new DateOnly(2099, 1, 1), new DateOnly(2099, 1, 3), CancellationToken.None);
        await service.ListClassesAsync(new DateOnly(2099, 1, 1), new DateOnly(2099, 1, 3), CancellationToken.None);
        Assert.AreEqual(1, router.Count(HttpMethod.Post, "/usertoken/issue"), "one token serves many requests");

        clock.Now = clock.Now.AddHours(25); // the app has been running for a day and the token has expired
        await service.ListClassesAsync(new DateOnly(2099, 1, 1), new DateOnly(2099, 1, 3), CancellationToken.None);
        Assert.AreEqual(2, router.Count(HttpMethod.Post, "/usertoken/issue"), "an expired token is replaced, not served");
    }

    [TestMethod]
    public async Task ClassListTimesAreTheSitesLocalTimesWithItsOffset()
    {
        var (service, _, _, _, _) = Build((_, _, _) => null);

        var list = await service.ListClassesAsync(new DateOnly(2099, 1, 2), new DateOnly(2099, 1, 2), CancellationToken.None);

        Assert.AreEqual(1, list.Classes.Count);
        Assert.AreEqual(new DateTimeOffset(2099, 1, 2, 7, 0, 0, TimeSpan.FromHours(-8)), list.Classes[0].StartTime);
        Assert.AreEqual(TimeSpan.FromHours(-8), list.Classes[0].EndTime.Offset);
    }
}
