using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public List<string> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");
            var (status, json) = _responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request
            });
        }
    }

    private static MaxioSubscriptionService Create(Stub stub, string? baseUrl = null)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" }
        };
        options.Server.Production.Us.Site = "test-site";
        if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, options);
        return new MaxioSubscriptionService(client,
            Options.Create(new MaxioSettings { ProductFamilyHandle = "fam" }),
            NullLogger<MaxioSubscriptionService>.Instance);
    }

    private const string Plans = """[{"product":{"id":1,"handle":"basic-plan","name":"Basic","price_in_cents":2900}}]""";

    [Fact]
    public async Task BaseUrlOverrideIsUsedVerbatim()
    {
        var stub = new Stub(_ => (HttpStatusCode.OK, Plans));
        await Create(stub, "https://maxio.example.test").ListPlansAsync(default);
        Assert.StartsWith("GET https://maxio.example.test/product_families/", stub.Calls[0]);
        Assert.Contains("fam", stub.Calls[0]);
    }

    [Fact]
    public async Task SubscribeRejectsPlanOutsideTheCatalogWithoutAnyWrite()
    {
        var stub = new Stub(_ => (HttpStatusCode.OK, Plans));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() =>
            Create(stub).SubscribeAsync(new SubscriberIdentity("u", null), "other-plan", default));
        Assert.Equal(SubscriptionFailure.InvalidRequest, ex.Failure);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task CancelOfForeignSubscriptionIsNotFoundAndNeverWrites()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath.Contains("lookup")
            ? (HttpStatusCode.OK, """{"customer":{"id":7,"reference":"u"}}""")
            : (HttpStatusCode.OK, "[]"));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() =>
            Create(stub).CancelAsync(new SubscriberIdentity("u", null), 123, default));
        Assert.Equal(SubscriptionFailure.NotFound, ex.Failure);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("DELETE") || c.StartsWith("POST"));
    }

    [Fact]
    public async Task WritesAreNeverResentOnA503()
    {
        var stub = new Stub(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("subscriptions.json")
            ? (HttpStatusCode.ServiceUnavailable, "{}")
            : r.RequestUri!.AbsolutePath.Contains("lookup") ? (HttpStatusCode.OK, """{"customer":{"id":7}}""")
            : r.RequestUri!.AbsolutePath.Contains("customers") ? (HttpStatusCode.OK, "[]")
            : (HttpStatusCode.OK, Plans));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() =>
            Create(stub).SubscribeAsync(new SubscriberIdentity("u", null), "basic-plan", default));
        Assert.Equal(SubscriptionFailure.Upstream, ex.Failure);
        Assert.Equal(1, stub.Calls.Count(c => c.StartsWith("POST")));
    }
}
