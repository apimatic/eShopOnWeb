using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.Payments;

/// <summary>
/// An in-process stand-in for the PayPal REST API, plugged in as the SDK's HttpClient primary handler.
/// It keeps just enough state to behave like PayPal for this integration: orders, authorizations,
/// captures (with a fee breakdown), refunds, vault tokens and the transaction report — and it replays
/// the stored response for a repeated PayPal-Request-Id instead of acting twice.
/// </summary>
public sealed class FakePayPal : HttpMessageHandler
{
    public const string BaseUrl = "https://paypal.fake.test";
    public const string ChallengeCardNumber = "4000000000009999";

    private readonly object _gate = new();
    private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _replays = new();
    private readonly Dictionary<string, JsonObject> _orders = new();
    private readonly Dictionary<string, Auth> _auths = new();
    private readonly Dictionary<string, Capture> _captures = new();
    private readonly Dictionary<string, (string CustomerId, string Last4)> _tokens = new();
    private int _sequence;

    public FakePayPal(Func<DateTimeOffset> now) => Now = now;

    public Func<DateTimeOffset> Now { get; }

    public ConcurrentQueue<(HttpMethod Method, Uri Uri, string? RequestId)> Requests { get; } = new();

    /// <summary>Effects actually performed (replays excluded).</summary>
    public int OrdersCreated, Authorizations, Reauthorizations, Captures, Voids, Refunds, TokensCreated, TokensDeleted;

    /// <summary>When it returns true the request is processed (PayPal acts) and then the connection "drops".</summary>
    public Func<HttpRequestMessage, bool> DropConnectionAfterProcessing { get; set; } = _ => false;

    /// <summary>Extra latency on writes, to make concurrent requests overlap.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.Zero;

    public bool RejectReauthorize { get; set; }

    /// <summary>Rows returned by the transaction search (filtered by the requested window and paged).</summary>
    public List<JsonObject> Transactions { get; } = new();
    public List<(DateTimeOffset Start, DateTimeOffset End, int Page)> SearchCalls { get; } = new();
    public DateTimeOffset? LastRefreshed { get; set; }

    private sealed class Auth
    {
        public required string Id;
        public required string OrderId;
        public required decimal Amount;
        public required string Currency;
        public required DateTimeOffset Created;
        public string Status = "CREATED";
    }

    private sealed class Capture
    {
        public required string Id;
        public required decimal Amount;
        public required string Currency;
        public required DateTimeOffset Created;
        public decimal Refunded;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var requestId = request.Headers.TryGetValues("PayPal-Request-Id", out var ids) ? ids.FirstOrDefault() : null;
        Requests.Enqueue((request.Method, request.RequestUri!, requestId));

        if (request.Method != HttpMethod.Get && WriteDelay > TimeSpan.Zero && !request.RequestUri!.AbsolutePath.Contains("oauth2"))
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        (HttpStatusCode Status, string Body) result;
        lock (_gate)
        {
            var replayKey = requestId is null ? null : $"{request.Method} {request.RequestUri!.AbsolutePath} {requestId}";
            if (replayKey is not null && _replays.TryGetValue(replayKey, out var stored))
            {
                result = stored;
            }
            else
            {
                var isJson = request.Content?.Headers.ContentType?.MediaType == "application/json";
                result = Handle(request.Method, request.RequestUri!, isJson && !string.IsNullOrEmpty(body) ? JsonNode.Parse(body) : null);
                if (replayKey is not null && (int)result.Status < 300)
                {
                    _replays[replayKey] = result;
                }
            }
        }

        if (DropConnectionAfterProcessing(request))
        {
            throw new HttpRequestException("connection reset by peer (simulated)");
        }

        return new HttpResponseMessage(result.Status)
        {
            RequestMessage = request,
            Content = result.Status == HttpStatusCode.NoContent ? null : new StringContent(result.Body, Encoding.UTF8, "application/json"),
        };
    }

