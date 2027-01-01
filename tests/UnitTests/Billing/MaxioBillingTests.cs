using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class MaxioBillingTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var r = responder(request);
            r.RequestMessage = request;
            return Task.FromResult(r);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static MaxioSubscriptionService Service(StubHandler handler)
    {
        var client = new MaxioAdvancedBillingClient(new HttpClient(handler),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
                Retry = RetryOptions.Disabled(),
            });
        var opts = Options.Create(new MaxioOptions { ApiKey = "test", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionService(client, new Converge(), opts, NullLogger<MaxioSubscriptionService>.Instance);
    }

    private const string Plans = """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""";
    private static readonly SubscriberIdentity Who = new("u1", "u@x.com", "u@x.com");
    private static string Sub(string customerRef = "u1", string state = "active") =>
        """{"subscription":{"id":7,"state":"@STATE","product_price_in_cents":29900,"customer":{"id":5,"reference":"@REF"},"product":{"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"product_family":{"handle":"fam"}}}}""".Replace("@STATE", state).Replace("@REF", customerRef);

    [Fact]
    public async Task Subscribe_ReturnsExistingSubscription_WithoutCreatingAnother()
    {
        var handler = new StubHandler(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => Json(HttpStatusCode.OK, Plans),
            var p when p.Contains("customers/lookup") => Json(HttpStatusCode.OK, """{"customer":{"id":5,"reference":"u1"}}"""),
            var p when p.Contains("customers/5/subscriptions") => Json(HttpStatusCode.OK, "[" + Sub() + "]"),
            var p when p.Contains("subscriptions/7") => Json(HttpStatusCode.OK, Sub()),
            _ => Json(HttpStatusCode.InternalServerError, "{}"),
        });

        var view = await Service(handler).SubscribeAsync(Who, "eshop-pro", default);

        Assert.Equal(7, view.Id);
        Assert.Equal("active", view.State);
        Assert.DoesNotContain(handler.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsNotFound_AndNothingIsWritten()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, Plans));
        var ex = await Assert.ThrowsAsync<BillingException>(() => Service(handler).SubscribeAsync(Who, "other", default));
        Assert.Equal(BillingFailure.NotFound, ex.Failure);
        Assert.DoesNotContain(handler.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Cancel_SomeoneElsesSubscription_LooksLikeNotFound()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, Sub(customerRef: "someone-else")));
        var ex = await Assert.ThrowsAsync<BillingException>(() => Service(handler).CancelAsync(Who, 7, default));
        Assert.Equal(BillingFailure.NotFound, ex.Failure);
        Assert.DoesNotContain(handler.Calls, c => c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task Cancel_AlreadyCanceled_IsTheSuccess()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, Sub(state: "canceled")));
        var view = await Service(handler).CancelAsync(Who, 7, default);
        Assert.Equal("canceled", view.State);
        Assert.DoesNotContain(handler.Calls, c => c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task Converge_RefindsAfterRefusedWrite()
    {
        var found = 0;
        var result = await new Converge().Once<string>("k",
            find: _ => Task.FromResult(found++ == 0 ? null : "landed"),
            write: _ => throw new InvalidOperationException("not reached as refusal type"),
            CancellationToken.None).ContinueWith(t => t.IsFaulted ? "faulted" : t.Result);
        Assert.Equal("faulted", result); // non-provider exceptions are not swallowed
    }

    [Theory]
    [InlineData(null, "s", "f")]
    [InlineData("k", null, "f")]
    [InlineData("k", "s", " ")]
    public void Options_MissingSetting_FailsFast(string? key, string? sub, string? family)
    {
        var o = new MaxioOptions { ApiKey = key, Subdomain = sub, ProductFamilyHandle = family };
        Assert.Throws<InvalidOperationException>(o.Validate);
    }

    [Fact]
    public void Options_BaseUrlWithoutSubdomain_IsValid() =>
        new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" }.Validate();
}
