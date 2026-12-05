using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.StudioEndpoints;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Requests.StaffApi;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

/// <summary>
/// The gateway against a stubbed HTTP seam (the SDK's own client, a fake handler): token reuse and renewal,
/// the single re-issue on a stale token, and how provider failures reach the caller.
/// </summary>
public class MindbodyGatewayTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<string> Paths { get; } = new();
        public Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            var response = _respond(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private sealed class Monitor : IOptionsMonitor<MindbodySettings>
    {
        public MindbodySettings CurrentValue { get; } = new()
        {
            ApiKey = "test-key", SiteId = "-99", Username = "staff", Password = "pw",
        };
        public MindbodySettings Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<MindbodySettings, string?> listener) => null;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static string TokenJson(string token, DateTimeOffset expires) =>
        $"{{\"TokenType\":\"Bearer\",\"AccessToken\":\"{token}\",\"Expires\":\"{expires:O}\"}}";

    private static MindbodyGateway Gateway(Stub stub)
    {
        var client = new MindbodyPublicApiClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, new MindbodyPublicApiClientOptions
        {
            ApiKey = "test-key",
            Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 0 },
        });
        return new MindbodyGateway(client, new Monitor(), NullLogger<MindbodyGateway>.Instance);
    }

    private static Task<MindbodyPublicApi.Models.GetStaffResponse> GetStaff(MindbodyGateway gw, CancellationToken ct = default) =>
        gw.Call((token, c) => gw.Client.StaffApi.GetStaff(new GetStaffOperationRequest { Authorization = token, SiteId = "-99" }, cancellationToken: c), ct);

    [Fact]
    public void SiteLocalTimesCarryTheStudiosOwnOffset()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        var winter = MindbodyGateway.FromSiteLocal(new DateTime(2026, 12, 7, 7, 0, 0, DateTimeKind.Unspecified), zone);
        var summer = MindbodyGateway.FromSiteLocal(new DateTime(2026, 7, 7, 7, 0, 0, DateTimeKind.Unspecified), zone);

        Assert.Equal(TimeSpan.FromHours(-8), winter.Offset);
        Assert.Equal(TimeSpan.FromHours(-7), summer.Offset);
        Assert.Equal("2026-12-07T07:00:00-08:00", winter.ToString("yyyy-MM-dd'T'HH:mm:sszzz"));
    }

    [Fact]
    public void ProviderValueReadWithTheHostOffsetKeepsItsWallClock()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
        // The SDK reads an offset-less value with whatever offset the host has; only the wall clock is the provider's.
        var read = new DateTimeOffset(2026, 12, 7, 7, 0, 0, TimeSpan.FromHours(5));

        Assert.Equal(TimeSpan.FromHours(-8), MindbodyGateway.FromSiteLocal(read, zone).Offset);
        Assert.Equal(7, MindbodyGateway.FromSiteLocal(read, zone).Hour);
    }

    [Fact]
    public async Task TokenIsIssuedOnceAndReusedWhileValid()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
            ? Json(HttpStatusCode.OK, TokenJson("t1", DateTimeOffset.UtcNow.AddHours(24)))
            : Json(HttpStatusCode.OK, "{\"StaffMembers\":[]}"));
        var gw = Gateway(stub);

        await GetStaff(gw);
        await GetStaff(gw);

        Assert.Equal(1, stub.Paths.FindAll(p => p.EndsWith("/usertoken/issue")).Count);
    }

    [Fact]
    public async Task ExpiredTokenIsIssuedAgainBeforeTheNextCall()
    {
        var issued = 0;
        var stub = new Stub(r =>
        {
            if (!r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")) return Json(HttpStatusCode.OK, "{\"StaffMembers\":[]}");
            issued++;
            // Already inside the renewal margin: the next call must not reuse it.
            return Json(HttpStatusCode.OK, TokenJson("t" + issued, DateTimeOffset.UtcNow.AddMinutes(2)));
        });
        var gw = Gateway(stub);

        await GetStaff(gw);
        await GetStaff(gw);

        Assert.Equal(2, issued);
    }

    [Fact]
    public async Task StaleTokenIsReplacedOnceAndTheCallRepeated()
    {
        var issued = 0;
        var calls = 0;
        var stub = new Stub(r =>
        {
            if (r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue"))
            {
                issued++;
                return Json(HttpStatusCode.OK, TokenJson("t" + issued, DateTimeOffset.UtcNow.AddHours(24)));
            }
            return ++calls == 1
                ? Json(HttpStatusCode.Unauthorized, "{\"Error\":{\"Message\":\"Invalid token\",\"Code\":\"InvalidToken\"}}")
                : Json(HttpStatusCode.OK, "{\"StaffMembers\":[]}");
        });
        var gw = Gateway(stub);

        var result = await GetStaff(gw);

        Assert.NotNull(result);
        Assert.Equal(2, issued);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task ProviderRefusalOfTheRequestReachesTheCallerAs4xxWithTheReason()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
            ? Json(HttpStatusCode.OK, TokenJson("t1", DateTimeOffset.UtcNow.AddHours(24)))
            : Json(HttpStatusCode.BadRequest, "{\"Error\":{\"Message\":\"The class is full.\",\"Code\":\"ClassFull\"}}"));
        var gw = Gateway(stub);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => GetStaff(gw));
        var translated = gw.Translate(ex);

        // A full class conflicts with the studio's state: 409 with the provider's own reason.
        Assert.Equal(409, translated.StatusCode);
        Assert.Equal("The class is full.", translated.Message);
    }

    [Fact]
    public async Task OurOwnCredentialFailureIsNotBlamedOnTheCaller()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath.EndsWith("/usertoken/issue")
            ? Json(HttpStatusCode.OK, TokenJson("t1", DateTimeOffset.UtcNow.AddHours(24)))
            : Json(HttpStatusCode.Forbidden, "{\"Error\":{\"Message\":\"No access\",\"Code\":\"Forbidden\"}}"));
        var gw = Gateway(stub);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => GetStaff(gw));

        Assert.Equal(502, gw.Translate(ex).StatusCode);
    }

    [Fact]
    public async Task LostConnectionOnAWriteIsAnUnknownOutcome()
    {
        var stub = new Stub(r => throw new HttpRequestException("connection reset"));
        var gw = Gateway(stub);

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => gw.Client.UserToken.IssueToken(
            new MindbodyPublicApi.Requests.UserToken.IssueTokenRequest { Body = new MindbodyPublicApi.Models.IssueRequest { Username = "a", Password = "b" } }));

        Assert.True(MindbodyGateway.IsUnknownOutcome(ex));
        Assert.Equal(503, gw.Translate(ex).StatusCode);
    }

    [Fact]
    public void DatesSentToTheProviderKeepTheirCalendarDay()
    {
        var sent = MindbodyGateway.DateParam(new DateOnly(2026, 12, 8));

        // Converted to a UTC-8 studio the instant is still on the 8th.
        Assert.Equal(8, sent.ToOffset(TimeSpan.FromHours(-8)).Day);
        Assert.Equal(8, sent.ToOffset(TimeSpan.FromHours(10)).Day);
    }
}
