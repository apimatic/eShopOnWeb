using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>Failure paths that cannot be produced on demand against the sandbox: timeouts, dropped connections, token expiry, claims.</summary>
[TestClass]
public class StudioFailurePathTests
{
    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;
        public FakeTimeProvider(DateTimeOffset now) => _now = now;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<string> Requests { get; } = new();
        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return Task.FromResult(_responder(request));
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Token(string value, DateTimeOffset expires) =>
        Json(HttpStatusCode.OK, $"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"{value}\",\"Expires\":\"{expires:O}\"}}");

    private static (MindbodyGateway Gateway, StudioTokenProvider Tokens, FakeTimeProvider Clock) Build(StubHandler handler)
    {
        var settings = Options.Create(new MindbodySettings { ApiKey = "k", SiteId = "stub-site", Username = "u", Password = "p" });
        var options = new MindbodyPublicApiClientOptions
        {
            ApiKey = "k",
            Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 0 }
        };
        var client = new MindbodyPublicApiClient(new HttpClient(handler), options);
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2030-01-01T00:00:00Z"));
        var tokens = new StudioTokenProvider(client, settings, clock);
        return (new MindbodyGateway(client, tokens, settings, NullLogger<MindbodyGateway>.Instance), tokens, clock);
    }

    [TestMethod]
    public async Task StaffTokenIsRenewedBeforeItExpiresAndOnA401()
    {
        var issued = 0;
        var handler = new StubHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue"))
                return Token($"t{++issued}", DateTimeOffset.Parse("2030-01-02T00:00:00Z"));
            // the studio refuses the first token once, then accepts
            return r.Headers.GetValues("Authorization").Single() == "t1"
                ? Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"denied\",\"Code\":\"DeniedAccess\"}}")
                : Json(HttpStatusCode.OK, "{\"ReferralTypes\":[\"Google\"]}");
        });
        var (gateway, tokens, clock) = Build(handler);

        var result = await gateway.ReadAsync((token, options, ct) => gateway.Client.ClientApi.GetClientReferralTypes(
            new MindbodyPublicApi.Requests.ClientApi.GetClientReferralTypesOperationRequest { Authorization = token, SiteId = "stub-site" }, options, ct),
            CancellationToken.None);
        Assert.AreEqual("Google", result.ReferralTypes!.Single());
        Assert.AreEqual(2, issued, "refused once, renewed once");

        // weeks later the cached token is long past its expiry: a new one is issued without a restart
        clock.Advance(TimeSpan.FromDays(30));
        Assert.AreEqual("t3", await tokens.GetAsync(CancellationToken.None));
    }

    [TestMethod]
    public async Task ADroppedConnectionOnAWriteIsAnUnknownOutcomeNotAFailure()
    {
        var handler = new StubHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue"))
                return Token("t1", DateTimeOffset.Parse("2030-01-02T00:00:00Z"));
            throw new HttpRequestException("connection reset");
        });
        var (gateway, _, _) = Build(handler);

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.WriteAsync((token, options, ct) =>
            gateway.Client.ClassApi.AddClientToClass(new MindbodyPublicApi.Requests.ClassApi.AddClientToClassOperationRequest
            {
                Authorization = token,
                SiteId = "stub-site",
                Body = new MindbodyPublicApi.Models.AddClientToClassRequest { ClientId = "1", ClassId = 2 }
            }, options, ct), CancellationToken.None));

        Assert.IsTrue(ex.OutcomeUnknown);
        Assert.AreEqual(503, ex.StatusCode);
        Assert.AreEqual(1, handler.Requests.Count(r => r.EndsWith("/class/addclienttoclass")), "a write is never resent by the SDK");
    }

    [TestMethod]
    public async Task StudioRefusalsKeepTheirReasonAndOurOwnAuthFaultsAreNotTheCallers()
    {
        var handler = new StubHandler(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue"))
                return Token("t1", DateTimeOffset.Parse("2030-01-02T00:00:00Z"));
            return r.RequestUri.AbsolutePath.EndsWith("/class/classes")
                ? Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"Class is full\",\"Code\":\"ClassFull\"}}")
                : Json(HttpStatusCode.Forbidden, "<html>nope</html>");
        });
        var (gateway, _, _) = Build(handler);

        var refused = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.ReadAsync((token, options, ct) =>
            gateway.Client.ClassApi.GetClasses(new MindbodyPublicApi.Requests.ClassApi.GetClassesOperationRequest { Authorization = token }, options, ct),
            CancellationToken.None));
        Assert.AreEqual(400, refused.StatusCode);
        Assert.AreEqual("Class is full", refused.Message);

        var forbidden = await Assert.ThrowsExceptionAsync<StudioException>(() => gateway.ReadAsync((token, options, ct) =>
            gateway.Client.StaffApi.GetStaff(new MindbodyPublicApi.Requests.StaffApi.GetStaffOperationRequest { Authorization = token }, options, ct),
            CancellationToken.None));
        Assert.AreEqual(502, forbidden.StatusCode);
    }

    private static CatalogContext NewContext(string name) =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(name).Options);

    [TestMethod]
    public async Task ConcurrentRequestsForOneClaimRunTheWriteOnce()
    {
        var db = Guid.NewGuid().ToString();
        var writes = 0;

        Task<string> Run() => Task.Run(async () =>
        {
            var store = new StudioClaimStore(NewContext(db), NullLogger<StudioClaimStore>.Instance);
            return await store.RunAsync("class:1:2",
                async _ =>
                {
                    Interlocked.Increment(ref writes);
                    await Task.Delay(300);
                    return "booking-1";
                },
                _ => Task.FromResult<string?>("booking-1"), trustDone: false, CancellationToken.None);
        });

        var results = await Task.WhenAll(Run(), Run(), Run(), Run());

        Assert.AreEqual(1, writes);
        Assert.IsTrue(results.All(r => r == "booking-1"));
    }

    [TestMethod]
    public async Task AnUnknownOutcomeIsSettledByReReadingAndAnUnlandedWriteIsReleased()
    {
        var db = Guid.NewGuid().ToString();
        var store = new StudioClaimStore(NewContext(db), NullLogger<StudioClaimStore>.Instance);

        // the write timed out but landed: the re-read finds it, the caller gets a success
        var landed = await store.RunAsync("class:1:3",
            _ => throw new StudioException(503, "timeout", outcomeUnknown: true),
            _ => Task.FromResult<string?>("booking-9"), trustDone: false, CancellationToken.None);
        Assert.AreEqual("booking-9", landed);
        Assert.AreEqual("booking-9", await new StudioClaimStore(NewContext(db), NullLogger<StudioClaimStore>.Instance)
            .GetDoneResultAsync("class:1:3", CancellationToken.None));

        // the write timed out and did not land: 503, and the claim is released so the app's retry can proceed
        var failure = await Assert.ThrowsExceptionAsync<StudioException>(() => store.RunAsync("class:1:4",
            _ => throw new StudioException(503, "timeout", outcomeUnknown: true),
            _ => Task.FromResult<string?>(null), trustDone: false, CancellationToken.None));
        Assert.AreEqual(503, failure.StatusCode);
        var retried = await store.RunAsync("class:1:4", _ => Task.FromResult("booking-10"),
            _ => Task.FromResult<string?>(null), trustDone: false, CancellationToken.None);
        Assert.AreEqual("booking-10", retried);
    }

    [TestMethod]
    public async Task ARefusedWriteReleasesItsClaim()
    {
        var db = Guid.NewGuid().ToString();
        var store = new StudioClaimStore(NewContext(db), NullLogger<StudioClaimStore>.Instance);

        await Assert.ThrowsExceptionAsync<StudioException>(() => store.RunAsync("appt:1:2:3",
            _ => throw StudioException.Conflict("taken"), _ => Task.FromResult<string?>(null), trustDone: false, CancellationToken.None));

        Assert.IsNull(await store.GetDoneResultAsync("appt:1:2:3", CancellationToken.None));
        var again = await store.RunAsync("appt:1:2:3", _ => Task.FromResult("a-1"), _ => Task.FromResult<string?>(null),
            trustDone: false, CancellationToken.None);
        Assert.AreEqual("a-1", again);
    }
}
