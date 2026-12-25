using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioBillingAdapterTests
{
    private sealed class Stub(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int Sends;
        public Uri? Url;
        public string? Authorization;
        public string? Body;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Sends);
            Url = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return await respond(request);
        }
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private static ServiceProvider Services(Stub stub)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "fixture-key",
            ["Maxio:Subdomain"] = "fixture",
            ["Maxio:ProductFamilyHandle"] = "family",
            ["Maxio:BaseUrl"] = "https://stub.invalid/proxy"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(config);
        services.AddHttpClient(MaxioBillingRegistration.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
        return services.BuildServiceProvider();
    }

    [TestMethod]
    public async Task CreatesCustomerWithOverrideBasicAuthenticationAndBody()
    {
        var stub = new Stub(_ => Task.FromResult(Response(HttpStatusCode.Created, "{\"customer\":{\"id\":42,\"reference\":\"opaque\"}}")));
        using var services = Services(stub);
        var result = await services.GetRequiredService<IMaxioBilling>().CreateCustomerAsync("First", "Last", "a@example.invalid", "opaque", default);
        Assert.AreEqual(42, result.Id);
        Assert.AreEqual("stub.invalid", stub.Url!.Host);
        StringAssert.StartsWith(stub.Url.AbsolutePath, "/proxy/");
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("fixture-key:x")), stub.Authorization);
        using var body = JsonDocument.Parse(stub.Body!);
        Assert.AreEqual("First", body.RootElement.GetProperty("customer").GetProperty("first_name").GetString());
        Assert.AreEqual("opaque", body.RootElement.GetProperty("customer").GetProperty("reference").GetString());
        Assert.AreEqual(1, stub.Sends);
    }

    [TestMethod]
    public async Task SubscriptionNotFoundIsNotAnInvalidSuccess()
    {
        var stub = new Stub(_ => Task.FromResult(Response(HttpStatusCode.NotFound, "")));
        using var services = Services(stub);
        Assert.IsNull(await services.GetRequiredService<IMaxioBilling>().FindSubscriptionAsync("opaque", default));
        var customer = await Assert.ThrowsExceptionAsync<BillingProviderException>(() => services.GetRequiredService<IMaxioBilling>().FindCustomerAsync("opaque", default));
        Assert.AreEqual(404, customer.StatusCode);
        Assert.IsFalse(customer.OutcomeUnknown);
    }

    [TestMethod]
    public async Task InvalidSuccessIsUnknownForWriteAndFailsLookup()
    {
        var stub = new Stub(_ => Task.FromResult(Response(HttpStatusCode.OK, "{}")));
        using var services = Services(stub);
        var billing = services.GetRequiredService<IMaxioBilling>();
        var write = await Assert.ThrowsExceptionAsync<BillingProviderException>(() => billing.CreateSubscriptionAsync(42, "product", "opaque", true, default));
        Assert.AreEqual(200, write.StatusCode);
        Assert.IsTrue(write.OutcomeUnknown);
        var read = await Assert.ThrowsExceptionAsync<BillingProviderException>(() => billing.FindSubscriptionAsync("opaque", default));
        Assert.AreEqual(200, read.StatusCode);
        Assert.IsFalse(read.OutcomeUnknown);
    }

    [TestMethod]
    public async Task RejectedAndDroppedWritesAreNeverResent()
    {
        var rejected = new Stub(_ => Task.FromResult(Response(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"rejected\"]}")));
        using var services = Services(rejected);
        var billing = services.GetRequiredService<IMaxioBilling>();
        var refusal = await Assert.ThrowsExceptionAsync<BillingProviderException>(() => billing.CreateSubscriptionAsync(42, "product", "opaque", true, default));
        Assert.AreEqual(422, refusal.StatusCode);
        Assert.IsFalse(refusal.OutcomeUnknown);
        Assert.AreEqual(1, rejected.Sends);

        var dropped = new Stub(_ => throw new HttpRequestException("dropped"));
        using var services2 = Services(dropped);
        var unknown = await Assert.ThrowsExceptionAsync<BillingProviderException>(() => services2.GetRequiredService<IMaxioBilling>().CreateSubscriptionAsync(42, "product", "opaque", true, default));
        Assert.IsTrue(unknown.OutcomeUnknown);
        Assert.AreEqual(1, dropped.Sends);
    }

    [TestMethod]
    public async Task PlanPageRetainsUnknownWireEnum()
    {
        var stub = new Stub(_ => Task.FromResult(Response(HttpStatusCode.OK, "[{\"product\":{\"handle\":\"p\",\"interval_unit\":\"fortnight\"}}]")));
        using var services = Services(stub);
        var page = await services.GetRequiredService<IMaxioBilling>().ListPlansAsync(1, default);
        Assert.AreEqual("fortnight", page.Items[0].IntervalUnit);
        Assert.IsFalse(page.HasMore);
        StringAssert.Contains(stub.Url!.Query, "per_page=200");
    }

    [TestMethod]
    public async Task FullPageSignalsContinuationAndChecksOwnership()
    {
        var json = "[" + string.Join(",", Enumerable.Range(1, 200).Select(i => $"{{\"subscription\":{{\"id\":{i},\"customer\":{{\"id\":42}},\"state\":\"future_state\"}}}}")) + "]";
        var stub = new Stub(_ => Task.FromResult(Response(HttpStatusCode.OK, json)));
        using var services = Services(stub);
        var page = await services.GetRequiredService<IMaxioBilling>().ListSubscriptionsAsync(42, 2, default);
        Assert.AreEqual(200, page.Items.Count);
        Assert.IsTrue(page.HasMore);
        Assert.AreEqual("future_state", page.Items[0].State);
        StringAssert.Contains(stub.Url!.Query, "page=2");
    }

    [TestMethod]
    public async Task ServiceUnavailableIsUnknownAndNotRetried()
    {
        var stub = new Stub(_ => Task.FromResult(Response(HttpStatusCode.ServiceUnavailable, "{}")));
        using var services = Services(stub);
        var error = await Assert.ThrowsExceptionAsync<BillingProviderException>(() => services.GetRequiredService<IMaxioBilling>().CreateSubscriptionAsync(42, "product", "opaque", true, default));
        Assert.AreEqual(503, error.StatusCode);
        Assert.IsTrue(error.OutcomeUnknown);
        Assert.AreEqual(1, stub.Sends);
    }

    [TestMethod]
    public async Task SubscriptionCreateSerializesTheSpecifiedIdentity()
    {
        var stub = new Stub(_ => Task.FromResult(Response(HttpStatusCode.Created, "{\"subscription\":{\"id\":10,\"reference\":\"opaque\",\"customer\":{\"id\":42},\"product\":{\"handle\":\"product\"}}}")));
        using var services = Services(stub);
        var result = await services.GetRequiredService<IMaxioBilling>().CreateSubscriptionAsync(42, "product", "opaque", true, default);
        Assert.AreEqual(10, result.Id);
        using var body = JsonDocument.Parse(stub.Body!);
        var subscription = body.RootElement.GetProperty("subscription");
        Assert.AreEqual(42, subscription.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("product", subscription.GetProperty("product_handle").GetString());
        Assert.AreEqual("opaque", subscription.GetProperty("reference").GetString());
        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
    }

    [TestMethod]
    public async Task LegacySiteUsesInvoiceCollection()
    {
        var stub = new Stub(_ => Task.FromResult(Response(HttpStatusCode.Created, "{\"subscription\":{\"id\":10,\"reference\":\"opaque\",\"customer\":{\"id\":42},\"product\":{\"handle\":\"product\"}}}")));
        using var services = Services(stub);
        await services.GetRequiredService<IMaxioBilling>().CreateSubscriptionAsync(42, "product", "opaque", false, default);
        using var body = JsonDocument.Parse(stub.Body!);
        Assert.AreEqual("invoice", body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
    }

    [TestMethod]
    public async Task SiteArchitectureAndSandboxFlagAreReadFromSite()
    {
        var stub = new Stub(_ => Task.FromResult(Response(HttpStatusCode.OK, "{\"site\":{\"relationship_invoicing_enabled\":true,\"test\":true}}")));
        using var services = Services(stub);
        var site = await services.GetRequiredService<IMaxioBilling>().GetSiteAsync(default);
        Assert.AreEqual(true, site.RelationshipInvoicingEnabled);
        Assert.AreEqual(true, site.Test);
    }

    [TestMethod]
    public void MissingKeyFailsSettingsValidation()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:Subdomain"] = "fixture", ["Maxio:ProductFamilyHandle"] = "family"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(configuration);
        using var provider = services.BuildServiceProvider();
        Assert.ThrowsException<OptionsValidationException>(() => _ = provider.GetRequiredService<IOptions<MaxioBillingSettings>>().Value);
    }
}
