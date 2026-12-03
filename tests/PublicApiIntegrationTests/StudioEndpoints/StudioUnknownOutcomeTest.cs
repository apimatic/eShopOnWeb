using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// A write whose connection drops after Mindbody received it: the sandbox really performs the write, the app only
/// loses the answer. The app must settle the outcome from Mindbody before answering, not report a failure.
/// </summary>
[TestClass]
public class StudioUnknownOutcomeTest
{
    private sealed class DropAnswerHandler : DelegatingHandler
    {
        private readonly string _pathEndsWith;
        private int _remaining = 1;
        public int Dropped;

        public DropAnswerHandler(string pathEndsWith) => _pathEndsWith = pathEndsWith;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if (request.Method == HttpMethod.Post
                && request.RequestUri!.AbsolutePath.EndsWith(_pathEndsWith, StringComparison.OrdinalIgnoreCase)
                && Interlocked.Decrement(ref _remaining) >= 0)
            {
                Interlocked.Increment(ref Dropped);
                response.Dispose();
                throw new HttpRequestException("connection reset after the request was sent");
            }
            return response;
        }
    }

    private static WebApplicationFactory<Program> FactoryDropping(DropAnswerHandler handler) =>
        ProgramTest.Create(builder => builder.ConfigureServices(services =>
            services.AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .AddHttpMessageHandler(() => handler)));

    private static HttpClient As(WebApplicationFactory<Program> factory, string user)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(user));
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static string NewUser() => $"shopper{Guid.NewGuid():N}@example.com";

    private static object FirstBooking(int classId) => new
    {
        classId,
        homeLocationId = 1,
        streetAddress = "123 Main St",
        city = "San Luis Obispo",
        state = "CA",
        postalCode = "93401",
        dateOfBirth = "1990-05-17",
        mobilePhone = "8055550123",
        howHeard = "Google",
    };

    private static async Task<int> BookableClass(WebApplicationFactory<Program> factory)
    {
        var to = DateTime.UtcNow.AddDays(14).ToString("yyyy-MM-dd");
        var body = await Json(await As(factory, NewUser()).GetAsync("api/studio/classes?to=" + to));
        return body.GetProperty("classes").EnumerateArray()
            .First(c => c.GetProperty("spotsLeft").GetInt32() > 3).GetProperty("id").GetInt32();
    }

    [TestMethod]
    public async Task ClassBookingWhoseAnswerIsLostIsSettledAsBooked()
    {
        var drop = new DropAnswerHandler("/class/addclienttoclass");
        using var factory = FactoryDropping(drop);
        var shopper = As(factory, NewUser());
        var classId = await BookableClass(factory);

        var response = await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBooking(classId));

        Assert.AreEqual(1, drop.Dropped, "the connection was dropped once, after Mindbody had the booking");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var booking = await Json(response);
        Assert.AreEqual("booked", booking.GetProperty("status").GetString());

        // the app's retry finds the same booking rather than booking twice
        var again = await shopper.PostAsJsonAsync("api/studio/class-bookings", new { classId });
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(booking.GetProperty("bookingId").GetString(), (await Json(again)).GetProperty("bookingId").GetString());

        await shopper.DeleteAsync($"api/studio/class-bookings/{booking.GetProperty("bookingId").GetString()}");
    }

    [TestMethod]
    public async Task ClientCreationWhoseAnswerIsLostIsSettledWithoutASecondClient()
    {
        var drop = new DropAnswerHandler("/client/addclient");
        using var factory = FactoryDropping(drop);
        var shopper = As(factory, NewUser());
        var classId = await BookableClass(factory);

        var response = await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBooking(classId));

        Assert.AreEqual(1, drop.Dropped);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var booking = await Json(response);
        Assert.AreEqual("booked", booking.GetProperty("status").GetString());
        await shopper.DeleteAsync($"api/studio/class-bookings/{booking.GetProperty("bookingId").GetString()}");
    }

    [TestMethod]
    public async Task CancellationWhoseAnswerIsLostIsSettledAsCancelled()
    {
        var drop = new DropAnswerHandler("/class/removeclientfromclass");
        using var factory = FactoryDropping(drop);
        var shopper = As(factory, NewUser());
        var classId = await BookableClass(factory);

        var booked = await shopper.PostAsJsonAsync("api/studio/class-bookings", FirstBooking(classId));
        Assert.AreEqual(HttpStatusCode.OK, booked.StatusCode, await booked.Content.ReadAsStringAsync());
        var bookingId = (await Json(booked)).GetProperty("bookingId").GetString();

        var cancel = await shopper.DeleteAsync($"api/studio/class-bookings/{bookingId}");

        Assert.AreEqual(1, drop.Dropped);
        Assert.AreEqual(HttpStatusCode.OK, cancel.StatusCode, await cancel.Content.ReadAsStringAsync());
        Assert.AreEqual("cancelled", (await Json(cancel)).GetProperty("status").GetString());
    }
}
