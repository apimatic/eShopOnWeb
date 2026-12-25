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

// Only the HTTP transport is replaced. Requests, error parsing and retries go through the real SDK.
internal sealed class BillingStub : HttpMessageHandler
{
    public ConcurrentQueue<(string Path, string? Body)> Calls { get; } = new();
    public string? DropAfterCommit { get; set; }
    public bool HideEnrollment { get; set; }
    public bool RejectEnrollment { get; set; }
    public bool FullPages { get; set; }
    public bool UnendingPages { get; set; }
    public string State { get; set; } = "active";
    public HttpStatusCode? ProductError { get; set; }
    public bool BrokenLookup { get; set; }
    private string? _owner;
    private readonly ConcurrentDictionary<string, string> _enrollments = new();
    public int CustomerWrites => Calls.Count(c => c.Path == "/customers.json");
    public int SubscriptionWrites => Calls.Count(c => c.Path == "/subscriptions.json");

    private static object Product(string handle, string family = "test-family", bool archived = false) => new
    {
        product = new
        {
            name = "Monthly", handle, price_in_cents = 3210, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = false,
            archived_at = archived ? "2025-01-01T00:00:00Z" : null
        }
    };

    private object Customer => new { id = 734, reference = _owner };
    private object Enrollment(string reference, string plan) => new
    {
        subscription = new
        {
            id = plan == "gold" ? 93 : 94, reference, state = State, customer = Customer,
            product_price_in_cents = 2999, currency = "EUR", product = new { handle = plan, name = "Monthly", price_in_cents = 3210 },
            next_assessment_at = "2030-02-01T05:00:00+02:00", current_period_ends_at = "2030-02-02T05:00:00+02:00"
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        var auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("synthetic-test-key:x"));
        if (uri.Host != "billing.invalid" || !uri.AbsolutePath.StartsWith("/prefix/", StringComparison.Ordinal) ||
            request.Headers.Authorization?.ToString() != auth) throw new InvalidOperationException("Incorrect SDK configuration");
        var path = uri.AbsolutePath["/prefix".Length..];
        var query = QueryHelpers.ParseQuery(uri.Query);
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
        Calls.Enqueue((path, body));
        HttpResponseMessage Reply(object value, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { RequestMessage = request, Content = JsonContent.Create(value) };
        HttpResponseMessage Miss() => Reply(new { }, HttpStatusCode.NotFound);
        if (request.Method == HttpMethod.Get)
        {
            var reference = query.TryGetValue("reference", out var value) ? value.ToString() : "";
            switch (path)
            {
                case "/products.json":
                    if (ProductError.HasValue) return Reply(new { error = "private diagnostic" }, ProductError.Value);
                    if (UnendingPages || (FullPages && query["page"] == "1"))
                        return Reply(Enumerable.Repeat(Product("ignored", "foreign"), 200));
                    return Reply(new[] { Product("gold"), Product("silver"), Product("other", "foreign"), Product("old", archived: true) });
                case "/customers/lookup.json":
                    if (BrokenLookup) return Reply(new { missing = "customer" });
                    return reference == _owner ? Reply(new { customer = Customer }) : Miss();
                case "/subscriptions/lookup.json":
                    return !HideEnrollment && _enrollments.TryGetValue(reference, out var handle) ? Reply(Enrollment(reference, handle)) : Miss();
                case "/customers/734/subscriptions.json":
                    return Reply(_enrollments.Select(pair => Enrollment(pair.Key, pair.Value)));
            }
        }
        if (request.Method == HttpMethod.Post && body != null)
        {
            using var doc = JsonDocument.Parse(body);
            await Task.Delay(30, ct); // expose overlapping requests
            if (path == "/customers.json")
            {
                _owner = doc.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                if (DropAfterCommit == path) throw new HttpRequestException("connection reset");
                return Reply(new { customer = Customer }, HttpStatusCode.Created);
            }
            if (path == "/subscriptions.json")
            {
                if (RejectEnrollment) return Reply(new { errors = "private diagnostic" }, HttpStatusCode.UnprocessableEntity);
                var sub = doc.RootElement.GetProperty("subscription");
                var reference = sub.GetProperty("reference").GetString()!;
                var plan = sub.GetProperty("product_handle").GetString()!;
                _enrollments[reference] = plan;
                if (DropAfterCommit == path) throw new HttpRequestException("connection reset");
                return Reply(Enrollment(reference, plan), HttpStatusCode.Created);
            }
        }
        throw new InvalidOperationException("Unexpected billing request");
    }
}
