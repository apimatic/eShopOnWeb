using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Studio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.ClassApi;

namespace PublicApiIntegrationTests.StudioEndpoints;

/// <summary>
/// The staff-token provider and the gateway, driven through the SDK's HttpClient seam with a stub handler and a fake
/// clock. The stub only stands in for the network; the sandbox tests cover the real Mindbody answers.
/// </summary>
[TestClass]
public class StudioGatewayTests
{
    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly FakeClock _clock;
        public List<(HttpMethod Method, string Path, string? Authorization)> Requests { get; } = new();
        public int Issued, Renewed;
        public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

        public StubHandler(FakeClock clock) => _clock = clock;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            string? auth = request.Headers.TryGetValues("authorization", out var v) ? v.FirstOrDefault() : null;
            lock (Requests)
                Requests.Add((request.Method, path, auth));

            if (path.EndsWith("/usertoken/issue"))
                return Task.FromResult(Json(HttpStatusCode.OK, Token($"issued-{Interlocked.Increment(ref Issued)}")));
            if (path.EndsWith("/usertoken/renew"))
                return Task.FromResult(Json(HttpStatusCode.OK, Token($"renewed-{Interlocked.Increment(ref Renewed)}")));
            var custom = Override?.Invoke(request);
            if (custom is not null)
                return Task.FromResult(custom);
            return Task.FromResult(Json(HttpStatusCode.OK, "{\"Classes\":[]}"));
        }

        private string Token(string value) =>
            $"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"{value}\",\"Expires\":\"{_clock.Now.AddHours(24):O}\"}}";
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (MindbodyGateway Gateway, StaffTokenProvider Tokens, StubHandler Handler, FakeClock Clock) Build()
    {
        var clock = new FakeClock();
        var handler = new StubHandler(clock);
        var client = new MindbodyPublicApiClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan },
            new MindbodyPublicApiClientOptions { ApiKey = "test-api-key", Retry = RetryOptions.Disabled() });
        var settings = Options.Create(new MindbodySettings
        {
            ApiKey = "test-api-key", SiteId = "1", Username = "test-user", Password = "test-password",
        });
        var tokens = new StaffTokenProvider(client, settings, clock, NullLogger<StaffTokenProvider>.Instance);
        return (new MindbodyGateway(client, tokens, settings, NullLogger<MindbodyGateway>.Instance), tokens, handler, clock);
    }

    private static Task<GetClassesResponse> ReadClasses(MindbodyGateway gw, CancellationToken ct = default) =>
        gw.ReadAsync((token, options, c) => gw.Client.ClassApi.GetClasses(
            new GetClassesOperationRequest { SiteId = gw.SiteId, Authorization = token }, options, c), ct);

    private static Task<AddClientToClassResponse> BookClass(MindbodyGateway gw, CancellationToken ct = default) =>
        gw.WriteAsync((token, options, c) => gw.Client.ClassApi.AddClientToClass(
            new AddClientToClassOperationRequest
            {
                SiteId = gw.SiteId, Authorization = token,
                Body = new AddClientToClassRequest { ClientId = "1", ClassId = 1 },
            }, options, c), ct);

    [TestMethod]
    public async Task The_token_is_issued_once_and_reused()
    {
        var (gw, _, handler, _) = Build();
        await ReadClasses(gw);
        await ReadClasses(gw);
        Assert.AreEqual(1, handler.Issued);
        Assert.AreEqual(0, handler.Renewed);
    }

    [TestMethod]
    public async Task Concurrent_callers_share_one_sign_in()
    {
        var (gw, _, handler, _) = Build();
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => ReadClasses(gw)));
        Assert.AreEqual(1, handler.Issued);
    }

    [TestMethod]
    public async Task A_token_close_to_expiry_is_renewed_and_after_seven_renewals_issued_again()
    {
        var (gw, _, handler, clock) = Build();
        await ReadClasses(gw);

        for (var i = 1; i <= 7; i++)
        {
            clock.Now = clock.Now.AddHours(23.5);   // inside the last hour of the token's life
            await ReadClasses(gw);
            Assert.AreEqual(i, handler.Renewed);
        }

        clock.Now = clock.Now.AddHours(23.5);       // the renewal cap is reached: sign in again
        await ReadClasses(gw);
        Assert.AreEqual(7, handler.Renewed);
        Assert.AreEqual(2, handler.Issued);
    }

    [TestMethod]
    public async Task A_rejected_token_is_replaced_and_the_call_is_sent_again_once()
    {
        var (gw, _, handler, _) = Build();
        var rejected = false;
        handler.Override = request =>
        {
            if (!rejected && request.RequestUri!.AbsolutePath.EndsWith("/class/classes"))
            {
                rejected = true;
                return Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"expired\",\"Code\":\"InvalidToken\"}}");
            }
            return null;
        };

        await ReadClasses(gw);

        var classCalls = handler.Requests.Where(r => r.Path.EndsWith("/class/classes")).ToList();
        Assert.AreEqual(2, classCalls.Count);
        Assert.AreEqual("issued-1", classCalls[0].Authorization);
        Assert.AreEqual("issued-2", classCalls[1].Authorization);
    }

    [TestMethod]
    public async Task A_provider_refusal_becomes_a_422_with_the_providers_reason()
    {
        var (gw, _, handler, _) = Build();
        handler.Override = _ => Json(HttpStatusCode.BadRequest,
            "{\"Error\":{\"Message\":\"The class is full.\",\"Code\":\"ClassFull\"}}");

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => BookClass(gw));

        Assert.AreEqual(422, ex.StatusCode);
        StringAssert.Contains(ex.Message, "The class is full.");
    }

    [TestMethod]
    public async Task A_provider_failure_on_a_read_is_a_503()
    {
        var (gw, _, handler, _) = Build();
        handler.Override = _ => Json(HttpStatusCode.InternalServerError, "{}");

        var ex = await Assert.ThrowsExceptionAsync<StudioException>(() => ReadClasses(gw));

        Assert.AreEqual(503, ex.StatusCode);
    }

    [TestMethod]
    public async Task A_write_whose_connection_fails_is_sent_once_and_reported_as_an_unknown_outcome()
    {
        var (gw, _, handler, _) = Build();
        handler.Override = _ => throw new HttpRequestException("connection reset");

        await Assert.ThrowsExceptionAsync<MindbodyUnknownOutcomeException>(() => BookClass(gw));

        Assert.AreEqual(1, handler.Requests.Count(r => r.Path.EndsWith("/class/addclienttoclass")));
    }

    [TestMethod]
    public async Task A_write_answered_with_a_server_error_is_an_unknown_outcome_too()
    {
        var (gw, _, handler, _) = Build();
        handler.Override = _ => Json(HttpStatusCode.InternalServerError, "{}");

        await Assert.ThrowsExceptionAsync<MindbodyUnknownOutcomeException>(() => BookClass(gw));
    }

    [TestMethod]
    public async Task A_booking_that_succeeds_returns_the_booking_id()
    {
        var (gw, _, handler, _) = Build();
        handler.Override = _ => Json(HttpStatusCode.OK, "{\"Visit\":{\"Id\":4242,\"ClassId\":1,\"ClientId\":\"1\"}}");

        var response = await BookClass(gw);

        Assert.AreEqual(4242L, response.Visit?.Id);
    }

    [TestMethod]
    public async Task Paged_reads_report_a_cut_short_list()
    {
        var (gw, _, handler, _) = Build();
        handler.Override = _ => Json(HttpStatusCode.OK,
            "{\"PaginationResponse\":{\"RequestedLimit\":100,\"RequestedOffset\":0,\"PageSize\":1,\"TotalResults\":1000}," +
            "\"Classes\":[{\"Id\":1}]}");

        var (items, truncated) = await gw.ReadAllPagesAsync<MindbodyPublicApi.Models.Class>(
            async (token, options, offset, limit, c) =>
            {
                var r = await gw.Client.ClassApi.GetClasses(new GetClassesOperationRequest
                    { SiteId = gw.SiteId, Authorization = token, RequestLimit = limit, RequestOffset = offset }, options, c);
                return (r.Classes, r.PaginationResponse);
            }, maxPages: 3, CancellationToken.None);

        Assert.AreEqual(3, items.Count);
        Assert.IsTrue(truncated, "stopping at the page cap before the list ends is reported");
    }
}
