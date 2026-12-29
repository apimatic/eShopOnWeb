using System.Net;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path)> Calls { get; } = new();
        public Func<HttpRequestMessage, (HttpStatusCode, string)> Respond { get; set; } = _ => (HttpStatusCode.NotFound, "{}");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath));
            var (status, body) = Respond(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request
            });
        }
    }

    private const string Plans = """[{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"handle":"basic","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""";
    private static readonly SubscriptionUser User = new("u1", "shopper@example.com");

    private static string Customer => """{"customer":{"id":7,"reference":"eshop-user-u1","email":"shopper@example.com"}}""";
    private static string Subs(string state, string plan) =>
        "[{\"subscription\":{\"id\":5,\"state\":\"" + state + "\",\"product\":{\"handle\":\"" + plan + "\",\"name\":\"" + plan + "\",\"price_in_cents\":100}}}]";

    private static MaxioSubscriptionService Create(Stub stub) => new(
        new MaxioAdvancedBillingClient(new HttpClient(stub), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
            Server = new() { Production = new() { Us = { BaseUrl = "https://maxio.test" } } },
            Retry = RetryOptions.Disabled(),
        }),
        new Settle(),
        Options.Create(new MaxioSettings { ProductFamilyHandle = "fam" }),
        NullLogger<MaxioSubscriptionService>.Instance);

    private static (HttpStatusCode, string) Route(HttpRequestMessage r, string subsJson)
    {
        var p = r.RequestUri!.AbsolutePath;
        if (p.Contains("/product_families/")) return (HttpStatusCode.OK, Plans);
        if (p.EndsWith("/customers/lookup.json")) return (HttpStatusCode.OK, Customer);
        if (p.Contains("/customers/7/subscriptions")) return (HttpStatusCode.OK, subsJson);
        return (HttpStatusCode.InternalServerError, "{}");
    }

    [Fact]
    public async Task Subscribe_WhenUserAlreadyHoldsThePlan_WritesNothingAndSucceeds()
    {
        var stub = new Stub();
        stub.Respond = r => Route(r, Subs("active", "pro"));

        var info = await Create(stub).SubscribeAsync(User, "pro", default);

        Assert.Equal(5, info.SubscriptionId);
        Assert.True(info.IsActive);
        Assert.DoesNotContain(stub.Calls, c => c.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRefusedBeforeAnyCustomerOrWrite()
    {
        var stub = new Stub();
        stub.Respond = r => Route(r, "[]");

        var ex = await Assert.ThrowsAsync<BillingException>(() => Create(stub).SubscribeAsync(User, "nope", default));

        Assert.Equal(BillingFailureKind.InvalidRequest, ex.Kind);
        Assert.DoesNotContain(stub.Calls, c => c.Method != HttpMethod.Get || c.Path.Contains("customers"));
    }

    [Fact]
    public async Task Cancel_WhenAlreadyCanceled_IsTheSuccessWithoutAWrite()
    {
        var stub = new Stub();
        stub.Respond = r => Route(r, Subs("canceled", "pro"));

        var info = await Create(stub).CancelAsync(User, 5, default);

        Assert.False(info.IsActive);
        Assert.DoesNotContain(stub.Calls, c => c.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Cancel_SubscriptionTheUserDoesNotHold_IsNotFound()
    {
        var stub = new Stub();
        stub.Respond = r => Route(r, Subs("active", "pro"));

        var ex = await Assert.ThrowsAsync<BillingException>(() => Create(stub).CancelAsync(User, 999, default));

        Assert.Equal(BillingFailureKind.NotFound, ex.Kind);
        Assert.DoesNotContain(stub.Calls, c => c.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Switch_WhenAlreadyOnNewPlan_WritesNothing()
    {
        var stub = new Stub();
        stub.Respond = r => Route(r, Subs("active", "basic"));

        var info = await Create(stub).SwitchPlanAsync(User, 5, "basic", default);

        Assert.Equal("basic", info.PlanHandle);
        Assert.DoesNotContain(stub.Calls, c => c.Method != HttpMethod.Get);
    }

    [Fact]
    public async Task Subscribe_ProviderDown_IsUnavailableNotACallerError()
    {
        var stub = new Stub();
        stub.Respond = _ => (HttpStatusCode.InternalServerError, "{}");

        var ex = await Assert.ThrowsAsync<BillingException>(() => Create(stub).SubscribeAsync(User, "pro", default));

        Assert.Equal(BillingFailureKind.Unavailable, ex.Kind);
    }
}
