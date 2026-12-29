using System.Net;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

/// <summary>Provider-failure drills: the Maxio client runs over a stub handler, the service is the system under test.</summary>
public class MaxioSubscriptionServiceFaultTests
{
    private const string Plans = """[{"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";
    private const string Customer = """{"customer":{"id":7,"reference":"u@x.com"}}""";
    private static readonly SubscriberIdentity Who = new("u@x.com", "u@x.com", "u", "Shopper");

    private static string Sub(string plan, string state, int id = 11) =>
        $$"""{"subscription":{"id":{{id}},"state":"{{state}}","product":{"handle":"{{plan}}","name":"{{plan}}","price_in_cents":100}}}""";
    private static string Subs(params string[] items) => "[" + string.Join(",", items) + "]";

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add((request.Method, request.RequestUri!.AbsolutePath));
            var r = responder(request);
            r.RequestMessage = request;
            return Task.FromResult(r);
        }
        public int Count(HttpMethod m, string pathPart) => Requests.Count(r => r.Method == m && r.Path.Contains(pathPart));
    }

    private static HttpResponseMessage Json(HttpStatusCode s, string body) =>
        new(s) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static MaxioSubscriptionService Service(Stub stub)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
            Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(10), MaxJitter = TimeSpan.Zero },
        };
        options.Server.Production.Us.Site = "test";
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);
        var settings = Options.Create(new MaxioOptions { ApiKey = "test-key", Subdomain = "test", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionService(client, settings, NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static HttpResponseMessage? Common(HttpRequestMessage r, string subsBody)
    {
        var p = r.RequestUri!.AbsolutePath;
        if (r.Method == HttpMethod.Get && p.EndsWith("/products.json")) return Json(HttpStatusCode.OK, Plans);
        if (r.Method == HttpMethod.Get && p.EndsWith("/customers/lookup.json")) return Json(HttpStatusCode.OK, Customer);
        if (r.Method == HttpMethod.Get && p.EndsWith("/subscriptions.json") && p.Contains("/customers/")) return Json(HttpStatusCode.OK, subsBody);
        return null;
    }

    [Fact]
    public async Task Subscribe_WriteAnswered503_IsSentOnce_AndCallerGetsCleanFailure()
    {
        var stub = new Stub(r => Common(r, "[]") ?? Json(HttpStatusCode.ServiceUnavailable, "{}"));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Service(stub).SubscribeAsync(Who, "eshop-pro", default));
        Assert.Equal(SubscriptionFailureKind.ProviderUnavailable, ex.Kind);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_WriteConnectionDropped_IsSentOnce_AndCallerGetsCleanFailure()
    {
        var stub = new Stub(r => Common(r, "[]") ?? throw new HttpRequestException("connection reset"));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Service(stub).SubscribeAsync(Who, "eshop-pro", default));
        Assert.Equal(SubscriptionFailureKind.ProviderUnavailable, ex.Kind);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_DroppedWriteThatActuallyLanded_IsSettledAsSuccess()
    {
        var created = false;
        var stub = new Stub(r =>
        {
            if (r.Method == HttpMethod.Post) { created = true; throw new HttpRequestException("reset after send"); }
            return Common(r, created ? Subs(Sub("eshop-pro", "active")) : "[]")!;
        });
        var result = await Service(stub).SubscribeAsync(Who, "eshop-pro", default);
        Assert.Equal(11, result.SubscriptionId);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_AlreadyHeld_IsSuccessWithoutWrite()
    {
        var stub = new Stub(r => Common(r, Subs(Sub("eshop-pro", "active")))!);
        var result = await Service(stub).SubscribeAsync(Who, "eshop-pro", default);
        Assert.Equal("eshop-pro", result.PlanHandle);
        Assert.Equal(0, stub.Requests.Count(x => x.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyCustomerOrSubscriptionCall()
    {
        var stub = new Stub(r => Common(r, "[]")!);
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Service(stub).SubscribeAsync(Who, "not-offered", default));
        Assert.Equal(SubscriptionFailureKind.InvalidPlan, ex.Kind);
        Assert.DoesNotContain(stub.Requests, x => x.Path.Contains("/customers"));
    }

    [Fact]
    public async Task Plans_ReadAnswered503Once_ThenSucceeds()
    {
        var calls = 0;
        var stub = new Stub(_ => ++calls == 1 ? Json(HttpStatusCode.ServiceUnavailable, "{}") : Json(HttpStatusCode.OK, Plans));
        var list = await Service(stub).ListPlansAsync(default);
        Assert.Equal(2, list.Plans.Count);
        Assert.False(list.Truncated);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Subscribe_LastCallAnswered500_CallerGetsNoSuccess()
    {
        var subsReads = 0;
        var stub = new Stub(r =>
        {
            var p = r.RequestUri!.AbsolutePath;
            if (r.Method == HttpMethod.Get && p.Contains("/customers/") && p.EndsWith("/subscriptions.json"))
                return ++subsReads == 1 ? Json(HttpStatusCode.OK, "[]") : Json(HttpStatusCode.InternalServerError, "{}");
            if (r.Method == HttpMethod.Post) return Json(HttpStatusCode.OK, Sub("eshop-pro", "active"));
            return Common(r, "[]")!;
        });
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Service(stub).SubscribeAsync(Who, "eshop-pro", default));
        Assert.Equal(SubscriptionFailureKind.ProviderUnavailable, ex.Kind);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Cancel_WriteAnswered503_IsSentOnce_AndCallerGetsCleanFailure()
    {
        var stub = new Stub(r => Common(r, Subs(Sub("eshop-pro", "active"))) ?? Json(HttpStatusCode.ServiceUnavailable, "{}"));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Service(stub).CancelAsync(Who, 11, default));
        Assert.Equal(SubscriptionFailureKind.ProviderUnavailable, ex.Kind);
        Assert.Equal(1, stub.Requests.Count(x => x.Method == HttpMethod.Delete)); // DELETE is SDK-retryable: retries are off for writes
    }

    [Fact]
    public async Task Cancel_ConnectionDropped_IsSentOnce()
    {
        var stub = new Stub(r => Common(r, Subs(Sub("eshop-pro", "active"))) ?? throw new HttpRequestException("reset"));
        await Assert.ThrowsAsync<SubscriptionException>(() => Service(stub).CancelAsync(Who, 11, default));
        Assert.Equal(1, stub.Requests.Count(x => x.Method == HttpMethod.Delete));
    }

    [Fact]
    public async Task Cancel_AlreadyCanceled_IsSuccessWithoutWrite()
    {
        var stub = new Stub(r => Common(r, Subs(Sub("eshop-pro", "canceled")))!);
        var result = await Service(stub).CancelAsync(Who, 11, default);
        Assert.Equal("canceled", result.State);
        Assert.DoesNotContain(stub.Requests, x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task Cancel_ForeignSubscription_IsNotFound()
    {
        var stub = new Stub(r => Common(r, Subs(Sub("eshop-pro", "active")))!);
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Service(stub).CancelAsync(Who, 999, default));
        Assert.Equal(SubscriptionFailureKind.NotFound, ex.Kind);
        Assert.DoesNotContain(stub.Requests, x => x.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task Switch_WriteAnswered503_IsSentOnce()
    {
        var stub = new Stub(r => Common(r, Subs(Sub("eshop-pro", "active"))) ?? Json(HttpStatusCode.ServiceUnavailable, "{}"));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Service(stub).SwitchPlanAsync(Who, 11, "basic-plan", default));
        Assert.Equal(SubscriptionFailureKind.ProviderUnavailable, ex.Kind);
        Assert.Equal(1, stub.Requests.Count(x => x.Method == HttpMethod.Post && x.Path.Contains("/migrations")));
    }

    [Fact]
    public async Task Switch_AlreadyOnTarget_IsSuccessWithoutWrite()
    {
        var stub = new Stub(r => Common(r, Subs(Sub("basic-plan", "active")))!);
        var result = await Service(stub).SwitchPlanAsync(Who, 11, "basic-plan", default);
        Assert.Equal("basic-plan", result.PlanHandle);
        Assert.DoesNotContain(stub.Requests, x => x.Method == HttpMethod.Post);
    }
}
