using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.SiteApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Failure paths of the gateway with a stubbed HTTP transport (no network).</summary>
[TestClass]
public class MindbodyGatewayTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
        new(code) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static MindbodyGateway Gateway(StubHandler handler)
    {
        var client = new MindbodyPublicApiClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MindbodyPublicApiClientOptions { ApiKey = "test-key", Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 0 } });
        var settings = new MindbodySettings { ApiKey = "test-key", SiteId = "1", Username = "u", Password = "p" };
        return new MindbodyGateway(client, new StaticMonitor(settings), NullLogger<MindbodyGateway>.Instance);
    }

    private sealed class StaticMonitor(MindbodySettings value) : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue => value;
        public MindbodySettings Get(string? name) => value;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private const string TokenBody = "{\"TokenType\":\"Bearer\",\"AccessToken\":\"tok\",\"Expires\":\"2099-01-01T00:00:00Z\"}";

    [TestMethod]
    public async Task AWriteWhoseConnectionFailsIsAnUnknownOutcome()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.Contains("usertoken")
            ? Json(HttpStatusCode.OK, TokenBody)
            : throw new HttpRequestException("connection reset"));
        var gateway = Gateway(handler);

        await Assert.ThrowsExceptionAsync<StudioOutcomeUnknownException>(() => gateway.CallAsync(
            (token, ct) => gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest { Authorization = token, SiteId = "1" }, cancellationToken: ct),
            CancellationToken.None, write: true));
    }

    [TestMethod]
    public async Task AReadWhoseConnectionFailsIsABadGateway()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.Contains("usertoken")
            ? Json(HttpStatusCode.OK, TokenBody)
            : throw new HttpRequestException("connection reset"));
        var gateway = Gateway(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.CallAsync(
            (token, ct) => gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest { Authorization = token, SiteId = "1" }, cancellationToken: ct),
            CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.BadGateway, ex.Status);
        Assert.IsNotInstanceOfType(ex, typeof(StudioOutcomeUnknownException));
    }

    [TestMethod]
    public async Task AnExpiredStaffTokenIsReissuedOnceAndTheCallRepeated()
    {
        var issued = 0;
        var handler = new StubHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.Contains("usertoken")) { issued++; return Json(HttpStatusCode.OK, TokenBody); }
            return r.Headers.TryGetValues("authorization", out var v) && issued < 2
                ? Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"expired\",\"Code\":\"DeniedAccess\"}}")
                : Json(HttpStatusCode.OK, "{\"Locations\":[]}");
        });
        var gateway = Gateway(handler);

        var result = await gateway.CallAsync(
            (token, ct) => gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest { Authorization = token, SiteId = "1" }, cancellationToken: ct),
            CancellationToken.None);
        Assert.IsNotNull(result);
        Assert.AreEqual(2, issued);
    }

    [TestMethod]
    public async Task AProviderRefusalKeepsItsReasonAsA422()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath.Contains("usertoken")
            ? Json(HttpStatusCode.OK, TokenBody)
            : Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"Class is full\",\"Code\":\"InvalidClass\"}}"));
        var gateway = Gateway(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.CallAsync(
            (token, ct) => gateway.Client.SiteApi.GetLocations(new GetLocationsOperationRequest { Authorization = token, SiteId = "1" }, cancellationToken: ct),
            CancellationToken.None, write: true));
        Assert.AreEqual(422, (int)ex.Status);
        Assert.AreEqual("Class is full", ex.Message);
    }

    [TestMethod]
    public void MissingSettingsRefuseToStart()
    {
        var result = new MindbodySettingsValidator().Validate(null, new MindbodySettings { ApiKey = " ", SiteId = "x" });
        Assert.IsTrue(result.Failed);
    }
}
