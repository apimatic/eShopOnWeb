using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class MaxioSubscriptionBillingServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public int CreateSubscriptionPosts;
        public bool SubscriptionExists;
        public bool DropCreate;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            static HttpResponseMessage Json(HttpStatusCode s, string j) =>
                new(s) { Content = new StringContent(j, System.Text.Encoding.UTF8, "application/json") };
            const string sub = """{"subscription":{"id":7,"state":"active","product":{"handle":"pro","name":"Pro","price_in_cents":100},"customer":{"reference":"eshopweb-user:u1"}}}""";

            if (path.Contains("product_families/handle:fam/products"))
                return Task.FromResult(Json(HttpStatusCode.OK, """[{"product":{"handle":"pro","name":"Pro","price_in_cents":100}}]"""));
            if (path.Contains("customers/lookup"))
                return Task.FromResult(Json(HttpStatusCode.OK, """{"customer":{"id":5,"reference":"eshopweb-user:u1"}}"""));
            if (path.Contains("customers/5/subscriptions"))
                return Task.FromResult(Json(HttpStatusCode.OK, SubscriptionExists ? "[" + sub + "]" : "[]"));
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                CreateSubscriptionPosts++;
                SubscriptionExists = true; // the provider acted
                if (DropCreate) throw new HttpRequestException("connection reset");
                return Task.FromResult(Json(HttpStatusCode.Created, sub));
            }
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }
    }

    private static (MaxioSubscriptionBillingService, Stub) Create(Stub stub)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" }
        });
        var settings = new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" };
        return (new MaxioSubscriptionBillingService(client, settings, NullLogger<MaxioSubscriptionBillingService>.Instance), stub);
    }

    private static readonly BillingCustomer Caller = new("eshopweb-user:u1", "a@b.c", "A", "B");

    [Fact]
    public async Task Subscribe_DroppedConnection_IsSettledByReRead_SingleWrite()
    {
        var (svc, stub) = Create(new Stub { DropCreate = true });
        var result = await svc.SubscribeAsync(Caller, "pro", CancellationToken.None);
        Assert.Equal("pro", result.PlanHandle);
        Assert.Equal(1, stub.CreateSubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_Twice_WritesOnce()
    {
        var (svc, stub) = Create(new Stub());
        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => svc.SubscribeAsync(Caller, "pro", CancellationToken.None)));
        Assert.Equal(1, stub.CreateSubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsInvalidRequest()
    {
        var (svc, stub) = Create(new Stub());
        var ex = await Assert.ThrowsAsync<BillingException>(() => svc.SubscribeAsync(Caller, "nope", CancellationToken.None));
        Assert.Equal(BillingFailureKind.InvalidRequest, ex.Kind);
        Assert.Equal(0, stub.CreateSubscriptionPosts);
    }

    [Fact]
    public void Settings_Blank_Rejected()
    {
        Assert.Throws<InvalidOperationException>(() => new MaxioSettings { ApiKey = " ", Subdomain = "s", ProductFamilyHandle = "f" }.EnsureValid());
    }
}
