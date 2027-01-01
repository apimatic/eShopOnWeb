using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class SubscriptionBillingTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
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

    private static (SubscriptionBillingService Service, StubHandler Handler) Build(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler), options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new SubscriptionBillingService(client, new Converge(), settings, NullLogger<SubscriptionBillingService>.Instance), handler);
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Subscribe_RejectsPlanOutsideTheFamily_BeforeAnyWrite()
    {
        var (service, handler) = Build(_ => Json(HttpStatusCode.OK, """[{"product":{"handle":"basic-plan","name":"Basic"}}]"""));

        var ex = await Assert.ThrowsAsync<BillingException>(() =>
            service.SubscribeAsync(new BillingUser("u@example.com", "u@example.com"), "not-offered", default));

        Assert.Equal(400, ex.StatusCode);
        Assert.DoesNotContain(handler.Requests, r => r.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Cancel_OfSomeoneElsesSubscription_IsNotFoundAndWritesNothing()
    {
        var (service, handler) = Build(r => r.RequestUri!.AbsolutePath.Contains("lookup")
            ? Json(HttpStatusCode.OK, """{"customer":{"id":1,"reference":"u@example.com"}}""")
            : Json(HttpStatusCode.OK, """{"subscription":{"id":7,"state":"active","customer":{"id":2}}}"""));

        var ex = await Assert.ThrowsAsync<BillingException>(() => service.CancelAsync("u@example.com", 7, default));

        Assert.Equal(404, ex.StatusCode);
        Assert.DoesNotContain(handler.Requests, r => r.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Converge_FindsExistingRecord_WithoutWriting()
    {
        var writes = 0;
        var result = await new Converge().Once<string>("k", _ => Task.FromResult<string?>("existing"),
            _ => { writes++; return Task.FromResult("new"); }, default);
        Assert.Equal("existing", result);
        Assert.Equal(0, writes);
    }

    [Fact]
    public async Task Converge_AfterADroppedWrite_AnswersWithWhatTheProviderHolds()
    {
        var landed = false;
        var result = await new Converge().Once<string>("k2",
            _ => Task.FromResult<string?>(landed ? "landed" : null),
            _ => { landed = true; throw new SdkConnectionException("dropped") { Method = HttpMethod.Post, RequestUri = new Uri("https://maxio.test/x") }; },
            default);
        Assert.Equal("landed", result);
    }

    [Fact]
    public async Task Converge_SameKeyCallersTakeTurns_SoOnlyOneWrites()
    {
        var created = false;
        var writes = 0;
        var converge = new Converge();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => converge.Once<string>("k3",
            _ => Task.FromResult<string?>(created ? "made" : null),
            async _ => { await Task.Delay(20); writes++; created = true; return "made"; }, default)));
        Assert.All(results, r => Assert.Equal("made", r));
        Assert.Equal(1, writes);
    }

    [Fact]
    public void Settings_RequireKeyFamilyAndSubdomainOrBaseUrl()
    {
        var ctx = new System.ComponentModel.DataAnnotations.ValidationContext(new MaxioSettings());
        Assert.Equal(3, new MaxioSettings().Validate(ctx).Count());
        Assert.Empty(new MaxioSettings { ApiKey = "a", ProductFamilyHandle = "f", BaseUrl = "https://x.test" }.Validate(ctx));
    }
}
