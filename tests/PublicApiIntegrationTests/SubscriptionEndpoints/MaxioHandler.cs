using System;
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

// An isolated Maxio site for each test. Unique references are enforced even for concurrent requests.
internal sealed class MaxioHandler : HttpMessageHandler
{
    private readonly object _sync = new();
    private string? _customer;
    private string? _subscription;

    public bool SimulateRace { get; set; }
    public bool WrongOwner { get; set; }
    public bool RejectEnrollment { get; set; }
    public HttpStatusCode? Failure { get; set; }
    public int CustomerPosts { get; private set; }
    public int SubscriptionPosts { get; private set; }
    public int SubscriptionReads { get; private set; }
    public string State { get; set; } = "active";
    public string? Email { get; private set; }

    private static object Product(string handle, bool requiresCard = false, string? archived = null,
        string family = "membership") => new
    {
        handle, name = "Club", price_in_cents = 1234, interval = 3, interval_unit = "month",
        product_family = new { handle = family }, require_credit_card = requiresCard, archived_at = archived
    };

    private object Customer => new { id = 91, reference = _customer };

    private object Subscription => new
    {
        subscription = new
        {
            id = 72, reference = _subscription, product = Product("club"), state = State,
            customer = WrongOwner ? new { id = 123, reference = "wrong" } : Customer,
            product_price_in_cents = 1100, currency = "CAD",
            next_assessment_at = SimulateRace && SubscriptionReads < 2 ? null : "2030-03-10T12:00:00-04:00"
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (!uri.AbsoluteUri.StartsWith("https://billing.invalid/gateway/", StringComparison.Ordinal) ||
            request.Headers.Authorization?.ToString() != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")) ||
            !request.Headers.Accept.Any(a => a.MediaType == "application/json"))
            return Error(HttpStatusCode.BadRequest);

        if (Failure.HasValue)
            return Error(Failure.Value);

        var body = request.Content == null ? default : await request.Content.ReadFromJsonAsync<JsonElement>(ct);
        lock (_sync)
        {
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/gateway/site.json"):
                    return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
                case ("GET", "/gateway/product_families/handle:membership/products.json"):
                    if (QueryHelpers.ParseQuery(uri.Query)["page"] == "1")
                        return Json(Enumerable.Repeat(new { product = Product("card", true) }, 200));

                    return Json(new[]
                    {
                        new { product = Product("club") },
                        new { product = Product("archived", archived: "2025-04-09T13:00:00Z") },
                        new { product = Product("foreign", family: "other") }
                    });
                case ("GET", "/gateway/customers/lookup.json"):
                    return _customer != null && QueryHelpers.ParseQuery(uri.Query)["reference"] == _customer
                        ? Json(new { customer = Customer }) : Error(HttpStatusCode.NotFound);
                case ("POST", "/gateway/customers.json"):
                    CustomerPosts++;
                    if (_customer != null)
                        return Error(HttpStatusCode.UnprocessableEntity);

                    var customer = body.GetProperty("customer");
                    _customer = customer.GetProperty("reference").GetString();
                    Email = customer.GetProperty("email").GetString();
                    return SimulateRace ? Error(HttpStatusCode.UnprocessableEntity) : Json(new { customer = Customer });
                case ("GET", "/gateway/customers/91/subscriptions.json"):
                    return Json(_subscription == null ? Array.Empty<object>() : new[] { Subscription });
                case ("POST", "/gateway/subscriptions.json"):
                    SubscriptionPosts++;
                    var subscription = body.GetProperty("subscription");
                    if (_subscription != null || RejectEnrollment ||
                        subscription.GetProperty("customer_id").GetInt32() != 91 ||
                        subscription.GetProperty("product_handle").GetString() != "club" ||
                        subscription.GetProperty("payment_collection_method").GetString() != "remittance")
                        return Error(HttpStatusCode.UnprocessableEntity);

                    _subscription = subscription.GetProperty("reference").GetString();
                    if (SimulateRace)
                    {
                        State = "pending";
                        return Error(HttpStatusCode.UnprocessableEntity);
                    }
                    return Json(Subscription);
                case ("GET", "/gateway/subscriptions/72.json"):
                    SubscriptionReads++;
                    State = "active";
                    return Json(Subscription);
                default:
                    return Error(HttpStatusCode.BadRequest);
            }
        }
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    private static HttpResponseMessage Error(HttpStatusCode status) =>
        new(status) { Content = new StringContent("private response from billing") };
}