    private (HttpStatusCode, string) Handle(HttpMethod method, Uri uri, JsonNode? body)
    {
        var path = uri.AbsolutePath.TrimEnd('/');
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (method == HttpMethod.Post && path == "/v1/oauth2/token")
        {
            return Ok(new { access_token = "fake-token", token_type = "Bearer", expires_in = 32400 });
        }

        if (method == HttpMethod.Post && path == "/v2/checkout/orders")
        {
            return CreateOrder(body!);
        }

        if (segments is ["v2", "checkout", "orders", var orderId, "authorize"] && method == HttpMethod.Post)
        {
            return AuthorizeOrder(orderId);
        }

        if (segments is ["v2", "checkout", "orders", var getOrderId] && method == HttpMethod.Get)
        {
            return _orders.TryGetValue(getOrderId, out var order) ? Ok(OrderView(getOrderId, order)) : NotFound();
        }

        if (segments is ["v2", "payments", "authorizations", var authId, ..])
        {
            if (!_auths.TryGetValue(authId, out var auth))
            {
                return NotFound();
            }

            var action = segments.Length > 4 ? segments[4] : null;
            switch (action, method.Method)
            {
                case (null, "GET"):
                    return Ok(AuthJson(auth));
                case ("reauthorize", "POST"):
                    if (RejectReauthorize || auth.Status != "CREATED")
                    {
                        return Unprocessable("REAUTHORIZATION_NOT_ALLOWED");
                    }

                    Reauthorizations++;
                    var renewed = new Auth { Id = NextId("AUTH"), OrderId = auth.OrderId, Amount = auth.Amount, Currency = auth.Currency, Created = Now() };
                    _auths[renewed.Id] = renewed;
                    return (HttpStatusCode.Created, Serialize(AuthJson(renewed)));
                case ("capture", "POST"):
                    if (auth.Status != "CREATED")
                    {
                        return Unprocessable(auth.Status == "CAPTURED" ? "AUTHORIZATION_ALREADY_CAPTURED" : "AUTHORIZATION_VOIDED");
                    }

                    Captures++;
                    var value = decimal.Parse(body!["amount"]!["value"]!.GetValue<string>(), CultureInfo.InvariantCulture);
                    auth.Status = "CAPTURED";
                    var capture = new Capture { Id = NextId("CAP"), Amount = value, Currency = auth.Currency, Created = Now() };
                    _captures[capture.Id] = capture;
                    _orders[auth.OrderId]["captureId"] = capture.Id;
                    return (HttpStatusCode.Created, Serialize(CaptureJson(capture)));
                case ("void", "POST"):
                    if (auth.Status != "CREATED")
                    {
                        return Unprocessable("CANNOT_VOID");
                    }

                    Voids++;
                    auth.Status = "VOIDED";
                    return Ok(AuthJson(auth));
            }
        }

        if (segments is ["v2", "payments", "captures", var captureId, ..])
        {
            if (!_captures.TryGetValue(captureId, out var capture))
            {
                return NotFound();
            }

            if (segments.Length == 4 && method == HttpMethod.Get)
            {
                return Ok(CaptureJson(capture));
            }

            if (segments.Length == 5 && segments[4] == "refund" && method == HttpMethod.Post)
            {
                var value = decimal.Parse(body!["amount"]!["value"]!.GetValue<string>(), CultureInfo.InvariantCulture);
                if (value > capture.Amount - capture.Refunded)
                {
                    return Unprocessable("REFUND_AMOUNT_EXCEEDED");
                }

                Refunds++;
                capture.Refunded += value;
                return (HttpStatusCode.Created, Serialize(new
                {
                    id = NextId("REF"),
                    status = "COMPLETED",
                    amount = Money(value, capture.Currency),
                    create_time = Time(Now()),
                }));
            }
        }

        if (path == "/v3/vault/payment-tokens" && method == HttpMethod.Post)
        {
            TokensCreated++;
            var number = body!["payment_source"]!["card"]!["number"]!.GetValue<string>();
            var customerId = body["customer"]?["id"]?.GetValue<string>() ?? NextId("CUST");
            var tokenId = NextId("TOK");
            _tokens[tokenId] = (customerId, number[^4..]);
            return Ok(new
            {
                id = tokenId,
                customer = new { id = customerId },
                payment_source = new { card = new { last_digits = number[^4..], brand = "VISA", expiry = body["payment_source"]!["card"]!["expiry"]!.GetValue<string>() } },
            });
        }

        if (segments is ["v3", "vault", "payment-tokens", var tokenIdToUse])
        {
            if (!_tokens.ContainsKey(tokenIdToUse))
            {
                return (HttpStatusCode.NotFound, Serialize(new { name = "RESOURCE_NOT_FOUND", message = "not found", debug_id = "dbg-vault" }));
            }

            if (method == HttpMethod.Delete)
            {
                TokensDeleted++;
                _tokens.Remove(tokenIdToUse);
                return (HttpStatusCode.NoContent, string.Empty);
            }

            return Ok(new { id = tokenIdToUse, customer = new { id = _tokens[tokenIdToUse].CustomerId } });
        }

        if (path == "/v1/reporting/transactions" && method == HttpMethod.Get)
        {
            return Search(uri);
        }

        return (HttpStatusCode.NotFound, Serialize(new { name = "NOT_IMPLEMENTED_IN_FAKE", message = path, debug_id = "dbg-fake" }));
    }

