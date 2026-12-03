using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The connection to Mindbody fails after a booking write may have landed. This is the only place the
/// transport is faked (nothing else could make a real connection fail on demand); the response bodies are
/// the shapes Mindbody returns.
/// </summary>
[TestClass]
public class UnknownOutcomeTest
{
    private sealed class Settings : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue { get; } = new()
        {
            ApiKey = "test", SiteId = "1", Username = "test", Password = "test",
        };
        public MindbodySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private sealed class Stub : HttpMessageHandler
    {
        public List<string> Paths { get; } = new();
        public bool VisitLanded { get; init; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.ToLowerInvariant();
            Paths.Add(request.Method + " " + path);
            string Json(string body) => body;
            var json = path switch
            {
                var p when p.EndsWith("/usertoken/issue") => """{"AccessToken":"t","Expires":"2999-01-01T00:00:00Z"}""",
                var p when p.EndsWith("/site/sites") => """{"Sites":[{"TimeZone":"America/Los_Angeles"}]}""",
                var p when p.EndsWith("/class/classes") =>
                    """{"Classes":[{"Id":5,"Active":true,"IsCanceled":false,"MaxCapacity":10,"TotalBooked":1,"StartDateTime":"2999-01-01T09:00:00","EndDateTime":"2999-01-01T10:00:00"}],"PaginationResponse":{"TotalResults":1}}""",
                var p when p.EndsWith("/client/clientvisits") => VisitLanded
                    ? """{"Visits":[{"Id":777,"ClassId":5,"ClientId":"c1","Action":"Added"}]}"""
                    : """{"Visits":[]}""",
                var p when p.EndsWith("/class/addclienttoclass") => throw new HttpRequestException("connection reset"),
                _ => throw new InvalidOperationException("unexpected call " + path),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Json(json), Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static (StudioService Service, CatalogContext Db, Stub Http) Build(bool visitLanded)
    {
        var http = new Stub { VisitLanded = visitLanded };
        var client = new MindbodyPublicApiClient(new HttpClient(http), new MindbodyPublicApiClientOptions { ApiKey = "test" });
        var settings = new Settings();
        var tokens = new StaffTokenProvider(client, settings, NullLogger<StaffTokenProvider>.Instance);
        var clock = new SiteClock(client, tokens, settings, NullLogger<SiteClock>.Instance);
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.StudioClients.Add(new StudioClient { UserId = "u1", State = StudioState.Active, MindbodyClientId = "c1", HomeLocationId = 1 });
        db.SaveChanges();
        var service = new StudioService(client, tokens, clock, db, null!, settings, NullLogger<StudioService>.Instance);
        return (service, db, http);
    }

    [TestMethod]
    public async Task ConnectionFailureAfterTheWriteIsSettledByReReadingTheVisit()
    {
        var (service, db, http) = Build(visitLanded: true);

        var booking = await service.BookClassAsync(new ApplicationUser { Id = "u1" }, new ClassBookingRequestBody { ClassId = 5 }, default);

        Assert.AreEqual(777, booking.BookingId);
        Assert.AreEqual(1, http.Paths.Count(p => p.EndsWith("/class/addclienttoclass")), "the write is sent once, never resent");
        var row = db.StudioClassBookings.Single();
        Assert.AreEqual(StudioState.Booked, row.State);
        Assert.AreEqual(777, row.VisitId);
    }

    [TestMethod]
    public async Task ConnectionFailureWithNoVisitFoundIsRecordedAsUnknownAndNeverAsABookedOrFailedBooking()
    {
        var (service, db, http) = Build(visitLanded: false);

        var ex = await Assert.ThrowsExceptionAsync<StudioOutcomeUnknownException>(() =>
            service.BookClassAsync(new ApplicationUser { Id = "u1" }, new ClassBookingRequestBody { ClassId = 5 }, default));

        Assert.AreEqual(503, ex.StatusCode);
        Assert.AreEqual(StudioState.Unknown, db.StudioClassBookings.Single().State);
        Assert.AreEqual(1, http.Paths.Count(p => p.EndsWith("/class/addclienttoclass")));
    }
}
