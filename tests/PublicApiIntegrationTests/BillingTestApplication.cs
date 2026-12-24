using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

// Exercise the generated client (including auth, URL construction and JSON), never a live site.
internal sealed class BillingTestApplication : WebApplicationFactory<Program>
{
    public BillingHandler Handler { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = Handler.Key,
            ["Maxio:Subdomain"] = "ignored",
            ["Maxio:ProductFamilyHandle"] = Handler.Family,
            ["Maxio:BaseUrl"] = "https://billing.invalid/gateway"
        }));
        builder.ConfigureServices(services =>
        {
            services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>()
                .UseInMemoryDatabase(Handler.Family).Options);
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Handler);
        });
    }
}

internal sealed class BillingHandler : HttpMessageHandler
{
    public string Key { get; } = Guid.NewGuid().ToString("N");
    public string Family { get; } = Guid.NewGuid().ToString("N");
    public string? CustomerRef { get; private set; }
    public string? SubscriptionRef { get; private set; }
    public string State { get; set; } = "active";
    public AssertFailedException? Failure;
    public int CustomerPosts;
    public int SubscriptionPosts;
    public int ProductReads;
    public string? DropResponse;
    public bool RejectSignup;
    public bool WrongOwner;
    public bool Hidden;
    public bool SecondPage;
    public bool RepeatPage;
    public bool Unavailable;
    public bool UnreadableWrite;
    public bool Malformed;
    public TaskCompletionSource? Hold;
    public TaskCompletionSource Dispatch { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private object Product(string handle, string? family = null, string? archived = null) => new
    {
        id = 71, handle, name = "Test Plan", price_in_cents = 1732, interval = 3, interval_unit = "month",
        product_family = new { handle = family ?? Family }, archived_at = archived,
        require_credit_card = false, require_shipping_address = false, require_billing_address = false
    };
    private object Customer => new { id = 17, reference = CustomerRef };
    private object Subscription => new
    {
        subscription = new
        {
            id = 42, state = State, currency = "CAD", reference = SubscriptionRef, product = Product("standard"),
            customer = WrongOwner ? new { id = 888 } : Customer, next_assessment_at = "2030-01-03T00:00:00+04:00"
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try { return await RespondAsync(request, ct); }
        catch (AssertFailedException e) { Failure = e; throw; }
    }

    private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Assert.AreEqual("billing.invalid", uri.Host);
        Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
        Assert.IsTrue(request.Headers.Authorization?.Parameter == Convert.ToBase64String(Encoding.UTF8.GetBytes(Key + ":x")));
        var query = QueryHelpers.ParseQuery(uri.Query);
        HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = JsonContent.Create(body), RequestMessage = request
        };
        var missing = new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
        switch (request.Method.Method, uri.AbsolutePath)
        {
            case ("GET", "/gateway/products.json"):
                Interlocked.Increment(ref ProductReads);
                if (Malformed) return Reply(new[] { new { unexpected = "private-data" } });
                if (RepeatPage || SecondPage && query["page"] == "1")
                    return Reply(Enumerable.Range(1, 200).Select(i => new { product = Product(i.ToString(), "other") }));
                return Reply(new[] { new { product = Product("standard") }, new { product = Product("foreign", "other") },
                    new { product = Product("retired", archived: "2020-01-01T00:00:00Z") } });
            case ("GET", "/gateway/customers/lookup.json"):
                return query["reference"] == CustomerRef && CustomerRef != null ? Reply(new { customer = Customer }) : missing;
            case ("POST", "/gateway/customers.json"):
                Interlocked.Increment(ref CustomerPosts);
                var person = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", person.GetProperty("email").GetString());
                CustomerRef = person.GetProperty("reference").GetString();
                if (DropResponse == "customer") throw new HttpRequestException("dropped");
                return Reply(new { customer = Customer });
            case ("GET", "/gateway/subscriptions/lookup.json"):
                return !Hidden && SubscriptionRef != null && query["reference"] == SubscriptionRef ? Reply(Subscription) : missing;
            case ("GET", "/gateway/customers/17/subscriptions.json"):
                return Reply(SubscriptionRef == null || Hidden ? Array.Empty<object>() : new[] { Subscription });
            case ("POST", "/gateway/subscriptions.json"):
                Interlocked.Increment(ref SubscriptionPosts);
                var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                Assert.AreEqual("standard", sub.GetProperty("product_handle").GetString());
                Assert.AreEqual(17, sub.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                Assert.IsFalse(sub.GetProperty("defer_signup").GetBoolean());
                Assert.IsFalse(sub.GetProperty("dunning_communication_delay_enabled").GetBoolean());
                Assert.AreEqual(6, sub.EnumerateObject().Count());
                Dispatch.TrySetResult();
                if (Hold != null) await Hold.Task.WaitAsync(ct);
                if (RejectSignup) return Reply(new { errors = new[] { "private-data" } }, HttpStatusCode.UnprocessableEntity);
                SubscriptionRef = sub.GetProperty("reference").GetString();
                if (DropResponse == "subscription") throw new HttpRequestException("dropped");
                if (UnreadableWrite) return Reply(new { subscription = "not an object" });
                if (Unavailable) return Reply(new { }, HttpStatusCode.ServiceUnavailable);
                return Reply(Subscription);
            default: throw new InvalidOperationException("Unexpected billing operation");
        }
    }
}
