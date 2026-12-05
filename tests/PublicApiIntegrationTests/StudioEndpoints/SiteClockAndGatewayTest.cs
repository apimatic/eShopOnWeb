using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

[TestClass]
public class SiteClockTest
{
    private static TimeZoneInfo Zone => TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    [TestMethod]
    public void UsesTheOffsetOfThatDate()
    {
        Assert.AreEqual(TimeSpan.FromHours(-8), SiteClock.FromSiteLocal(Zone, new DateTime(2026, 12, 8, 9, 0, 0))!.Value.Offset);
        Assert.AreEqual(TimeSpan.FromHours(-7), SiteClock.FromSiteLocal(Zone, new DateTime(2026, 7, 8, 9, 0, 0))!.Value.Offset);
    }

    [TestMethod]
    public void SkipsATimeThatDoesNotExist()
    {
        Assert.IsNull(SiteClock.FromSiteLocal(Zone, new DateTime(2026, 3, 8, 2, 30, 0)));
    }

    [TestMethod]
    public void TakesTheEarlierInstantOfAnAmbiguousTime()
    {
        Assert.AreEqual(TimeSpan.FromHours(-7), SiteClock.FromSiteLocal(Zone, new DateTime(2026, 11, 1, 1, 30, 0))!.Value.Offset);
    }

    [TestMethod]
    public void SendsADateAsMidnightInStudioTime()
    {
        var start = SiteClock.DateStart(Zone, new DateTime(2026, 12, 8));
        Assert.AreEqual(new DateTime(2026, 12, 8), TimeZoneInfo.ConvertTime(start, Zone).DateTime);
    }
}

[TestClass]
public class MindbodyGatewayTest
{
    private sealed class Monitor(MindbodySettings value) : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue => value;
        public MindbodySettings Get(string? name) => value;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var response = responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static bool IsIssue(HttpRequestMessage r) => r.RequestUri!.AbsolutePath.EndsWith("/issue");

    private static MindbodyGateway Gateway(Stub stub)
    {
        var monitor = new Monitor(new MindbodySettings { ApiKey = "k", SiteId = "1", Username = "u", Password = "p" });
        var client = new MindbodyPublicApiClient(new HttpClient(stub), new MindbodyPublicApiClientOptions
        {
            ApiKeyProvider = _ => ValueTask.FromResult<string?>(monitor.CurrentValue.ApiKey),
            Timeout = TimeSpan.FromSeconds(5),
        });
        return new MindbodyGateway(client, monitor, NullLogger<MindbodyGateway>.Instance);
    }

    private static string Token(string value, DateTimeOffset expires) =>
        "{\"TokenType\":\"Bearer\",\"AccessToken\":\"" + value + "\",\"Expires\":\"" + expires.ToString("O") + "\",\"User\":{\"Id\":1}}";

    private static Task<MindbodyPublicApi.Models.AddClientToClassResponse> AddToClass(MindbodyGateway gateway, string token, CancellationToken ct) =>
        gateway.Client.ClassApi.AddClientToClass(new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
        {
            Authorization = token,
            Body = new MindbodyPublicApi.Models.AddClientToClassRequest { ClientId = "c", ClassId = 1 },
        }, MindbodyGateway.NoRetry, ct);

    [TestMethod]
    public async Task ReusesTheStaffTokenUntilItNearsExpiry()
    {
        int issued = 0;
        var stub = new Stub(r => IsIssue(r)
            ? Json(HttpStatusCode.OK, Token("t" + ++issued, DateTimeOffset.UtcNow.AddHours(24)))
            : Json(HttpStatusCode.OK, "{}"));
        var gateway = Gateway(stub);

        for (int i = 0; i < 3; i++)
        {
            await gateway.RunAsync((t, ct) => Task.FromResult(t), false, CancellationToken.None);
        }

        Assert.AreEqual(1, issued);
    }

