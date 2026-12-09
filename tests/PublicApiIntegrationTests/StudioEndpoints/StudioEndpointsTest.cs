using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Runs against the Mindbody sandbox: the credentials come from the Mindbody: settings (user-secrets or environment).
/// </summary>
[TestClass]
public class StudioEndpointsTest
{
    private static readonly Regex IsoWithOffset = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}([+-]\d{2}:\d{2}|Z)$");
    private static WebApplicationFactory<Program> _factory = new();

    private static HttpClient Client(string? token = null)
    {
        var client = _factory.CreateClient();
        if (token != null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [TestMethod]
    public async Task StudioEndpointsRequireASignedInCaller()
    {
        var response = await Client().GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task StaffEndpointsAreForAdministratorsOnly()
    {
        var shopper = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);

        var shopperBooking = await Client(ApiTokenHelper.GetNormalUserToken())
            .PostAsJsonAsync("/api/studio/admin/class-bookings", new { shopper = "x", classId = 1 });
        Assert.AreEqual(HttpStatusCode.Forbidden, shopperBooking.StatusCode);
    }

    [TestMethod]
    public async Task AdministratorSeesTrainersWithContactDetails()
    {
        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("/api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var trainers = doc.RootElement.GetProperty("trainers");
        Assert.IsTrue(trainers.GetArrayLength() > 0);
        Assert.IsTrue(trainers[0].TryGetProperty("mobilePhone", out _));
        Assert.IsTrue(trainers[0].TryGetProperty("email", out _));
    }

    [TestMethod]
    public async Task ClassesDefaultToTodayAndTheNext7DaysWithOffsets()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("/api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var classes = doc.RootElement.GetProperty("classes");
        Assert.IsTrue(classes.GetArrayLength() > 0);
        foreach (var c in classes.EnumerateArray())
        {
            var start = c.GetProperty("startTime").GetString()!;
            var end = c.GetProperty("endTime").GetString()!;
            Assert.IsTrue(IsoWithOffset.IsMatch(start), start);
            Assert.IsTrue(IsoWithOffset.IsMatch(end), end);
            Assert.IsTrue(DateTimeOffset.Parse(end) > DateTimeOffset.Parse(start));
            Assert.IsTrue(DateTimeOffset.Parse(start) > DateTimeOffset.UtcNow.AddMinutes(-1), "past classes are not listed");
        }
    }

    [TestMethod]
    public async Task SlotsAreListedPerDayWithOffsets()
    {
        var day = DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync($"/api/studio/slots?sessionTypeId=200&from={day}&to={day}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots");
        Assert.IsTrue(slots.GetArrayLength() > 0);
        foreach (var s in slots.EnumerateArray())
        {
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("startTime").GetString()!));
            Assert.IsTrue(IsoWithOffset.IsMatch(s.GetProperty("endTime").GetString()!));
        }
    }

    [TestMethod]
    public async Task RequestsTheAppCannotCarryOutAreAnswered4xx()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("/api/studio/slots?sessionTypeId=200&from=2026-12-12&to=2026-12-10")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.GetAsync("/api/studio/slots?sessionTypeId=4&from=2026-12-10&to=2026-12-10")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsync("/api/studio/class-bookings", new StringContent("{", System.Text.Encoding.UTF8, "application/json"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("/api/studio/class-bookings/1")).StatusCode);
        var firstBookingWithoutProfile = await shopper.PostAsJsonAsync("/api/studio/class-bookings", new { classId = 1 });
        Assert.IsTrue((int)firstBookingWithoutProfile.StatusCode is >= 400 and < 500);
    }

    [TestMethod]
    public async Task TwoIdenticalRequestsRunTheProviderWriteOnce()
    {
        var store = _factory.Services.GetRequiredService<StudioClaimStore>();
        var key = "test:" + Guid.NewGuid();
        var runs = 0;

        async Task<string> Work(CancellationToken ct)
        {
            Interlocked.Increment(ref runs);
            await Task.Delay(500, ct);
            return "booking-1";
        }

        var results = await Task.WhenAll(store.RunOnceAsync(key, Work, default), store.RunOnceAsync(key, Work, default), store.RunOnceAsync(key, Work, default));

        Assert.AreEqual(1, runs);
        CollectionAssert.AreEqual(new[] { "booking-1", "booking-1", "booking-1" }, results);
    }

    [TestMethod]
    public async Task ARefusedWriteReleasesItsClaim()
    {
        var store = _factory.Services.GetRequiredService<StudioClaimStore>();
        var key = "test:" + Guid.NewGuid();

        await Assert.ThrowsExceptionAsync<StudioException>(() =>
            store.RunOnceAsync(key, _ => throw StudioException.Conflict("full"), default));
        var again = await store.RunOnceAsync(key, _ => Task.FromResult("ok"), default);

        Assert.AreEqual("ok", again);
    }

    // ---- failure paths against a faked connection (the SDK's HttpClient seam) ---------------------------------

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> Paths { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static MindbodyGateway GatewayFor(StubHandler handler)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Mindbody:ApiKey"] = "key", ["Mindbody:SiteId"] = "1", ["Mindbody:Username"] = "u", ["Mindbody:Password"] = "p"
        }).Build();
        var settings = new MindbodySettings(config);
        var client = new MindbodyPublicApiClient(new HttpClient(handler), new MindbodyPublicApiClientOptions { ApiKey = "key" });
        return new MindbodyGateway(client, settings, new StudioTokenService(client, settings),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MindbodyGateway>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private const string TokenJson = "{\"TokenType\":\"Bearer\",\"AccessToken\":\"t\",\"Expires\":\"2099-01-01T00:00:00Z\"}";

    [TestMethod]
    public async Task AWriteThatLosesItsConnectionIsAnUnknownOutcomeAndIsSentOnce()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("usertoken/issue")
            ? Json(HttpStatusCode.OK, TokenJson)
            : throw new HttpRequestException("connection reset"));
        var gateway = GatewayFor(handler);

        await Assert.ThrowsExceptionAsync<StudioOutcomeUnknownException>(() => gateway.RunAsync("AddClientToClass", true,
            (t, o) => gateway.Client.ClassApi.AddClientToClass(new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
            {
                SiteId = "1", Authorization = t,
                Body = new MindbodyPublicApi.Models.AddClientToClassRequest { ClientId = "1", ClassId = 1 }
            }, o), default));

        Assert.AreEqual(1, handler.Paths.Count(p => p.EndsWith("class/addclienttoclass")), "a write is never resent by the SDK");
    }

    [TestMethod]
    public async Task AProviderRefusalIsAnswered4xxWithItsReason()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.EndsWith("usertoken/issue")
            ? Json(HttpStatusCode.OK, TokenJson)
            : Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"Class is full\",\"Code\":\"ClassFull\"}}"));
        var gateway = GatewayFor(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.RunAsync("GetClasses", false,
            (t, o) => gateway.Client.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest { SiteId = "1", Authorization = t }, o), default));

        Assert.AreEqual(400, ex.StatusCode);
        Assert.AreEqual("Class is full", ex.Message);
    }

    [TestMethod]
    public async Task ARefusedTokenIsReissuedOnce()
    {
        var issued = 0;
        var handler = new StubHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("usertoken/issue")) { issued++; return Json(HttpStatusCode.OK, TokenJson); }
            return issued < 2
                ? Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"expired\",\"Code\":\"InvalidToken\"}}")
                : Json(HttpStatusCode.OK, "{\"Classes\":[]}");
        });
        var gateway = GatewayFor(handler);

        var result = await gateway.RunAsync("GetClasses", false,
            (t, o) => gateway.Client.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest { SiteId = "1", Authorization = t }, o), default);

        Assert.AreEqual(2, issued);
        Assert.AreEqual(0, result.Classes!.Count);
    }
}
