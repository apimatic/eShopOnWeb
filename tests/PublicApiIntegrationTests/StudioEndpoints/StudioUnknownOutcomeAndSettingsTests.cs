using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// A write whose connection dies after Mindbody received it. The write really reaches the Mindbody sandbox;
/// only the answer is lost, so the app has to settle the outcome by re-reading.
/// </summary>
[TestClass]
public class StudioUnknownOutcomeAndSettingsTests
{
    private sealed class LoseTheAnswerHandler : DelegatingHandler
    {
        private readonly string _pathSuffix;
        private int _armed;

        public LoseTheAnswerHandler(string pathSuffix) => _pathSuffix = pathSuffix;

        /// <summary>The next write to the path reaches Mindbody, but its answer is lost.</summary>
        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post &&
                request.RequestUri!.AbsolutePath.EndsWith(_pathSuffix, StringComparison.OrdinalIgnoreCase) &&
                Interlocked.Exchange(ref _armed, 0) == 1)
            {
                response.Dispose();
                throw new HttpRequestException("connection reset after the request was sent");
            }
            return response;
        }
    }

    private static WebApplicationFactory<Program> LosingAnswers(LoseTheAnswerHandler handler) =>
        ProgramTest.Create(builder => builder.ConfigureServices(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() =>
                {
                    handler.InnerHandler = new SocketsHttpHandler();
                    return handler;
                })));

    private static Dictionary<string, object?> FirstBookingOf(int classId) => new()
    {
        ["classId"] = classId, ["homeLocationId"] = 1, ["streetAddress"] = "123 Main St", ["city"] = "San Luis Obispo",
        ["state"] = "CA", ["postalCode"] = "93401", ["dateOfBirth"] = "1990-05-20", ["mobilePhone"] = "8055550100",
        ["referredBy"] = "Google"
    };

    [TestMethod]
    public async Task ClassBooking_WhenTheAnswerIsLost_IsSettledByReReading_NotReportedAsFailed()
    {
        var lose = new LoseTheAnswerHandler("/class/addclienttoclass");
        using var app = LosingAnswers(lose);
        var user = "studio-d@example.com";
        await StudioEndpointsTests.EnsureShopperAsync(app, user);
        var shopper = StudioEndpointsTests.As(app, user);
        var classId = (await StudioEndpointsTests.AttendableClassesAsync(shopper))[3].GetProperty("classId").GetInt32();

        // warm the studio client first so the lost answer is the booking's
        var warm = await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBookingOf((await StudioEndpointsTests.AttendableClassesAsync(shopper))[7].GetProperty("classId").GetInt32()));
        Assert.AreEqual(HttpStatusCode.OK, warm.StatusCode, await warm.Content.ReadAsStringAsync());

        lose.Arm();
        var response = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var bookingId = (await StudioEndpointsTests.JsonAsync(response)).GetProperty("bookingId").GetInt64();

        // exactly one place was made, and the resend answers with it
        var resend = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(bookingId, (await StudioEndpointsTests.JsonAsync(resend)).GetProperty("bookingId").GetInt64());

        await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");
        await shopper.DeleteAsync($"api/studio/class-bookings/{(await StudioEndpointsTests.JsonAsync(warm)).GetProperty("bookingId").GetInt64()}");
    }

    [TestMethod]
    public async Task AppointmentBooking_WhenTheAnswerIsLost_IsSettledByReReading()
    {
        var lose = new LoseTheAnswerHandler("/appointment/addappointment");
        using var app = LosingAnswers(lose);
        var user = "studio-f@example.com";
        await StudioEndpointsTests.EnsureShopperAsync(app, user);
        var shopper = StudioEndpointsTests.As(app, user);

        // make the shopper a studio client first, so the lost answer is the appointment's
        var classes = await StudioEndpointsTests.AttendableClassesAsync(shopper);
        var warm = await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBookingOf(classes[8].GetProperty("classId").GetInt32()));
        Assert.AreEqual(HttpStatusCode.OK, warm.StatusCode, await warm.Content.ReadAsStringAsync());

        for (var day = 6; day < 16; day++)
        {
            var date = DateTime.UtcNow.AddDays(day).ToString("yyyy-MM-dd");
            var slots = await StudioEndpointsTests.JsonAsync(await shopper.GetAsync($"api/studio/slots?sessionTypeId=200&from={date}&to={date}"));
            var start = slots.GetProperty("slots").EnumerateArray().Skip(10).First().GetProperty("startTime").GetString();
            lose.Arm();
            var response = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 200, startTime = start });
            if (response.StatusCode != HttpStatusCode.OK) continue; // no free trainer then: try another day
            var id = (await StudioEndpointsTests.JsonAsync(response)).GetProperty("bookingId").GetInt64();
            var resend = await shopper.PostAsJsonAsync("api/studio/appointment-bookings", new { sessionTypeId = 200, startTime = start });
            Assert.AreEqual(id, (await StudioEndpointsTests.JsonAsync(resend)).GetProperty("bookingId").GetInt64());
            await shopper.DeleteAsync($"api/studio/appointment-bookings/{id}");
            await shopper.DeleteAsync($"api/studio/class-bookings/{(await StudioEndpointsTests.JsonAsync(warm)).GetProperty("bookingId").GetInt64()}");
            return;
        }
        Assert.Fail("no free trainer found in the next days");
    }

    [TestMethod]
    public async Task ClassCancel_WhenTheAnswerIsLost_IsSettledByReReading()
    {
        var lose = new LoseTheAnswerHandler("/class/removeclientfromclass");
        using var app = LosingAnswers(lose);
        var user = "studio-g@example.com";
        await StudioEndpointsTests.EnsureShopperAsync(app, user);
        var shopper = StudioEndpointsTests.As(app, user);
        var classId = (await StudioEndpointsTests.AttendableClassesAsync(shopper))[5].GetProperty("classId").GetInt32();
        var booked = await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBookingOf(classId));
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode, await booked.Content.ReadAsStringAsync());
        var id = (await StudioEndpointsTests.JsonAsync(booked)).GetProperty("bookingId").GetInt64();

        lose.Arm();
        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{id}");
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync($"api/studio/class-bookings/{id}")).StatusCode);
    }

    [TestMethod]
    public async Task ClientCreation_WhenTheAnswerIsLost_IsSettledByReReading()
    {
        var lose = new LoseTheAnswerHandler("/client/addclient");
        using var app = LosingAnswers(lose);
        var user = "studio-h@example.com";
        await StudioEndpointsTests.EnsureShopperAsync(app, user);
        var shopper = StudioEndpointsTests.As(app, user);
        var classId = (await StudioEndpointsTests.AttendableClassesAsync(shopper))[6].GetProperty("classId").GetInt32();
        lose.Arm();
        var booked = await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBookingOf(classId));
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode, await booked.Content.ReadAsStringAsync());
        await shopper.DeleteAsync($"api/studio/class-bookings/{(await StudioEndpointsTests.JsonAsync(booked)).GetProperty("bookingId").GetInt64()}");
    }

    // ------------------------------------------------------------------ settings

    [TestMethod]
    public void TheHostRefusesToStart_WhenAMindbodySettingIsMissingOrBlank()
    {
        foreach (var key in new[] { "ApiKey", "SiteId", "Username", "Password" })
        {
            var ex = Assert.ThrowsException<InvalidOperationException>(() =>
                ProgramTest.CreateWith(new Dictionary<string, string?> { [$"Mindbody__{key}"] = "  " }));
            StringAssert.Contains(ex.ToString(), $"Mindbody:{key}");
        }
    }

    [TestMethod]
    public async Task BaseUrl_WhenSet_IsUsedVerbatim_InsteadOfThePublicAddress()
    {
        // nothing listens there: were the override ignored, the request would reach the public API and succeed
        using var app = ProgramTest.CreateWith(new Dictionary<string, string?> { ["Mindbody__BaseUrl"] = "http://127.0.0.1:9/never" });
        var response = await StudioEndpointsTests.As(app, "demouser-27f434@microsoft.com").GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
