using System;
using System.Collections.Concurrent;
using System.Net;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi.Requests.ClassApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// Failure paths that cannot be provoked on the sandbox on demand: the connection to the studio fails, the
/// staff token expires, the studio is at another address. Only the HTTP transport is replaced here; the
/// SDK, the gateway and the token provider are the real ones. The feature tests call the real sandbox.
/// </summary>
[TestClass]
public class StudioGatewayTest
{
    private sealed class FakeClock : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class StubStudio : HttpMessageHandler
    {
        private readonly FakeClock _clock;
        public ConcurrentQueue<Uri> Requests { get; } = new();
        public int TokensIssued;
        public bool Offline;
        public int UnauthorizedOnce;
        public int CallsWithAnExpiredToken;
        private readonly ConcurrentDictionary<string, DateTimeOffset> _issued = new();

        public StubStudio(FakeClock clock) => _clock = clock;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue(request.RequestUri!);
            var path = request.RequestUri!.AbsolutePath;

            if (path.EndsWith("/usertoken/issue"))
            {
                var n = Interlocked.Increment(ref TokensIssued);
                var expires = _clock.GetUtcNow().AddHours(24).ToString("O");
                _issued[$"token-{n}"] = _clock.GetUtcNow().AddHours(24);
                return Task.FromResult(Json($"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"token-{n}\",\"Expires\":\"{expires}\"}}"));
            }
            if (request.Headers.TryGetValues("authorization", out var auth)
                && _issued.TryGetValue(auth.First(), out var validUntil) && _clock.GetUtcNow() >= validUntil)
                Interlocked.Increment(ref CallsWithAnExpiredToken);
            if (Offline) throw new HttpRequestException("connection reset");
            if (UnauthorizedOnce > 0 && Interlocked.Decrement(ref UnauthorizedOnce) >= 0)
                return Task.FromResult(Json("{\"Error\":{\"Message\":\"expired\",\"Code\":\"DeniedAccess\"}}", HttpStatusCode.Unauthorized));
            if (path.EndsWith("/class/classes"))
                return Task.FromResult(Json("{\"Classes\":[]}"));
            if (path.EndsWith("/class/addclienttoclass"))
                return Task.FromResult(Json("{\"Visit\":{\"Id\":7}}"));
            return Task.FromResult(Json("{}", HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    private static (StudioGateway Gateway, StubStudio Stub, FakeClock Clock) Build(string? baseUrl = null)
    {
        var clock = new FakeClock();
        var stub = new StubStudio(clock);
        var settings = new MindbodySettings { ApiKey = "key", SiteId = "1", Username = "user", Password = "pw", BaseUrl = baseUrl };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddStudio(settings);
        services.AddHttpClient("MindbodyStudio").ConfigurePrimaryHttpMessageHandler(() => stub);
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<StudioGateway>(), stub, clock);
    }

    private static Task<MindbodyPublicApi.Models.GetClassesResponse> Read(StudioGateway gw) =>
        gw.CallAsync("GetClasses", false, CancellationToken.None, (c, site, auth, t) =>
            c.ClassApi.GetClasses(new GetClassesOperationRequest { SiteId = site, Authorization = auth }, cancellationToken: t));

    private static Task<MindbodyPublicApi.Models.AddClientToClassResponse> Write(StudioGateway gw) =>
        gw.CallAsync("AddClientToClass", true, CancellationToken.None, (c, site, auth, t) =>
            c.ClassApi.AddClientToClass(new AddClientToClassOperationRequest
            {
                SiteId = site,
                Authorization = auth,
                Body = new MindbodyPublicApi.Models.AddClientToClassRequest { ClientId = "1", ClassId = 1 },
            }, cancellationToken: t));

    [TestMethod]
    public async Task ABaseUrlOverrideIsUsedVerbatimAndTheDefaultIsThePublicAddress()
    {
        var (custom, customStub, _) = Build("https://studio.example.test/gateway");
        await Read(custom);
        Assert.IsTrue(customStub.Requests.TryPeek(out var first));
        Assert.AreEqual("studio.example.test", first!.Host);
        StringAssert.StartsWith(first.AbsolutePath, "/gateway/");

        var (standard, standardStub, _) = Build();
        await Read(standard);
        Assert.IsTrue(standardStub.Requests.TryPeek(out var def));
        Assert.AreEqual("api.mindbodyonline.com", def!.Host);
    }

    [TestMethod]
    public async Task TheStaffTokenIsIssuedAgainBeforeItExpiresSoTheAppRunsForWeeks()
    {
        var (gw, stub, clock) = Build();
        await Read(gw);
        await Read(gw);
        Assert.AreEqual(1, stub.TokensIssued, "one token serves the calls while it is valid");

        for (var day = 0; day < 21; day++) // three weeks without a restart
        {
            clock.Advance(TimeSpan.FromHours(23.5));
            await Read(gw);
            await Read(gw);
        }
        Assert.IsTrue(stub.TokensIssued >= 11, "a new token each time the last one was about to expire");
        Assert.AreEqual(0, stub.CallsWithAnExpiredToken, "no call was ever sent with an expired token");
    }

    [TestMethod]
    public async Task ARefusedTokenIsReplacedAndTheCallSentOnce()
    {
        var (gw, stub, _) = Build();
        stub.UnauthorizedOnce = 1;
        await Read(gw);
        Assert.AreEqual(2, stub.TokensIssued);
    }

    [TestMethod]
    public async Task AReadThatCannotConnectAnswersAsATimeoutNotAnUnknownOutcome()
    {
        var (gw, stub, _) = Build();
        await Read(gw);
        stub.Offline = true;
        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => Read(gw));
        Assert.IsNotInstanceOfType(ex, typeof(StudioUnknownOutcomeException));
        Assert.AreEqual(504, ex.Status);
    }

    [TestMethod]
    public async Task AWriteThatLosesItsConnectionIsAnUnknownOutcomeAndIsSentOnlyOnce()
    {
        var (gw, stub, _) = Build();
        await Read(gw);
        stub.Offline = true;
        var before = stub.Requests.Count;
        await Assert.ThrowsExceptionAsync<StudioUnknownOutcomeException>(() => Write(gw));
        Assert.AreEqual(1, stub.Requests.Count - before, "the SDK does not resend a POST after a connection failure");
    }
}
