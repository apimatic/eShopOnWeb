using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.StudioAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The studio's HTTP seam faked: a connection that dies mid-write must be settled by re-reading.</summary>
[TestClass]
public class StudioServiceStubTest
{
    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> Paths { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            return Task.FromResult(responder(request));
        }
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static (StudioService Service, Stub Stub, CatalogContext Db) Build(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var stub = new Stub(responder);
        var client = new MindbodyPublicApiClient(new HttpClient(stub), new MindbodyPublicApiClientOptions
        {
            ApiKey = "test-key",
            Retry = MindbodyPublicApi.Core.Configuration.RetryOptions.Disabled(),
        });
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Mindbody:SiteId"] = "1" }).Build();
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.StudioClients.Add(new StudioClient
        {
            BuyerUserName = "shopper@example.com", MindbodyClientId = "C1", HomeLocationId = 1,
            State = StudioClientState.Active, CreatedAt = DateTimeOffset.UtcNow,
        });
        db.SaveChanges();
        var gateway = new MindbodyGateway(client, config, NullLogger<MindbodyGateway>.Instance);
        return (new StudioService(gateway, db, NullLogger<StudioService>.Instance), stub, db);
    }

    private static HttpResponseMessage Route(HttpRequestMessage r, Func<HttpResponseMessage> addToClass)
    {
        var path = r.RequestUri!.AbsolutePath.ToLowerInvariant();
        if (path.EndsWith("/usertoken/issue")) return Json("""{"TokenType":"Bearer","AccessToken":"t","Expires":"2099-01-01T00:00:00Z"}""");
        if (path.EndsWith("/site/sites")) return Json("""{"Sites":[{"Id":1,"TimeZone":"America/Los_Angeles"}]}""");
        if (path.EndsWith("/class/classes")) return Json("""{"PaginationResponse":{"TotalResults":1},"Classes":[{"Id":5,"Active":true,"IsCanceled":false,"WebCapacity":10,"WebBooked":0,"StartDateTime":"2099-01-01T10:00:00","EndDateTime":"2099-01-01T11:00:00"}]}""");
        if (path.EndsWith("/class/addclienttoclass")) return addToClass();
        if (path.EndsWith("/class/classvisits")) return Json("""{"Class":{"Id":5,"Visits":[{"Id":77,"ClientId":"C1","ClassId":5}]}}""");
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task AConnectionThatDiesDuringTheBookingIsSettledByReReadingTheVisits()
    {
        var (service, stub, db) = Build(r => Route(r, () => throw new HttpRequestException("connection reset")));

        var booking = await service.BookClassAsync("shopper@example.com",
            new ClassBookingBody { ClassId = 5, StartTime = DateTimeOffset.Parse("2099-01-01T10:00:00-08:00") }, default);

        Assert.AreEqual(77, booking.BookingId);
        Assert.AreEqual(1, stub.Paths.Count(p => p.EndsWith("/class/addclienttoclass")), "the write is sent once");
        var row = await db.StudioBookings.SingleAsync();
        Assert.AreEqual(StudioBookingState.Booked, row.State);
        Assert.AreEqual(77, row.MindbodyBookingId);
    }

    [TestMethod]
    public async Task AReSentBookingAnswersWithTheStoredOneAndDoesNotReachTheStudio()
    {
        var (service, stub, _) = Build(r => Route(r, () => Json("""{"Visit":{"Id":78,"ClassId":5,"ClientId":"C1"}}""")));
        var body = new ClassBookingBody { ClassId = 5, StartTime = DateTimeOffset.Parse("2099-01-01T10:00:00-08:00") };

        var first = await service.BookClassAsync("shopper@example.com", body, default);
        var second = await service.BookClassAsync("shopper@example.com", body, default);

        Assert.AreEqual(78, first.BookingId);
        Assert.AreEqual(78, second.BookingId);
        Assert.AreEqual(1, stub.Paths.Count(p => p.EndsWith("/class/addclienttoclass")));
    }

    [TestMethod]
    public async Task ClassTimesCarryTheStudiosOffsetNotTheServers()
    {
        var (service, _, _) = Build(r => Route(r, () => Json("{}")));

        var list = await service.ListClassesAsync(new DateOnly(2099, 1, 1), new DateOnly(2099, 1, 1), default);

        Assert.AreEqual(1, list.Classes.Count);
        Assert.AreEqual(TimeSpan.FromHours(-8), list.Classes[0].StartTime.Offset);
        Assert.AreEqual(10, list.Classes[0].StartTime.Hour);
    }
}
