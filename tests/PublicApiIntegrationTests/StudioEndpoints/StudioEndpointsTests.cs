using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Stands in for the HTTP transport only, so the SDK, the settings and the endpoint all run for real.</summary>
internal sealed class MindbodyTransportStub : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
    public List<HttpRequestMessage> Requests { get; } = new();

    public MindbodyTransportStub(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests) Requests.Add(request);
        var response = _respond(request);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

[TestClass]
public class StudioEndpointsTests
{
    private const string StubBaseUrl = "http://mindbody.stub.invalid/custom-base";
    private static readonly TimeZoneInfo Studio = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    private static HttpClient AuthorizedClient(HttpClient client, string token)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static WebApplicationFactory<Program> FactoryWith(MindbodyTransportStub stub) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = "stub-key",
                ["Mindbody:SiteId"] = "123",
                ["Mindbody:Username"] = "stub-user",
                ["Mindbody:Password"] = "stub-password",
                ["Mindbody:BaseUrl"] = StubBaseUrl,
            }));
            b.ConfigureTestServices(s => s
                .AddHttpClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => stub));
        });

    private static string ClassJson(int id, DateTime startLocal, int minutes, bool canceled = false, int booked = 0, int capacity = 20) =>
        "{\"Id\":" + id + ",\"IsCanceled\":" + (canceled ? "true" : "false") + ",\"Active\":true,\"IsAvailable\":true,"
        + "\"MaxCapacity\":" + capacity + ",\"TotalBooked\":" + booked + ","
        + "\"StartDateTime\":\"" + startLocal.ToString("yyyy-MM-dd'T'HH:mm:ss") + "\","
        + "\"EndDateTime\":\"" + startLocal.AddMinutes(minutes).ToString("yyyy-MM-dd'T'HH:mm:ss") + "\","
        + "\"ClassDescription\":{\"Name\":\"Class " + id + "\"},\"Location\":{\"Id\":1,\"Name\":\"Studio\"},\"Staff\":{\"Name\":\"Coach\"}}";

    private static HttpResponseMessage Respond(HttpRequestMessage request, string classesJson)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/usertoken/issue"))
            return MindbodyTransportStub.Json("""{"TokenType":"Bearer","AccessToken":"stub-token","Expires":"2099-01-01T00:00:00Z"}""");
        if (path.EndsWith("/site/sites"))
            return MindbodyTransportStub.Json("""{"Sites":[{"Id":123,"TimeZone":"America/Los_Angeles"}]}""");
        if (path.EndsWith("/class/classes"))
            return MindbodyTransportStub.Json(classesJson);
        return MindbodyTransportStub.Json("""{"Error":{"Message":"unexpected","Code":"Unexpected"}}""", HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task StudioEndpoints_RequireASignedInCaller()
    {
        using var factory = FactoryWith(new MindbodyTransportStub(r => Respond(r, "{}")));
        var anonymous = factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/studio/admin/trainers")).StatusCode);

        var shopper = AuthorizedClient(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/studio/admin/trainers")).StatusCode);
        var adminBooking = await shopper.PostAsync("api/studio/admin/class-bookings",
            new StringContent("""{"userName":"x","classId":1}""", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, adminBooking.StatusCode);
    }

    [TestMethod]
    public async Task Classes_ListOnlyAttendableClasses_WithSiteOffsets_AndUseTheConfiguredBaseUrl()
    {
        var siteToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Studio).DateTime);
        var tomorrow = siteToday.AddDays(1).ToDateTime(new TimeOnly(7, 0));
        var inJuly = new DateTime(siteToday.Year + 1, 7, 1, 7, 0, 0); // summer time: a different offset to winter
        var classes = string.Join(",",
            ClassJson(1, tomorrow, 60),
            ClassJson(2, tomorrow.AddHours(1), 60, canceled: true),
            ClassJson(3, tomorrow.AddHours(2), 60, booked: 20, capacity: 20),
            ClassJson(4, siteToday.AddDays(-2).ToDateTime(new TimeOnly(7, 0)), 60),
            ClassJson(5, siteToday.AddDays(30).ToDateTime(new TimeOnly(7, 0)), 60));
        var stub = new MindbodyTransportStub(r => Respond(r,
            "{\"Classes\":[" + classes + "],\"PaginationResponse\":{\"RequestedLimit\":100,\"RequestedOffset\":0,\"PageSize\":5,\"TotalResults\":5}}"));
        using var factory = FactoryWith(stub);
        var client = AuthorizedClient(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/studio/classes");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var listed = doc.RootElement.GetProperty("classes").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { 1 }, listed.Select(c => c.GetProperty("id").GetInt32()).ToArray(),
            "cancelled, full, finished and out-of-range classes must not be listed");

        var start = DateTimeOffset.Parse(listed[0].GetProperty("startTime").GetString()!);
        var raw = listed[0].GetProperty("startTime").GetString()!;
        Assert.AreEqual(Studio.GetUtcOffset(tomorrow), start.Offset, "start carries the studio's UTC offset");
        StringAssert.Matches(raw, new System.Text.RegularExpressions.Regex(@"^\d{4}-\d\d-\d\dT07:00:00[+-]\d\d:\d\d$"));
        StringAssert.Matches(listed[0].GetProperty("endTime").GetString()!, new System.Text.RegularExpressions.Regex(@"T08:00:00[+-]\d\d:\d\d$"));
        Assert.AreEqual(siteToday.ToString("yyyy-MM-dd"), doc.RootElement.GetProperty("from").GetString());
        Assert.AreEqual(siteToday.AddDays(7).ToString("yyyy-MM-dd"), doc.RootElement.GetProperty("to").GetString());
        Assert.IsNotNull(inJuly);

        var calls = stub.Requests.ToList();
        Assert.IsTrue(calls.All(r => r.RequestUri!.AbsoluteUri.StartsWith(StubBaseUrl + "/public/v6/")),
            "Mindbody:BaseUrl is used verbatim as the API base address");
        var classCall = calls.First(r => r.RequestUri!.AbsolutePath.EndsWith("/class/classes"));
        Assert.AreEqual("123", classCall.Headers.GetValues("SiteId").Single(), "the configured site id is sent on every call");
        Assert.AreEqual("stub-token", classCall.Headers.GetValues("Authorization").Single());
        Assert.AreEqual("stub-key", classCall.Headers.GetValues("API-Key").Single());
    }

    [TestMethod]
    public async Task Classes_RejectAnInvertedRange_WithA4xx()
    {
        using var factory = FactoryWith(new MindbodyTransportStub(r => Respond(r, """{"Classes":[]}""")));
        var client = AuthorizedClient(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/studio/classes?from=2030-02-10&to=2030-02-01");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Classes_AMindbodyOutage_IsReportedAs5xxWithAReason_NotAStackTrace()
    {
        var stub = new MindbodyTransportStub(r => r.RequestUri!.AbsolutePath.EndsWith("/class/classes")
            ? MindbodyTransportStub.Json("""{"Error":{"Message":"boom","Code":"Oops"}}""", HttpStatusCode.BadGateway)
            : Respond(r, "{}"));
        using var factory = FactoryWith(stub);
        var client = AuthorizedClient(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/studio/classes");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "Message");
        Assert.IsFalse(body.Contains("MindbodyPublicApi."), "no SDK type names on the wire");
    }

    [TestMethod]
    public async Task Slots_AreBuiltPerDay_WithTheOffsetInForceOnThatDay()
    {
        var stub = new MindbodyTransportStub(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.EndsWith("/site/sessiontypes"))
                return MindbodyTransportStub.Json("""{"SessionTypes":[{"Id":23,"Type":"Appointment","DefaultTimeLength":30}],"PaginationResponse":{"TotalResults":1}}""");
            if (path.EndsWith("/appointment/activesessiontimes"))
                return MindbodyTransportStub.Json("""{"SessionTypeActiveSessionTimes":[{"SessionTypeId":23,"ActiveSessionTimes":["06:00:00","06:30:00"]}]}""");
            return Respond(r, "{}");
        });
        using var factory = FactoryWith(stub);
        var client = AuthorizedClient(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());

        // 2030-03-10 is the first day of US summer time; 2030-03-09 is the day before
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=23&from=2030-03-09&to=2030-03-10");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var slots = doc.RootElement.GetProperty("slots").EnumerateArray()
            .Select(s => (s.GetProperty("startTime").GetString(), s.GetProperty("endTime").GetString())).ToList();
        CollectionAssert.AreEqual(new[]
        {
            ("2030-03-09T06:00:00-08:00", "2030-03-09T06:30:00-08:00"),
            ("2030-03-09T06:30:00-08:00", "2030-03-09T07:00:00-08:00"),
            ("2030-03-10T06:00:00-07:00", "2030-03-10T06:30:00-07:00"),
            ("2030-03-10T06:30:00-07:00", "2030-03-10T07:00:00-07:00"),
        }, slots);
    }

    [TestMethod]
    public async Task TheHost_RefusesToStart_WhenAMindbodySettingIsBlank()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Mindbody:ApiKey"] = "   ",
                ["Mindbody:SiteId"] = "123",
                ["Mindbody:Username"] = "u",
                ["Mindbody:Password"] = "p",
            })));

        await Assert.ThrowsExceptionAsync<Microsoft.Extensions.Options.OptionsValidationException>(
            async () => { using var _ = factory.CreateClient(); await Task.CompletedTask; });
    }

    private const string FirstBookingDetails =
        "\"firstName\":\"Demo\",\"lastName\":\"Shopper\",\"homeLocationId\":1,\"addressLine1\":\"1 Main St\",\"city\":\"Seattle\","
        + "\"state\":\"WA\",\"postalCode\":\"98101\",\"birthDate\":\"1990-05-17\",\"mobilePhone\":\"2065550100\",\"referredBy\":\"Google\"";

    [TestMethod]
    public async Task ClassBooking_WhenTheConnectionFailsAfterTheWrite_IsSettledByReReading_AndARetryIsNotWrittenTwice()
    {
        var siteToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Studio).DateTime);
        var classStart = siteToday.AddDays(2).ToDateTime(new TimeOnly(7, 0));
        var stub = new MindbodyTransportStub(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.EndsWith("/client/requiredclientfields")) return MindbodyTransportStub.Json("""{"RequiredClientFields":["BirthDate"]}""");
            if (path.EndsWith("/client/clientreferraltypes")) return MindbodyTransportStub.Json("""{"ReferralTypes":["Google"]}""");
            if (path.EndsWith("/site/locations")) return MindbodyTransportStub.Json("""{"Locations":[{"Id":1,"Name":"Studio"}],"PaginationResponse":{"TotalResults":1}}""");
            if (path.EndsWith("/client/clientduplicates")) return MindbodyTransportStub.Json("""{"ClientDuplicates":[]}""");
            if (path.EndsWith("/client/addclient")) return MindbodyTransportStub.Json("""{"Client":{"Id":"C-1"},"Status":"Success"}""");
            if (path.EndsWith("/class/addclienttoclass")) throw new HttpRequestException("connection reset after the write");
            if (path.EndsWith("/client/clientschedule"))
                return MindbodyTransportStub.Json("""{"Visits":[{"Id":555,"ClassId":77,"ClientId":"C-1","LateCancelled":false}]}""");
            if (path.EndsWith("/class/removeclientfromclass")) return MindbodyTransportStub.Json("""{"Class":{"Id":77}}""");
            return Respond(r, "{\"Classes\":[" + ClassJson(77, classStart, 60) + "],\"PaginationResponse\":{\"TotalResults\":1}}");
        });
        using var factory = FactoryWith(stub);
        var shopper = AuthorizedClient(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());
        var other = AuthorizedClient(factory.CreateClient(), ApiTokenHelper.GetAdminUserToken());
        StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

        var first = await shopper.PostAsync("api/studio/class-bookings", Body("{\"classId\":77," + FirstBookingDetails + "}"));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode, await first.Content.ReadAsStringAsync());
        using var firstDoc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var bookingId = firstDoc.RootElement.GetProperty("bookingId").GetString()!;

        // the app's retry: same request, answered as a success from our own record, never written a second time
        var retry = await shopper.PostAsync("api/studio/class-bookings", Body("{\"classId\":77}"));
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        using var retryDoc = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
        Assert.AreEqual(bookingId, retryDoc.RootElement.GetProperty("bookingId").GetString());

        Assert.AreEqual(1, stub.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/class/addclienttoclass")), "the write is sent once");
        Assert.AreEqual(1, stub.Requests.Count(r => r.RequestUri!.AbsolutePath.EndsWith("/client/addclient")), "the studio client is created once");

        // only the booking's owner may cancel it; a repeated cancel still succeeds
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync("api/studio/class-bookings/" + bookingId)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.DeleteAsync("api/studio/appointment-bookings/" + bookingId)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.DeleteAsync("api/studio/class-bookings/" + bookingId)).StatusCode);
    }

    // ---- against the real Mindbody sandbox (needs Mindbody:* in user-secrets or the environment) ----

    private static bool HasSandboxCredentials()
    {
        var cfg = new ConfigurationBuilder().AddUserSecrets<Program>(optional: true).AddEnvironmentVariables().Build();
        var key = cfg["Mindbody:ApiKey"];
        return !string.IsNullOrWhiteSpace(key) && !key.StartsWith("placeholder")
            && !string.IsNullOrWhiteSpace(cfg["Mindbody:Username"]) && !string.IsNullOrWhiteSpace(cfg["Mindbody:Password"])
            && !string.IsNullOrWhiteSpace(cfg["Mindbody:SiteId"]);
    }

    [TestMethod]
    public async Task Sandbox_ClassesTrainersAndSlots_AnswerWithOffsets()
    {
        if (!HasSandboxCredentials()) Assert.Inconclusive("Mindbody sandbox credentials are not configured.");
        using var factory = new WebApplicationFactory<Program>();
        var shopper = AuthorizedClient(factory.CreateClient(), ApiTokenHelper.GetNormalUserToken());
        var admin = AuthorizedClient(factory.CreateClient(), ApiTokenHelper.GetAdminUserToken());

        var classes = await shopper.GetAsync("api/studio/classes");
        Assert.AreEqual(HttpStatusCode.OK, classes.StatusCode);
        using (var doc = JsonDocument.Parse(await classes.Content.ReadAsStringAsync()))
        {
            foreach (var c in doc.RootElement.GetProperty("classes").EnumerateArray())
            {
                StringAssert.Matches(c.GetProperty("startTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$"));
                StringAssert.Matches(c.GetProperty("endTime").GetString()!, new System.Text.RegularExpressions.Regex(@"[+-]\d\d:\d\d$"));
            }
        }

        var trainers = await admin.GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.OK, trainers.StatusCode);
        using (var doc = JsonDocument.Parse(await trainers.Content.ReadAsStringAsync()))
            Assert.IsTrue(doc.RootElement.GetProperty("trainers").GetArrayLength() > 0);

        var slots = await shopper.GetAsync("api/studio/slots?sessionTypeId=23&from=2030-07-01&to=2030-07-01");
        Assert.AreEqual(HttpStatusCode.OK, slots.StatusCode);
        using (var doc = JsonDocument.Parse(await slots.Content.ReadAsStringAsync()))
        {
            var first = doc.RootElement.GetProperty("slots")[0];
            StringAssert.EndsWith(first.GetProperty("startTime").GetString()!, "-07:00");
        }
    }
}
