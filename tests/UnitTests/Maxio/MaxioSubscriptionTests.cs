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

namespace Microsoft.eShopWeb.UnitTests.Maxio;

public class MaxioOptionsTests
{
    [Fact]
    public void ReportsEachMissingKeyByNameOnly()
    {
        var msg = MaxioOptions.Validate(new MaxioOptions { ApiKey = " " });
        Assert.NotNull(msg);
        Assert.Contains("Maxio:ApiKey", msg);
        Assert.Contains("Maxio:Subdomain", msg);
        Assert.Contains("Maxio:ProductFamilyHandle", msg);
    }

    [Fact]
    public void RejectsRelativeBaseUrl() =>
        Assert.Contains("Maxio:BaseUrl", MaxioOptions.Validate(new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "nope" }));

    [Fact]
    public void AcceptsCompleteOptions() =>
        Assert.Null(MaxioOptions.Validate(new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" }));
}

public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url)> Calls { get; } = new();
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _respond;
        public Stub(Func<HttpRequestMessage, (HttpStatusCode, string)> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Calls) Calls.Add((request.Method, request.RequestUri!.ToString()));
            var (status, body) = _respond(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request
            });
        }
    }

    private const string Plans = """[{"product":{"id":1,"handle":"plan-a","name":"A","price_in_cents":100,"interval":1,"interval_unit":"month","product_family":{"id":9,"handle":"fam"}}}]""";
    private static readonly SubscriberIdentity User = new("u1", "u1@example.com");

    private static (MaxioSubscriptionService, Stub) Build(Func<HttpRequestMessage, (HttpStatusCode, string)> respond)
    {
        var stub = new Stub(respond);
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
        };
        options.Server.Production.Us.Site = "testsite";
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);
        var svc = new MaxioSubscriptionService(client, new Converge(),
            Options.Create(new MaxioOptions { ApiKey = "test-key", Subdomain = "testsite", ProductFamilyHandle = "fam" }),
            NullLogger<MaxioSubscriptionService>.Instance);
        return (svc, stub);
    }

    [Fact]
    public async Task PlanNotInFamilyListing_IsRefusedWithoutAnyWrite()
    {
        var (svc, stub) = Build(_ => (HttpStatusCode.OK, Plans));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => svc.SubscribeAsync(User, "other", default));
        Assert.Equal(SubscriptionFailure.Invalid, ex.Failure);
        Assert.DoesNotContain(stub.Calls, c => c.Method == HttpMethod.Post);
        Assert.All(stub.Calls, c => Assert.StartsWith("https://testsite.chargify.com/", c.Url));
    }

    [Fact]
    public async Task ConcurrentSubscribe_CreatesOneSubscription_AndBothCallersSucceed()
    {
        var created = false;
        const string sub = """{"subscription":{"id":7,"state":"active","product":{"handle":"plan-a","name":"A","price_in_cents":100,"product_family":{"handle":"fam"}},"customer":{"id":5,"reference":"eshop-user:u1"}}}""";
        var (svc, stub) = Build(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("product_families")) return (HttpStatusCode.OK, Plans);
            if (path.Contains("customers/lookup")) return (HttpStatusCode.OK, """{"customer":{"id":5,"reference":"eshop-user:u1"}}""");
            if (path.EndsWith("customers/5/subscriptions.json")) return (HttpStatusCode.OK, created ? "[" + sub + "]" : "[]");
            if (r.Method == HttpMethod.Post && path.EndsWith("subscriptions.json")) { created = true; return (HttpStatusCode.Created, sub); }
            return (HttpStatusCode.NotFound, "{}");
        });
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => svc.SubscribeAsync(User, "plan-a", default)));
        Assert.All(results, r => { Assert.Equal(7, r.SubscriptionId); Assert.Equal("active", r.State); });
        Assert.Equal(1, stub.Calls.Count(c => c.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task SwitchOfSomeoneElsesSubscription_IsNotFound_AndSendsNoWrite()
    {
        const string sub = """{"subscription":{"id":7,"state":"active","product":{"handle":"plan-a","product_family":{"handle":"fam"}},"customer":{"id":99,"reference":"eshop-user:someone-else"}}}""";
        var (svc, stub) = Build(r => r.RequestUri!.AbsolutePath.Contains("product_families") ? (HttpStatusCode.OK, Plans) : (HttpStatusCode.OK, sub));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => svc.SwitchPlanAsync(User, 7, "plan-a", default));
        Assert.Equal(SubscriptionFailure.NotFound, ex.Failure);
        Assert.DoesNotContain(stub.Calls, c => c.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task MaxioUnauthorized_IsReportedAsGateway_NotAsCallerError()
    {
        var (svc, _) = Build(_ => (HttpStatusCode.Unauthorized, "{}"));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => svc.ListPlansAsync(default));
        Assert.Equal(SubscriptionFailure.Gateway, ex.Failure);
    }
}