    private (HttpStatusCode, string) CreateOrder(JsonNode body)
    {
        var unit = body["purchase_units"]![0]!;
        var card = body["payment_source"]?["card"];
        var vaultId = card?["vault_id"]?.GetValue<string>();
        string last4;
        if (vaultId is not null)
        {
            if (!_tokens.TryGetValue(vaultId, out var token))
            {
                return Unprocessable("INVALID_VAULT_ID");
            }

            last4 = token.Last4;
        }
        else
        {
            last4 = card!["number"]!.GetValue<string>()[^4..];
        }

        OrdersCreated++;
        var id = NextId("ORD");
        var order = new JsonObject
        {
            ["amount"] = unit["amount"]!.DeepClone(),
            ["invoice_id"] = unit["invoice_id"]?.GetValue<string>(),
            ["custom_id"] = unit["custom_id"]?.GetValue<string>(),
            ["last4"] = last4,
            ["status"] = card?["number"]?.GetValue<string>() == ChallengeCardNumber ? "PAYER_ACTION_REQUIRED" : "CREATED",
        };
        _orders[id] = order;
        return (HttpStatusCode.Created, Serialize(OrderView(id, order)));
    }

    private (HttpStatusCode, string) AuthorizeOrder(string orderId)
    {
        if (!_orders.TryGetValue(orderId, out var order))
        {
            return NotFound();
        }

        if (order["authId"] is not null)
        {
            return Unprocessable("ORDER_ALREADY_AUTHORIZED");
        }

        Authorizations++;
        var auth = new Auth
        {
            Id = NextId("AUTH"),
            OrderId = orderId,
            Amount = decimal.Parse(order["amount"]!["value"]!.GetValue<string>(), CultureInfo.InvariantCulture),
            Currency = order["amount"]!["currency_code"]!.GetValue<string>(),
            Created = Now(),
        };
        _auths[auth.Id] = auth;
        order["authId"] = auth.Id;
        order["status"] = "COMPLETED";
        return (HttpStatusCode.Created, Serialize(OrderView(orderId, order)));
    }

    private object OrderView(string id, JsonObject order)
    {
        var authId = order["authId"]?.GetValue<string>();
        var captureId = order["captureId"]?.GetValue<string>();
        return new
        {
            id,
            status = order["status"]!.GetValue<string>(),
            intent = "AUTHORIZE",
            payment_source = new { card = new { last_digits = order["last4"]!.GetValue<string>(), brand = "VISA" } },
            purchase_units = new[]
            {
                new
                {
                    amount = order["amount"]!.DeepClone(),
                    invoice_id = order["invoice_id"]?.GetValue<string>(),
                    payments = authId is null
                        ? null
                        : new
                        {
                            authorizations = new[] { AuthJson(_auths[authId]) },
                            captures = captureId is null ? null : new[] { CaptureJson(_captures[captureId]) },
                        },
                },
            },
        };
    }