    [TestMethod]
    public async Task IssuesANewTokenWhenTheCachedOneIsAboutToExpire()
    {
        int issued = 0;
        var stub = new Stub(_ => Json(HttpStatusCode.OK, Token("t" + ++issued, DateTimeOffset.UtcNow.AddMinutes(30))));
        var gateway = Gateway(stub);

        await gateway.RunAsync((t, ct) => Task.FromResult(t), false, CancellationToken.None);
        var second = await gateway.RunAsync((t, ct) => Task.FromResult(t), false, CancellationToken.None);

        Assert.AreEqual(2, issued);
        Assert.AreEqual("t2", second);
    }

    [TestMethod]
    public async Task RenewsTheTokenAndReplaysOnceWhenMindbodyRejectsIt()
    {
        int issued = 0;
        var stub = new Stub(r =>
        {
            if (IsIssue(r))
            {
                return Json(HttpStatusCode.OK, Token("t" + ++issued, DateTimeOffset.UtcNow.AddHours(24)));
            }

            return r.Headers.TryGetValues("authorization", out var v) && v.Contains("t1")
                ? Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"expired\",\"Code\":\"DeniedAccess\"}}")
                : Json(HttpStatusCode.OK, "{\"Locations\":[]}");
        });
        var gateway = Gateway(stub);

        var result = await gateway.RunAsync((token, ct) => gateway.Client.SiteApi.GetLocations(
            new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest { Authorization = token }, cancellationToken: ct),
            false, CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.AreEqual(2, issued);
    }

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsAnUnknownOutcomeAndIsNeverResent()
    {
        int writes = 0;
        var stub = new Stub(r =>
        {
            if (IsIssue(r))
            {
                return Json(HttpStatusCode.OK, Token("t1", DateTimeOffset.UtcNow.AddHours(24)));
            }

            writes++;
            throw new HttpRequestException("connection reset");
        });
        var gateway = Gateway(stub);

        await Assert.ThrowsExceptionAsync<MindbodyUnknownOutcomeException>(() =>
            gateway.RunAsync((token, ct) => AddToClass(gateway, token, ct), true, CancellationToken.None));

        Assert.AreEqual(1, writes);
    }

    [TestMethod]
    public async Task AProviderRefusalBecomesAReasonedConflict()
    {
        var stub = new Stub(r => IsIssue(r)
            ? Json(HttpStatusCode.OK, Token("t1", DateTimeOffset.UtcNow.AddHours(24)))
            : Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"The class is full.\",\"Code\":\"ClassFull\"}}"));
        var gateway = Gateway(stub);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() =>
            gateway.RunAsync((token, ct) => AddToClass(gateway, token, ct), true, CancellationToken.None));

        Assert.AreEqual(409, ex.StatusCode);
        StringAssert.Contains(ex.Message, "The class is full.");
    }

    [TestMethod]
    public async Task ReadsTheApiKeyFromTheSettingsOnEveryRequest()
    {
        var stub = new Stub(_ => Json(HttpStatusCode.OK, "{}"));
        var settings = new MindbodySettings { ApiKey = "first", SiteId = "1", Username = "u", Password = "p" };
        var monitor = new Monitor(settings);
        var client = new MindbodyPublicApiClient(new HttpClient(stub), new MindbodyPublicApiClientOptions
        {
            ApiKeyProvider = _ => ValueTask.FromResult<string?>(monitor.CurrentValue.ApiKey),
        });

        await client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest { Authorization = "t" });
        settings.ApiKey = "rotated";
        await client.SiteApi.GetLocations(new MindbodyPublicApi.Requests.SiteApi.GetLocationsOperationRequest { Authorization = "t" });

        Assert.IsTrue(stub.Requests[0].Headers.GetValues("API-Key").Contains("first"));
        Assert.IsTrue(stub.Requests[1].Headers.GetValues("API-Key").Contains("rotated"));
    }
}
