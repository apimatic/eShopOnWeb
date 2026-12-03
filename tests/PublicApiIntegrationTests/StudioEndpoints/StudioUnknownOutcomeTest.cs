using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Fails the connection to the studio at the transport (the one seam the SDK exposes) right after a write may have
/// reached it, and checks the app settles the outcome from the studio's own records before it answers.
/// Offline: needs no sandbox.
/// </summary>
[TestClass]
public class StudioUnknownOutcomeTest
{
    private sealed class FaultyStudio : HttpMessageHandler
    {
        public bool VisitsContainTheBooking { get; init; }
        public int AddToClassCalls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath.ToLowerInvariant();
            if (path.EndsWith("/usertoken/issue"))
                return Json("""{"AccessToken":"t","TokenType":"Bearer","Expires":"2099-01-01T00:00:00Z"}""");
            if (path.EndsWith("/site/sites"))
                return Json("""{"Sites":[{"Id":-99,"TimeZone":"America/Los_Angeles"}]}""");
            if (path.EndsWith("/class/classes"))
                return Json("""{"PaginationResponse":{"TotalResults":1},"Classes":[{"Id":5,"StartDateTime":"2030-01-08T10:00:00","EndDateTime":"2030-01-08T11:00:00","IsCanceled":false,"Active":true,"MaxCapacity":10,"TotalBooked":1}]}""");
            if (path.EndsWith("/class/addclienttoclass"))
            {
                Interlocked.Increment(ref AddToClassCalls);
                throw new HttpRequestException("connection reset after the request was sent");
            }
            if (path.EndsWith("/client/clientvisits"))
                return Json(VisitsContainTheBooking
                    ? """{"PaginationResponse":{"TotalResults":1},"Visits":[{"Id":777,"ClassId":5,"ClientId":"C1","StartDateTime":"2030-01-08T10:00:00"}]}"""
                    : """{"PaginationResponse":{"TotalResults":0},"Visits":[]}""");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"Error":{"Message":"unexpected","Code":"NotFound"}}""", Encoding.UTF8, "application/json") });
        }

        private static Task<HttpResponseMessage> Json(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static async Task<(HttpClient Client, WebApplicationFactory<Program> App, Guid Marker, string UserId)> ArrangeAsync(FaultyStudio studio)
    {
        var app = ProgramTest.Application.WithWebHostBuilder(b => b.ConfigureServices(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => studio)));
        string name = $"studio-fault-{Guid.NewGuid():N}@example.com";
        string userId;
        using (var scope = app.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser { UserName = name, Email = name, EmailConfirmed = true };
            Assert.IsTrue((await users.CreateAsync(user, "Pass@word1!")).Succeeded);
            userId = user.Id;
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            db.StudioClients.Add(new StudioClient { UserId = userId, Status = StudioStatus.Ready, MindbodyClientId = "C1", Email = name, FirstName = "A", LastName = "B", HomeLocationId = 1 });
            await db.SaveChangesAsync();
        }
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateToken(name, Array.Empty<string>()));
        return (client, app, Guid.Empty, userId);
    }

    [TestMethod]
    public async Task A_booking_whose_connection_drops_is_settled_from_the_studios_visits_when_it_landed()
    {
        var studio = new FaultyStudio { VisitsContainTheBooking = true };
        var (client, app, _, userId) = await ArrangeAsync(studio);

        var r = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 5 });

        Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        Assert.AreEqual(777, (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("bookingId").GetInt64());
        Assert.AreEqual(1, studio.AddToClassCalls, "the write is sent once, never resent by the SDK");
        using var scope = app.Services.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<CatalogContext>().StudioBookings.SingleAsync(b => b.UserId == userId);
        Assert.AreEqual(StudioStatus.Booked, row.Status);
        Assert.AreEqual(777, row.ProviderBookingId);
    }

    [TestMethod]
    public async Task A_booking_whose_connection_drops_and_never_landed_releases_the_claim_and_says_so()
    {
        var studio = new FaultyStudio { VisitsContainTheBooking = false };
        var (client, app, _, userId) = await ArrangeAsync(studio);

        var r = await client.PostAsJsonAsync("api/studio/class-bookings", new { classId = 5 });

        Assert.AreEqual(HttpStatusCode.GatewayTimeout, r.StatusCode);
        StringAssert.Contains(await r.Content.ReadAsStringAsync(), "nothing was booked");
        using var scope = app.Services.CreateScope();
        Assert.AreEqual(0, await scope.ServiceProvider.GetRequiredService<CatalogContext>().StudioBookings.CountAsync(b => b.UserId == userId), "the claim is released so a retry can book");
    }
}
