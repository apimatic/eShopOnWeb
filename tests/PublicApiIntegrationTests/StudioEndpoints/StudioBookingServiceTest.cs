using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The booking claims, driven through the real SDK client over a stubbed HTTP transport.</summary>
[TestClass]
public class StudioBookingServiceTest
{
    private const string User = "shopper@example.com";
    private const int ClassId = 77;

    private sealed class Studio : HttpMessageHandler
    {
        public int AddCalls;
        public int CancelCalls;
        public bool DropConnectionOnAdd;
        public bool DropConnectionOnCancel;
        // What the studio holds for the client once an add reached it.
        public bool ClassBooked;
        public bool AddReachesStudioBeforeDrop = true;
        public readonly List<string> Calls = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.ToLowerInvariant();
            lock (Calls) Calls.Add(request.Method + " " + path);
            HttpResponseMessage Json(string body, HttpStatusCode code = HttpStatusCode.OK) =>
                new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"), RequestMessage = request };

            if (path.EndsWith("/usertoken/issue"))
                return Json("{\"AccessToken\":\"tok\",\"TokenType\":\"Bearer\",\"Expires\":\"" + DateTimeOffset.UtcNow.AddHours(24).ToString("o") + "\"}");
            if (path.EndsWith("/site/sites"))
                return Json("{\"Sites\":[{\"Id\":-99,\"TimeZone\":\"America/Los_Angeles\"}]}");
            if (path.EndsWith("/class/classes"))
                return Json("{\"PaginationResponse\":{\"RequestedLimit\":100,\"RequestedOffset\":0,\"PageSize\":1,\"TotalResults\":1},\"Classes\":[{\"Id\":" + ClassId +
                            ",\"StartDateTime\":\"2099-01-05T10:00:00+05:00\",\"EndDateTime\":\"2099-01-05T11:00:00+05:00\",\"IsCanceled\":false,\"Active\":true,\"IsAvailable\":true,\"WebCapacity\":10,\"WebBooked\":0,\"MaxCapacity\":10,\"TotalBooked\":0}]}");
            if (path.EndsWith("/class/addclienttoclass"))
            {
                Interlocked.Increment(ref AddCalls);
                await Task.Delay(150, ct); // a slow studio: the twin request arrives while this one is in flight
                if (AddReachesStudioBeforeDrop) ClassBooked = true;
                if (DropConnectionOnAdd) throw new HttpRequestException("connection reset");
                return Json("{\"Visit\":{\"Id\":555,\"ClassId\":" + ClassId + ",\"ClientId\":\"c1\"}}");
            }
            if (path.EndsWith("/client/clientvisits"))
                return Json(ClassBooked
                    ? "{\"PaginationResponse\":{\"TotalResults\":1},\"Visits\":[{\"Id\":555,\"ClassId\":" + ClassId + ",\"ClientId\":\"c1\",\"StartDateTime\":\"2099-01-05T10:00:00+05:00\",\"EndDateTime\":\"2099-01-05T11:00:00+05:00\"}]}"
                    : "{\"PaginationResponse\":{\"TotalResults\":0},\"Visits\":[]}");
            if (path.EndsWith("/class/removeclientfromclass"))
            {
                Interlocked.Increment(ref CancelCalls);
                ClassBooked = false;
                if (DropConnectionOnCancel) throw new HttpRequestException("connection reset");
                return Json("{\"Class\":{\"Id\":" + ClassId + "}}");
            }
            return Json("{}", HttpStatusCode.NotFound);
        }
    }

    private sealed class FixedOptions : IOptionsMonitor<MindbodyOptions>
    {
        public MindbodyOptions CurrentValue { get; } = new() { ApiKey = "k", SiteId = "-99", Username = "u", Password = "p" };
        public MindbodyOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodyOptions, string?> listener) => null;
    }

    private sealed class Fixture
    {
        public Studio Handler { get; } = new();
        public string DbName { get; } = Guid.NewGuid().ToString();
        private readonly MindbodyGateway _gateway;

        public Fixture()
        {
            var options = new FixedOptions();
            var client = new MindbodyPublicApiClient(new HttpClient(Handler), new MindbodyPublicApiClientOptions
            {
                ApiKey = "k",
                Timeout = TimeSpan.FromSeconds(10),
                Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 0 },
            });
            var tokens = new StaffTokenProvider(client, options, TimeProvider.System, NullLogger<StaffTokenProvider>.Instance);
            _gateway = new MindbodyGateway(client, tokens, options, new MemoryCache(new MemoryCacheOptions()),
                TimeProvider.System, NullLogger<MindbodyGateway>.Instance);

            // The shopper already has a studio client: this test is about the bookings.
            using var db = NewDb();
            db.StudioClients.Add(new StudioClient { UserName = User, State = StudioClaimState.Done, MindbodyClientId = "c1", HomeLocationId = 1 });
            db.SaveChanges();
        }

        public AppIdentityDbContext NewDb() =>
            new(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(DbName).Options);

        // One service per request, as in the host (scoped), all sharing the store and the studio.
        public StudioService NewService() =>
            new(_gateway, NewDb(), null!, TimeProvider.System, NullLogger<StudioService>.Instance);
    }

    [TestMethod]
    public async Task TwoIdenticalBookingsReachTheStudioOnceAndBothSucceedWithTheSameBooking()
    {
        var f = new Fixture();

        var results = await Task.WhenAll(
            f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default),
            f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default));

        Assert.AreEqual(1, f.Handler.AddCalls);
        Assert.AreEqual(555, results[0].BookingId);
        Assert.AreEqual(555, results[1].BookingId);
    }

    [TestMethod]
    public async Task ARepeatedBookingGetsTheSameSuccessWithoutCallingTheStudio()
    {
        var f = new Fixture();
        var first = await f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default);
        var calls = f.Handler.Calls.Count;

        var again = await f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default);

        Assert.AreEqual(first.BookingId, again.BookingId);
        Assert.AreEqual(calls, f.Handler.Calls.Count);
    }

    [TestMethod]
    public async Task ConnectionLostAfterTheStudioActedIsSettledByLookingTheBookingUp()
    {
        var f = new Fixture();
        f.Handler.DropConnectionOnAdd = true;

        var booking = await f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default);

        Assert.AreEqual(555, booking.BookingId);
        Assert.AreEqual(1, f.Handler.AddCalls);
    }

    [TestMethod]
    public async Task ConnectionLostBeforeTheStudioActedIsNotReportedAsABooking()
    {
        var f = new Fixture();
        f.Handler.DropConnectionOnAdd = true;
        f.Handler.AddReachesStudioBeforeDrop = false;

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(
            () => f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default));

        Assert.AreEqual(503, ex.StatusCode);
    }

    [TestMethod]
    public async Task CancelIsRepeatableAndHitsTheStudioOnce()
    {
        var f = new Fixture();
        await f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default);

        var results = await Task.WhenAll(
            f.NewService().CancelClassBookingAsync(User, 555, default),
            f.NewService().CancelClassBookingAsync(User, 555, default));
        var third = await f.NewService().CancelClassBookingAsync(User, 555, default);

        Assert.AreEqual(1, f.Handler.CancelCalls);
        Assert.IsTrue(results.All(r => r.Status == "cancelled") && third.Status == "cancelled");
    }

    [TestMethod]
    public async Task ConnectionLostDuringCancelIsSettledByLookingTheBookingUp()
    {
        var f = new Fixture();
        await f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default);
        f.Handler.DropConnectionOnCancel = true;

        var result = await f.NewService().CancelClassBookingAsync(User, 555, default);

        Assert.AreEqual("cancelled", result.Status);
    }

    [TestMethod]
    public async Task ABookingThatIsNotTheShoppersIsNotFound()
    {
        var f = new Fixture();
        await f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(
            () => f.NewService().CancelClassBookingAsync("someone-else@example.com", 555, default));

        Assert.AreEqual(404, ex.StatusCode);
    }

    [TestMethod]
    public async Task ABookingCanBeMadeAgainAfterItWasCancelled()
    {
        var f = new Fixture();
        await f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default);
        await f.NewService().CancelClassBookingAsync(User, 555, default);

        var again = await f.NewService().BookClassAsync(User, new ClassBookingRequest { ClassId = ClassId }, false, default);

        Assert.AreEqual(2, f.Handler.AddCalls);
        Assert.AreEqual(555, again.BookingId);
    }
}
