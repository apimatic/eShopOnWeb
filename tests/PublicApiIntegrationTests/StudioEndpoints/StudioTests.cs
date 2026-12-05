using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class StudioTests
{
    private static readonly TimeZoneInfo LosAngeles = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    // ------------------------------------------------------------ time handling

    [TestMethod]
    public void OffsetFollowsDaylightSavingTime()
    {
        Assert.AreEqual(TimeSpan.FromHours(-8), SiteClock.Offset(LosAngeles, new DateTime(2026, 12, 7, 7, 0, 0)).Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), SiteClock.Offset(LosAngeles, new DateTime(2026, 7, 7, 7, 0, 0)).Offset);
    }

    [TestMethod]
    public void WallClockFromTheStudioKeepsItsClockTimeWhateverOffsetTheSdkInvented()
    {
        var sdk = new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.FromHours(3));
        var local = SiteClock.FromWall(LosAngeles, sdk);
        Assert.AreEqual("2026-12-07T07:00:00-08:00", local.ToString("yyyy-MM-ddTHH:mm:sszzz"));
    }

    [TestMethod]
    public void DatesAreParsedAsWrittenAndBadOnesAreRefused()
    {
        Assert.AreEqual(new DateTime(2026, 12, 7), StudioCatalogService.ParseDate("2026-12-07", "from"));
        Assert.AreEqual(new DateTime(2026, 12, 7), StudioCatalogService.ParseDate("2026-12-07T23:30:00-08:00", "from"));
        Assert.IsNull(StudioCatalogService.ParseDate(null, "from"));
        var ex = Assert.ThrowsException<StudioException>(() => StudioCatalogService.ParseDate("tomorrow", "from"));
        Assert.AreEqual(HttpStatusCode.BadRequest, ex.Status);
    }

    // ------------------------------------------------------------ settings

    [TestMethod]
    public void SettingsNameEveryMissingKeyButNeverAValue()
    {
        var problem = new MindbodySettings { ApiKey = "secret-value", SiteId = " ", Username = "u", Password = "" }.Validate();
        Assert.IsNotNull(problem);
        StringAssert.Contains(problem, "Mindbody:SiteId");
        StringAssert.Contains(problem, "Mindbody:Password");
        Assert.IsFalse(problem!.Contains("Mindbody:ApiKey"));
        Assert.IsFalse(problem.Contains("secret-value"));
        Assert.IsNull(new MindbodySettings { ApiKey = "k", SiteId = "-99", Username = "u", Password = "p" }.Validate());
        Assert.IsNotNull(new MindbodySettings { ApiKey = "k", SiteId = "-99", Username = "u", Password = "p", BaseUrl = "not a url" }.Validate());
    }

    // ------------------------------------------------------------ the SDK seam, against a stub transport

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static StudioGateway GatewayOver(StubHandler handler, string? baseUrl = null)
    {
        var options = new MindbodyPublicApiClientOptions { ApiKey = "test-key" };
        if (baseUrl is not null) options.Server.Default.Production.BaseUrl = baseUrl;
        var client = new MindbodyPublicApiClient(new HttpClient(handler), options);
        var settings = Options.Create(new MindbodySettings { ApiKey = "test-key", SiteId = "-99", Username = "u", Password = "p" });
        return new StudioGateway(client, settings, new ServiceCollection().BuildServiceProvider(), NullLogger<StudioGateway>.Instance);
    }

    [TestMethod]
    public async Task ApiKeyOnlyReadsSendNoAuthorizationHeaderAndTheConfiguredSite()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, """{"PaginationResponse":{"TotalResults":0},"Classes":[]}"""));
        var gateway = GatewayOver(handler, "https://mindbody.example.test");

        var page = await gateway.ClassesAsync(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1), null, null, false, false, 3, CancellationToken.None);

        Assert.AreEqual(0, page.Items.Count);
        var request = handler.Requests[0];
        Assert.AreEqual("mindbody.example.test", request.RequestUri!.Host);   // BaseUrl used verbatim
        Assert.IsFalse(request.Headers.Contains("authorization"));
        Assert.AreEqual("-99", string.Join(",", request.Headers.GetValues("siteId")));
        Assert.AreEqual("test-key", string.Join(",", request.Headers.GetValues("API-Key")));
    }

    [TestMethod]
    public async Task AListThatNeedsMorePagesIsReadToTheEndAndOneThatHitsTheCapSaysSo()
    {
        var calls = 0;
        var handler = new StubHandler(r =>
        {
            calls++;
            var offset = int.Parse(System.Web.HttpUtility.ParseQueryString(r.RequestUri!.Query)["request.offset"] ?? "0");
            var items = new StringBuilder();
            for (var i = 0; i < (offset == 0 ? 100 : 20); i++) items.Append(i == 0 ? "" : ",").Append("{\"Id\":").Append(offset + i).Append('}');
            return Json(HttpStatusCode.OK, $$"""{"PaginationResponse":{"TotalResults":120},"Locations":[{{items}}]}""");
        });
        var gateway = GatewayOver(handler);

        var all = await gateway.LocationsAsync(CancellationToken.None);
        Assert.AreEqual(120, all.Items.Count);
        Assert.IsFalse(all.Truncated);
        Assert.AreEqual(2, calls);

        var endless = new StubHandler(_ =>
        {
            var items = string.Join(",", System.Linq.Enumerable.Range(1, 100).Select(i => "{\"Id\":" + i + "}"));
            return Json(HttpStatusCode.OK, "{\"PaginationResponse\":{\"TotalResults\":1000},\"Classes\":[" + items + "]}");
        });
        var capped = await GatewayOver(endless).ClassesAsync(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, null, false, false, 2, CancellationToken.None);
        Assert.AreEqual(200, capped.Items.Count);
        Assert.IsTrue(capped.Truncated);   // the caller is told the answer was cut short
        Assert.AreEqual(1000, capped.Total);
    }

    [TestMethod]
    public async Task AStudioRefusalBecomesA4xxWithTheStudiosReason()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.BadRequest, """{"Error":{"Message":"The class is full.","Code":"ClassFull"}}"""));
        var gateway = GatewayOver(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.LocationsAsync(CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.Conflict, ex.Status);
        Assert.AreEqual("The class is full.", ex.Message);
    }

    [TestMethod]
    public async Task ADeadStudioConnectionIsReportedAsAnUnknownOutcome()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("connection reset"));
        var gateway = GatewayOver(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.LocationsAsync(CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ex.Status);
        Assert.IsTrue(ex.OutcomeUnknown);
    }

    // ------------------------------------------------------------ the endpoints' guards

    [TestMethod]
    public async Task StudioRoutesNeedASignedInShopper()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/classes")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/studio/slots?sessionTypeId=1&from=2026-12-01&to=2026-12-02")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.DeleteAsync("api/studio/class-bookings/1")).StatusCode);
    }

    [TestMethod]
    public async Task StaffRoutesRefuseAShopper()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await client.GetAsync("api/studio/admin/trainers")).StatusCode);
        var post = await client.PostAsync("api/studio/admin/class-bookings", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Forbidden, post.StatusCode);
    }

    [TestMethod]
    public async Task ABadDateRangeIsRefusedWithAReason()
    {
        var client = ProgramTest.NewClient;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        var response = await client.GetAsync("api/studio/slots?sessionTypeId=1&from=2026-12-09&to=2026-12-01");
        // Either the date check (400) comes first, or the studio is asked first; never a server error.
        Assert.IsTrue((int)response.StatusCode is >= 400 and < 500, response.StatusCode.ToString());
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "message");
    }
}
