using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// A stateful transport, not a mock of our service. The real SDK must serialize and
// deserialize every request, including those whose connection drops after commit.
internal sealed class BillingStub : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, string> _enrollments = new();
    private string? _customer;
    public int CustomerPosts;
    public int SubscriptionPosts;
    public int Requests;
    public int ProductPages;
    public string? Email;
    public string? Fault;
    public bool HideSubscriptions;
    public bool FullFirstPage;
    public string State = "active";
    public string? NextDate = "2031-03-01T00:00:00Z";
    public readonly TaskCompletionSource WriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static object Product(string handle, string family = "fixture-family", string? archived = null) => new
    {
        handle, name = $"Plan {handle}", price_in_cents = 1234, interval = 2, interval_unit = "month",
        product_family = new { handle = family }, archived_at = archived, require_credit_card = false
    };

    private object Subscription(string handle, string reference) => new
    {
        subscription = new
        {
            id = handle == "first" ? 21 : 22, reference, state = State, next_assessment_at = NextDate,
            product = Product(handle), currency = "USD", customer = new { id = 17, reference = _customer }
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Requests);
        var uri = request.RequestUri!;
        if (uri.Host != "billing.invalid" || !ct.CanBeCanceled || request.Headers.Authorization?.ToString() !=
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")))
            throw new InvalidOperationException("Invalid billing host, authorization or cancellation.");
        var query = QueryHelpers.ParseQuery(uri.Query);
        var body = request.Content == null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(ct);
        switch (request.Method.Method, uri.AbsolutePath)
        {
            case ("GET", "/mock/products.json"):
                Interlocked.Increment(ref ProductPages);
                if (Fault == "auth") return new(HttpStatusCode.Unauthorized) { Content = new StringContent("private body") };
                if (Fault == "bad-page") return Json(new[] { new { unexpected = 1 } });
                if (query["per_page"] != "200" || !bool.TryParse(query["include_archived"], out var archived) || archived)
                    throw new InvalidOperationException("Unexpected product filters");
                var foreign = new { product = Product("foreign", "another-family") };
                if (FullFirstPage && query["page"] == "1") return Json(Enumerable.Repeat(foreign, 200));
                return Json(new[] { foreign, new { product = Product("old", archived: "2030-03-01T00:00:00Z") },
                    new { product = Product("first") }, new { product = Product("second") } });
            case ("GET", "/mock/customers/lookup.json"):
                if (Fault == "bad-lookup") return Json(new { customer = new { id = 17, reference = "someone-else" } });
                return _customer == null || _customer != query["reference"] ? new(HttpStatusCode.NotFound)
                    : Json(new { customer = new { id = 17, reference = _customer } });
            case ("POST", "/mock/customers.json"):
                Interlocked.Increment(ref CustomerPosts);
                if (Fault == "wait-customer") await PauseAsync(ct);
                var customer = body.GetProperty("customer");
                Email = customer.GetProperty("email").GetString();
                _customer = customer.GetProperty("reference").GetString();
                if (Fault == "lost-customer") throw new HttpRequestException();
                return Json(new { customer = new { id = 17, reference = _customer } });
            case ("GET", "/mock/customers/17/subscriptions.json"):
                return Json(HideSubscriptions ? Array.Empty<object>() : _enrollments.Select(s => Subscription(s.Key, s.Value)).ToArray());
            case ("POST", "/mock/subscriptions.json"):
                Interlocked.Increment(ref SubscriptionPosts);
                if (Fault == "wait-subscription") await PauseAsync(ct);
                if (Fault == "rejected") return Json(new { errors = new[] { "private body" } }, HttpStatusCode.UnprocessableEntity);
                var enrollment = body.GetProperty("subscription");
                if (enrollment.GetProperty("customer_id").GetInt32() != 17 ||
                    enrollment.GetProperty("payment_collection_method").GetString() != "remittance")
                    throw new InvalidOperationException("Wrong customer or payment method");
                var handle = enrollment.GetProperty("product_handle").GetString()!;
                var reference = enrollment.GetProperty("reference").GetString()!;
                _enrollments[handle] = reference;
                if (Fault == "pending")
                    return Json(new { subscription = new { id = 21, state = "pending", product = Product(handle), customer = new { id = 17 } } });
                if (Fault == "committed-503") return new(HttpStatusCode.ServiceUnavailable);
                if (Fault == "lost-subscription") throw new HttpRequestException();
                if (Fault == "bad-success") return Json(new { subscription = "malformed" });
                return Json(Subscription(handle, reference));
            default: throw new InvalidOperationException("Unexpected billing request");
        }
    }

    private async Task PauseAsync(CancellationToken ct)
    {
        WriteStarted.TrySetResult();
        await Release.Task.WaitAsync(ct);
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };
}
