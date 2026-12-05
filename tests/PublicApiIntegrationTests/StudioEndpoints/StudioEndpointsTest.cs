using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.ClassApi;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioEndpointsTest
{
    private static HttpClient ClientFor(string token)
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    // ---- who may call what (no studio call is made before the JWT is checked)

    [TestMethod]
    public async Task BookingNeedsASignedInShopper()
    {
        var response = await ProgramTest.NewClient.PostAsync("api/studio/class-bookings",
            new StringContent("{\"classId\":1}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task CancelNeedsASignedInShopper()
    {
        var response = await ProgramTest.NewClient.DeleteAsync("api/studio/appointment-bookings/1");
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task TrainersAreForAdministratorsOnly()
    {
        var anonymous = await ProgramTest.NewClient.GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        var shopper = await ClientFor(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/studio/admin/trainers");
        Assert.AreEqual(HttpStatusCode.Forbidden, shopper.StatusCode);
    }

    [TestMethod]
    public async Task AdminBookingIsForAdministratorsOnly()
    {
        var response = await ClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/studio/admin/class-bookings",
            new StringContent("{\"shopper\":\"x\",\"classId\":1}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // ---- settings

    [TestMethod]
    public void SettingsMustAllBePresent()
    {
        var validator = new MindbodySettingsValidator();
        Assert.IsTrue(validator.Validate(null, new MindbodySettings()).Failed);
        Assert.IsTrue(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = " " }).Failed);
        Assert.IsTrue(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "x", Username = "u", Password = "p" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "not a url" }).Failed);
        Assert.IsTrue(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" }).Succeeded);
        Assert.IsTrue(validator.Validate(null, new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p", BaseUrl = "https://example.test" }).Succeeded);
    }

    // ---- time

    [TestMethod]
    public void StudioWallClockTimesCarryTheStudiosOffset()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        // the SDK reads an offset-less value; its wall clock is what the studio meant
        var winter = StudioClock.FromWall(DateTime.Parse("2026-12-08T05:00:00"), zone);
        var summer = StudioClock.FromWall(DateTime.Parse("2026-07-08T05:00:00"), zone);
        Assert.AreEqual("2026-12-08T05:00:00-08:00", StudioClock.Iso(winter));
        Assert.AreEqual("2026-07-08T05:00:00-07:00", StudioClock.Iso(summer));
        Assert.AreEqual(new DateTime(2026, 12, 8, 13, 0, 0), winter.UtcDateTime);
    }

    // ---- provider failures reach the caller as distinct, caller-safe answers

    private static async Task<StudioException> Failure(HttpStatusCode status, string body)
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        var client = new MindbodyPublicApiClient(new HttpClient(handler), new MindbodyPublicApiClientOptions
        {
            ApiKey = "test",
            Retry = MindbodyPublicApi.Core.Configuration.RetryOptions.Disabled()
        });
        try
        {
            await client.ClassApi.GetClasses(new GetClassesOperationRequest { Authorization = "t" });
        }
        catch (Exception ex)
        {
            return StudioErrors.Map(ex);
        }
        Assert.Fail("expected a failure");
        throw new InvalidOperationException();
    }

    [TestMethod]
    public async Task OurCredentialsFailingIsNotTheCallersFault()
    {
        var mapped = await Failure(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"bad token\",\"Code\":\"DeniedAccess\"}}");
        Assert.AreEqual(502, mapped.StatusCode);
        Assert.IsFalse(mapped.Message.Contains("DeniedAccess"));
    }

    [TestMethod]
    public async Task ARefusalTheCallerCanFixKeepsItsReason()
    {
        var mapped = await Failure(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"Class is full\",\"Code\":\"ClassFull\"}}");
        Assert.AreEqual(422, mapped.StatusCode);
        StringAssert.Contains(mapped.Message, "Class is full");
        Assert.AreEqual(404, (await Failure(HttpStatusCode.NotFound, "{\"Error\":{\"Message\":\"gone\",\"Code\":\"NotFound\"}}")).StatusCode);
    }

    [TestMethod]
    public async Task AnUnreadableBodyIsNotTheCallersFault()
    {
        var mapped = await Failure(HttpStatusCode.OK, "{\"Classes\":\"not a list\"}");
        Assert.AreEqual(502, mapped.StatusCode);
    }

    [TestMethod]
    public async Task ProviderTroubleIsA5xx()
    {
        Assert.AreEqual(503, (await Failure(HttpStatusCode.TooManyRequests, "{}")).StatusCode);
        Assert.AreEqual(502, (await Failure(HttpStatusCode.InternalServerError, "oops")).StatusCode);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
