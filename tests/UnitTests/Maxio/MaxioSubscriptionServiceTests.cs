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

public class MaxioSubscriptionServiceTests
{
    private sealed class Stub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, (HttpStatusCode, string)> _responder;
        public List<string> Calls { get; } = new();
        public Stub(Func<HttpRequestMessage, (HttpStatusCode, string)> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            var (status, json) = _responder(request);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            });
        }
    }

    private static MaxioSubscriptionService Build(Stub stub)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            Retry = MaxioAdvancedBilling.Core.Configuration.RetryOptions.Disabled(),
        };
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub), options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        return new MaxioSubscriptionService(client, settings, NullLogger<MaxioSubscriptionService>.Instance);
    }

    private static readonly SubscriberIdentity User = new("user-1", "u@example.com", "u@example.com");
    private const string Plans = """[{"product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900}},{"product":{"id":2,"handle":"basic","name":"Basic","price_in_cents":2900}}]""";

    private static string SubJson(int id, string handle, string state, int customerId = 7) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"customer\":{\"id\":" + customerId +
        "},\"product\":{\"id\":1,\"handle\":\"" + handle + "\",\"name\":\"" + handle + "\",\"price_in_cents\":100}}}";

    [Fact]
    public async Task Subscribe_RejectsPlanNotOfferedWithoutWriting()
    {
        var stub = new Stub(r => (HttpStatusCode.OK, Plans));
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Build(stub).SubscribeAsync(User, "ghost", default));
        Assert.Equal(SubscriptionFailureKind.Invalid, ex.Kind);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Subscribe_ReturnsExistingLiveSubscriptionWithoutCreating()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("product_families") => (HttpStatusCode.OK, Plans),
            var p when p.Contains("lookup") => (HttpStatusCode.OK, """{"customer":{"id":7,"reference":"user-1"}}"""),
            var p when p.Contains("customers/7/subscriptions") => (HttpStatusCode.OK, "[" + SubJson(42, "pro", "active") + "]"),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        var view = await Build(stub).SubscribeAsync(User, "pro", default);
        Assert.Equal(42, view.SubscriptionId);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("POST"));
    }

    [Fact]
    public async Task Cancel_OfAnotherUsersSubscription_IsNotFound()
    {
        var stub = new Stub(r => r.RequestUri!.AbsolutePath switch
        {
            var p when p.Contains("lookup") => (HttpStatusCode.OK, """{"customer":{"id":7}}"""),
            var p when p.Contains("subscriptions/99") => (HttpStatusCode.OK, SubJson(99, "pro", "active", customerId: 8)),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => Build(stub).CancelAsync(User, 99, default));
        Assert.Equal(SubscriptionFailureKind.NotFound, ex.Kind);
        Assert.DoesNotContain(stub.Calls, c => c.StartsWith("DELETE"));
    }

    [Fact]
    public void Settings_ValidationNamesMissingKeysOnly()
    {
        var problems = new MaxioSettings { ApiKey = " " }.Validate();
        Assert.Contains(problems, p => p.Contains("Maxio:ApiKey"));
        Assert.Contains(problems, p => p.Contains("Maxio:ProductFamilyHandle"));
        Assert.Empty(new MaxioSettings { ApiKey = "a", Subdomain = "b", ProductFamilyHandle = "c" }.Validate());
    }
}
