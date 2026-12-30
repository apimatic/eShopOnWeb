using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// A stateful stand-in at the SDK transport boundary. Commit before dropping a response.
internal sealed class BillingHandler : HttpMessageHandler
{
    public int CustomerWrites;
    public int SubscriptionWrites;
    public int CatalogReads;
    public bool DropCustomerResponse;
    public bool DropSubscriptionResponse;
    public bool RejectSubscription;
    public bool InvalidCatalog;
    public bool RetryCatalog;
    public bool MultiplePages;
    public bool WrongOwner;
    public bool MissingWrite;
    public string State = "active";
    public string? CustomerEmail;
    public string? ProductHandle;
    public string? LastCatalogUrl;
    public TaskCompletionSource? PauseCustomer;
    public TaskCompletionSource? PauseSubscription;
    public TaskCompletionSource CustomerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource SubscriptionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string? _customer;
    private string? _subscription;

    private static object Plan(string handle, string family = "test-family", DateTimeOffset? archived = null) =>
        new
        {
            handle, name = "Test plan", price_in_cents = 1234, interval = 3, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived
        };

    private object Customer => new { customer = new { id = 13, reference = _customer } };
    private object Enrollment => new
    {
        subscription = new
        {
            id = 56, reference = _subscription, customer = new { id = WrongOwner ? 14 : 13 },
            product = Plan(ProductHandle!), state = State, currency = "CAD",
            next_assessment_at = "2030-04-01T06:00:00+00:00"
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        var query = QueryHelpers.ParseQuery(uri.Query);
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (request.Headers.Authorization?.Scheme != "Basic" || uri.Host != "billing.invalid")
            return new(HttpStatusCode.Unauthorized);

        switch (request.Method.Method, path)
        {
            case ("GET", "/proxy/product_families/handle:test-family/products.json"):
                LastCatalogUrl = uri.ToString();
                if (Interlocked.Increment(ref CatalogReads) == 1 && RetryCatalog)
                    return new(HttpStatusCode.ServiceUnavailable);
                if (InvalidCatalog)
                    return Json(new[] { new { unexpected = true } });
                if (MultiplePages && query["page"] == "1")
                    return Json(Enumerable.Range(1, 200).Select(n => new { product = Plan($"first-{n}") }));
                return Json(new[]
                {
                    new { product = Plan("quarterly") },
                    new { product = Plan("hidden", archived: DateTimeOffset.UtcNow) },
                    new { product = Plan("foreign", "another-family") }
                });

            case ("GET", "/proxy/customers/lookup.json"):
                return _customer != null && query["reference"] == _customer
                    ? Json(Customer) : new(HttpStatusCode.NotFound);

            case ("POST", "/proxy/customers.json"):
                Interlocked.Increment(ref CustomerWrites);
                CustomerStarted.TrySetResult();
                if (PauseCustomer != null)
                    await PauseCustomer.Task.WaitAsync(ct);
                var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                CustomerEmail = customer.GetProperty("email").GetString();
                _customer = customer.GetProperty("reference").GetString();
                if (DropCustomerResponse)
                    throw new HttpRequestException("lost response");
                return Json(Customer, HttpStatusCode.Created);

            case ("GET", "/proxy/customers/13/subscriptions.json"):
                return Json(_subscription == null ? Array.Empty<object>() : new[] { Enrollment });

            case ("POST", "/proxy/subscriptions.json"):
                Interlocked.Increment(ref SubscriptionWrites);
                SubscriptionStarted.TrySetResult();
                if (PauseSubscription != null)
                    await PauseSubscription.Task.WaitAsync(ct);
                var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                if (RejectSubscription || sub.GetProperty("customer_id").GetInt32() != 13)
                    return Json(new { errors = new[] { "private provider detail" } }, HttpStatusCode.UnprocessableEntity);
                if (MissingWrite)
                    return new(HttpStatusCode.ServiceUnavailable);
                ProductHandle = sub.GetProperty("product_handle").GetString();
                _subscription = sub.GetProperty("reference").GetString();
                if (DropSubscriptionResponse)
                    throw new HttpRequestException("lost response");
                return Json(Enrollment, HttpStatusCode.Created);
            default:
                return new(HttpStatusCode.BadRequest);
        }
    }

    private static HttpResponseMessage Json(object value, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = JsonContent.Create(value) };
}
