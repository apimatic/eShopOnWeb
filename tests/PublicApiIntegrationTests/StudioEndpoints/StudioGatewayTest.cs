using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.ClassApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>The gateway and clock against a stubbed transport: how SDK failures reach the caller.</summary>
[TestClass]
public class StudioGatewayTest
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _next;
        public int Calls;
        public Stub(Func<HttpRequestMessage, HttpResponseMessage> next) => _next = next;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (request.RequestUri!.AbsolutePath.EndsWith("usertoken/issue", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(Json(HttpStatusCode.OK, "{\"AccessToken\":\"t\",\"Expires\":\"2099-01-01T00:00:00Z\"}"));
            return Task.FromResult(_next(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string body)
        => new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static StudioGateway GatewayOver(Stub stub)
    {
        var options = new StudioOptions { ApiKey = "k", SiteId = "-99", Username = "u", Password = "p" };
        var client = new MindbodyPublicApiClient(new HttpClient(stub), new MindbodyPublicApiClientOptions
        {
            ApiKey = "k",
            Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 0 },
        });
        var tokens = new StaffTokenProvider(client, options, NullLogger<StaffTokenProvider>.Instance);
        return new StudioGateway(client, options, tokens, NullLogger<StudioGateway>.Instance);
    }

    private static Task<MindbodyPublicApi.Models.AddClientToClassResponse> Book(StudioGateway gw)
        => gw.Staff((token, t) => gw.Client.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
        {
            Authorization = token,
            Body = new MindbodyPublicApi.Models.AddClientToClassRequest { ClientId = "1", ClassId = 2 },
        }, cancellationToken: t), CancellationToken.None);

    [TestMethod]
    public async Task ConnectionFailureOnAWriteIsAnUnknownOutcome()
    {
        var stub = new Stub(_ => throw new HttpRequestException("connection reset"));
        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => Book(GatewayOver(stub)));
        Assert.AreEqual(503, ex.StatusCode);
        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(2, stub.Calls); // token + exactly one send of the write: the SDK never resends a POST
    }

    [TestMethod]
    public async Task ProviderRefusalCarriesItsReasonAs409()
    {
        var stub = new Stub(_ => Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"Class is full\",\"Code\":\"ValidationFailed\"}}"));
        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => Book(GatewayOver(stub)));
        Assert.AreEqual(409, ex.StatusCode);
        Assert.AreEqual("Class is full", ex.Message);
        Assert.IsFalse(ex.OutcomeUnknown);
    }

    [TestMethod]
    public async Task UnreadableSuccessBodyIsAnUnknownOutcome()
    {
        var stub = new Stub(_ => Json(HttpStatusCode.OK, "{\"Visit\":\"not-an-object\"}"));
        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => Book(GatewayOver(stub)));
        Assert.IsTrue(ex.OutcomeUnknown);
    }

    [TestMethod]
    public async Task RefusedTokenIsReissuedOnceAndTheCallSentAgain()
    {
        var calls = 0;
        var stub = new Stub(_ => ++calls == 1
            ? Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"denied\",\"Code\":\"DeniedAccess\"}}")
            : Json(HttpStatusCode.OK, "{\"Visit\":{\"Id\":7}}"));
        var response = await Book(GatewayOver(stub));
        Assert.AreEqual(7, response.Visit!.Id);
    }

    [TestMethod]
    public void MindbodyClockValuesAreReadAsSiteLocalTime()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        // The SDK labels the provider's offset-less "2026-12-07T07:00:00" as UTC; it is Pacific wall-clock time.
        var sdk = new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.Zero);
        var site = SiteClock.FromSdk(sdk, zone);
        Assert.AreEqual(TimeSpan.FromHours(-8), site.Offset);
        Assert.AreEqual("2026-12-07T07:00:00-08:00", site.ToString("yyyy-MM-dd'T'HH:mm:sszzz"));
        var summer = SiteClock.FromSdk(new DateTimeOffset(2026, 7, 7, 7, 0, 0, TimeSpan.Zero), zone);
        Assert.AreEqual(TimeSpan.FromHours(-7), summer.Offset);
    }

    [TestMethod]
    public void MissingSettingsRefuseToStart()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(
            new System.Collections.Generic.Dictionary<string, string?> { ["Mindbody:ApiKey"] = "x", ["Mindbody:SiteId"] = " " }).Build();
        var ex = Assert.ThrowsException<InvalidOperationException>(() => StudioOptions.Load(config));
        StringAssert.Contains(ex.Message, "Mindbody:SiteId");
        StringAssert.Contains(ex.Message, "Mindbody:Username");
        StringAssert.Contains(ex.Message, "Mindbody:Password");
        Assert.IsFalse(ex.Message.Contains("Mindbody:ApiKey"));
    }
}
