using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.ClassApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The gateway's failure handling, driven through the SDK's HttpClient seam (these paths cannot be provoked
/// on demand in the sandbox: a dropped connection after a write, a 5xx, a rejected token).
/// </summary>
[TestClass]
public class StudioGatewayTest
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _write;
        public List<string> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, HttpResponseMessage> onNonToken) => _write = onNonToken;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            if (request.RequestUri.AbsolutePath.EndsWith("/usertoken/issue"))
            {
                var token = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"t{Calls.Count}\",\"Expires\":\"{DateTime.UtcNow.AddHours(24):O}\"}}", System.Text.Encoding.UTF8, "application/json"),
                };
                return Task.FromResult(token);
            }
            return Task.FromResult(_write(request));
        }
    }

    private static (StudioGateway Gateway, Stub Stub) Make(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var stub = new Stub(responder);
        var client = new MindbodyPublicApiClient(new HttpClient(stub), new MindbodyPublicApiClientOptions { ApiKey = "test-key" });
        var settings = Options.Create(new MindbodySettings { ApiKey = "k", SiteId = "-99", Username = "u", Password = "p" });
        return (new StudioGateway(client, settings, new MemoryCache(new MemoryCacheOptions()), NullLogger<StudioGateway>.Instance), stub);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json)
        => new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static Task<MindbodyPublicApi.Models.GetClassesResponse> GetClasses(StudioGateway g, bool write = false)
    {
        Task<MindbodyPublicApi.Models.GetClassesResponse> Call(string token, CancellationToken c) => g.Client.ClassApi.GetClasses(
            new GetClassesOperationRequest { SiteId = g.SiteId, Authorization = token },
            requestOptions: write ? StudioGateway.NoRetry : null, cancellationToken: c);
        return write ? g.WriteAsync(Call, default) : g.ReadAsync(Call, default);
    }

    [TestMethod]
    public async Task TokenIsIssuedOnceAndSharedAcrossCalls()
    {
        var (gateway, stub) = Make(_ => Json(HttpStatusCode.OK, "{\"Classes\":[]}"));
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => GetClasses(gateway)));
        Assert.AreEqual(1, stub.Calls.Count(c => c.EndsWith("/usertoken/issue")));
    }

    [TestMethod]
    public async Task RejectedTokenIsReplacedAndTheCallSentOnce()
    {
        var first = true;
        var (gateway, stub) = Make(r =>
        {
            if (first) { first = false; return Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"denied\",\"Code\":\"DeniedAccess\"}}"); }
            return Json(HttpStatusCode.OK, "{\"Classes\":[]}");
        });
        await GetClasses(gateway);
        Assert.AreEqual(2, stub.Calls.Count(c => c.EndsWith("/usertoken/issue")), "a fresh token after the rejection");
    }

    [TestMethod]
    public async Task ProviderRefusalOfTheRequestStaysA4xxWithItsReason()
    {
        var (gateway, _) = Make(_ => Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"Class is full.\",\"Code\":\"ClassFull\"}}"));
        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => GetClasses(gateway));
        Assert.AreEqual(400, ex.StatusCode);
        Assert.AreEqual("Class is full.", ex.Message);
    }

    [TestMethod]
    public async Task OurCredentialsBeingRefusedIsNotTheCallersFault()
    {
        var (gateway, _) = Make(_ => Json(HttpStatusCode.Forbidden, "{\"Error\":{\"Message\":\"nope\",\"Code\":\"X\"}}"));
        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => GetClasses(gateway));
        Assert.AreEqual(502, ex.StatusCode);
    }

    [TestMethod]
    public async Task ADroppedConnectionAfterAWriteIsAnUnknownOutcomeSentOnce()
    {
        var (gateway, stub) = Make(_ => throw new HttpRequestException("connection reset"));
        await Assert.ThrowsExceptionAsync<StudioUnknownOutcomeException>(() => GetClasses(gateway, write: true));
        Assert.AreEqual(1, stub.Calls.Count(c => !c.EndsWith("/usertoken/issue")), "the SDK must not resend a write");
    }

    [TestMethod]
    public async Task AnUnreadableSuccessfulWriteReplyIsAnUnknownOutcome()
    {
        var (gateway, _) = Make(_ => Json(HttpStatusCode.OK, "{\"Classes\":\"not-a-list\"}"));
        await Assert.ThrowsExceptionAsync<StudioUnknownOutcomeException>(() => GetClasses(gateway, write: true));
    }

    [TestMethod]
    public async Task ADroppedConnectionOnAReadIsA5xx()
    {
        var (gateway, _) = Make(_ => throw new HttpRequestException("connection reset"));
        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => GetClasses(gateway));
        Assert.AreEqual(502, ex.StatusCode);
    }

    [TestMethod]
    public void StudioWallClockTimesGetTheOffsetOfThatDay()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        // the SDK reads offset-less text as UTC, so the DateTime part is the studio's wall clock
        var winter = StudioGateway.FromSiteWallClock(DateTimeOffset.Parse("2026-12-07T07:00:00Z"), zone);
        var summer = StudioGateway.FromSiteWallClock(DateTimeOffset.Parse("2026-07-07T07:00:00Z"), zone);
        Assert.AreEqual("2026-12-07T07:00:00-08:00", StudioGateway.Iso(winter));
        Assert.AreEqual("2026-07-07T07:00:00-07:00", StudioGateway.Iso(summer));
        // the week the clocks change
        Assert.AreEqual("2026-03-08T01:30:00-08:00", StudioGateway.Iso(StudioGateway.LocalToOffset(new DateTime(2026, 3, 8, 1, 30, 0), zone)));
        Assert.AreEqual("2026-03-08T03:30:00-07:00", StudioGateway.Iso(StudioGateway.LocalToOffset(new DateTime(2026, 3, 8, 3, 30, 0), zone)));
    }
}