    private (HttpStatusCode, string) Search(Uri uri)
    {
        var query = HttpUtility.ParseQueryString(uri.Query);
        var start = DateTimeOffset.Parse(query["start_date"]!, CultureInfo.InvariantCulture);
        var end = DateTimeOffset.Parse(query["end_date"]!, CultureInfo.InvariantCulture);
        var page = int.Parse(query["page"] ?? "1", CultureInfo.InvariantCulture);
        var pageSize = int.Parse(query["page_size"] ?? "100", CultureInfo.InvariantCulture);
        SearchCalls.Add((start, end, page));
        if (end - start > TimeSpan.FromDays(31))
        {
            return (HttpStatusCode.BadRequest, Serialize(new { name = "INVALID_REQUEST", message = "range too long", debug_id = "dbg-search" }));
        }

        var inWindow = Transactions
            .Where(t =>
            {
                var at = DateTimeOffset.Parse(t["transaction_initiation_date"]!.GetValue<string>(), CultureInfo.InvariantCulture);
                return at >= start && at <= end;
            })
            .ToList();
        var totalPages = Math.Max(1, (int)Math.Ceiling(inWindow.Count / (double)pageSize));
        return Ok(new
        {
            transaction_details = inWindow.Skip((page - 1) * pageSize).Take(pageSize).Select(t => new { transaction_info = t.DeepClone() }).ToList(),
            page,
            total_items = inWindow.Count,
            total_pages = totalPages,
            last_refreshed_datetime = LastRefreshed is null ? null : Time(LastRefreshed.Value),
        });
    }

    public static JsonObject Transaction(string id, DateTimeOffset at, decimal amount, string? invoiceId = null, string eventCode = "T0006") => new()
    {
        ["transaction_id"] = id,
        ["transaction_event_code"] = eventCode,
        ["transaction_initiation_date"] = Time(at),
        ["transaction_amount"] = new JsonObject { ["currency_code"] = "USD", ["value"] = amount.ToString("0.00", CultureInfo.InvariantCulture) },
        ["transaction_status"] = "S",
        ["invoice_id"] = invoiceId,
    };

    private static object AuthJson(Auth auth) => new
    {
        id = auth.Id,
        status = auth.Status,
        amount = Money(auth.Amount, auth.Currency),
        create_time = Time(auth.Created),
        expiration_time = Time(auth.Created.AddDays(29)),
    };

    private static object CaptureJson(Capture capture)
    {
        var fee = Math.Round(capture.Amount * 0.0349m + 0.49m, 2);
        return new
        {
            id = capture.Id,
            status = capture.Refunded == 0 ? "COMPLETED" : capture.Refunded < capture.Amount ? "PARTIALLY_REFUNDED" : "REFUNDED",
            amount = Money(capture.Amount, capture.Currency),
            final_capture = true,
            seller_receivable_breakdown = new
            {
                gross_amount = Money(capture.Amount, capture.Currency),
                paypal_fee = Money(fee, capture.Currency),
                net_amount = Money(capture.Amount - fee, capture.Currency),
            },
            create_time = Time(capture.Created),
        };
    }

    private static object Money(decimal value, string currency) => new { currency_code = currency, value = value.ToString("0.00", CultureInfo.InvariantCulture) };

    private static string Time(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // Unique across fake instances: test hosts in one process share the in-memory eShop database.
    private readonly string _instance = Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();

    private string NextId(string prefix) => $"{prefix}{_instance}{Interlocked.Increment(ref _sequence):D6}";

    private static (HttpStatusCode, string) Ok(object value) => (HttpStatusCode.OK, Serialize(value));

    private static (HttpStatusCode, string) NotFound() =>
        (HttpStatusCode.NotFound, Serialize(new { name = "RESOURCE_NOT_FOUND", message = "The specified resource does not exist.", debug_id = "dbg-404", details = new[] { new { issue = "INVALID_RESOURCE_ID" } } }));

    private static (HttpStatusCode, string) Unprocessable(string issue) =>
        (HttpStatusCode.UnprocessableEntity, Serialize(new { name = "UNPROCESSABLE_ENTITY", message = "The requested action could not be performed.", debug_id = "dbg-422", details = new[] { new { issue, description = issue.ToLowerInvariant().Replace('_', ' ') } } }));

    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    private static string Serialize(object value) => JsonSerializer.Serialize(value, Json);
}
