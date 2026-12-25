using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class BillingStub : HttpMessageHandler
{
    public int Customers;
    public int Subscriptions;
    public bool DropCustomer;
    public bool DropSubscription;
    public bool Invisible;
    public bool RepeatPage;
    public bool MalformedProduct;
    public bool Reject;
    public bool MalformedSuccess;
    public bool MalformedRefusal;
    public bool WrongOwner;
    public string State = "active";
    public ConcurrentQueue<Uri> Requests { get; } = new();
    public JsonElement CustomerBody;
    public JsonElement SubscriptionBody;
    private string? _customer;
    private string? _subscription;

    private static object Product(int id = 42, string family = "test-family", string handle = "gold") => new
    {
        id, handle, name = "Gold", product_family = new { handle = family }, price_in_cents = 4700,
        interval = 2, interval_unit = "month", require_credit_card = false
    };

    private object Customer => new { id = 83, reference = _customer };
    private object Subscription => new
    {
        subscription = new
        {
            id = 98, reference = _subscription, product = Product(), currency = "CAD",
            state = State, product_price_in_cents = 4400, next_assessment_at = "2030-05-01T00:00:00Z",
            customer = WrongOwner ? new { id = 99, reference = "another-user" } : Customer
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue(uri);
        var query = QueryHelpers.ParseQuery(uri.Query);
        var reference = query.TryGetValue("reference", out var value) ? value.ToString() : "";
        HttpResponseMessage Reply(object body, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = JsonContent.Create(body), RequestMessage = request };
        HttpResponseMessage Miss() => Reply(new { }, HttpStatusCode.NotFound);

        if (request.Headers.Authorization?.Scheme != "Basic" || uri.Host != "billing.invalid")
            return Reply(new { }, HttpStatusCode.Unauthorized);
        switch (uri.AbsolutePath)
        {
            case "/gateway/site.json":
                return Reply(new { site = new { test = true, id = 17, currency = "CAD", relationship_invoicing_enabled = true } });
            case "/gateway/products.json":
                if (MalformedProduct) return Reply(new[] { new { bogus = "private details" } });
                if (query["page"] == "1") return Reply(new[] { new { product = Product(41, "foreign", "hidden") } });
                if (query["page"] == "2" || RepeatPage) return Reply(new[] { new { product = Product() } });
                return Reply(Array.Empty<object>());
            case "/gateway/customers/lookup.json":
                return _customer == reference ? Reply(new { customer = Customer }) : Miss();
            case "/gateway/customers.json":
                Interlocked.Increment(ref Customers);
                CustomerBody = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                await Task.Delay(50, ct);
                _customer = CustomerBody.GetProperty("reference").GetString();
                if (DropCustomer) throw new HttpRequestException("dropped after commit");
                return Reply(new { customer = Customer }, HttpStatusCode.Created);
            case "/gateway/subscriptions/lookup.json":
                return !Invisible && _subscription == reference ? Reply(Subscription) : Miss();
            case "/gateway/customers/83/subscriptions.json":
                return Reply(_subscription == null || Invisible ? Array.Empty<object>() : new[] { Subscription });
            case "/gateway/subscriptions.json":
                Interlocked.Increment(ref Subscriptions);
                SubscriptionBody = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                if (MalformedRefusal) return Reply(new { unexpected = true }, HttpStatusCode.UnprocessableEntity);
                if (Reject) return Reply(new { errors = new[] { "private details" } }, HttpStatusCode.UnprocessableEntity);
                await Task.Delay(50, ct);
                _subscription = SubscriptionBody.GetProperty("reference").GetString();
                if (DropSubscription) throw new HttpRequestException("dropped after commit");
                if (MalformedSuccess) return Reply(new { subscription = "invalid" }, HttpStatusCode.Created);
                return Reply(Subscription, HttpStatusCode.Created);
            default: return Reply(new { }, HttpStatusCode.BadRequest);
        }
    }
}
