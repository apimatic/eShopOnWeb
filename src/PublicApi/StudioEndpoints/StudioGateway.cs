using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// All Mindbody calls used by the studio endpoints. It stamps the site and staff
/// token on every request, pages lists, bounds each call, and turns provider
/// failures into <see cref="StudioException"/>.
/// </summary>
public sealed class StudioGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WriteBudget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MetadataCacheDuration = TimeSpan.FromMinutes(5);

    private readonly MindbodyPublicApiClient _client;
    private readonly StaffTokenProvider _tokens;
    private readonly StudioSettings _settings;
    private readonly IMemoryCache _cache;
    private readonly ILogger<StudioGateway> _logger;

    public StudioGateway(
        MindbodyPublicApiClient client,
        StaffTokenProvider tokens,
        IOptions<StudioSettings> settings,
        IMemoryCache cache,
        ILogger<StudioGateway> logger)
    {
        _client = client;
        _tokens = tokens;
        _settings = settings.Value;
        _cache = cache;
        _logger = logger;
    }

    public async Task<TimeZoneInfo> GetSiteTimeZoneAsync(CancellationToken cancellationToken)
    {
        var id = _settings.SiteId;
        if (_cache.TryGetValue<TimeZoneInfo>($"studio:tz:{id}", out var cached) && cached is not null)
        {
            return cached;
        }

        var request = new GetSitesOperationRequest
        {
            RequestLimit = PageSize,
            RequestOffset = 0
        };
        if (int.TryParse(id, out var siteId))
        {
            request = request with { RequestSiteIds = new[] { siteId } };
        }

        var response = await CallAsync(
            (_, token) => _client.SiteApi.GetSites(
                request with { Authorization = null! }, cancellationToken: token),
            ReadBudget, cancellationToken, withStaffToken: false);

        var zone = StudioTime.ResolveTimeZone(response.Sites?.FirstOrDefault()?.TimeZone);
        _cache.Set($"studio:tz:{id}", zone, MetadataCacheDuration);
        return zone;
    }

    public async Task<(IReadOnlyList<StudioClassDto> Items, bool Truncated)> GetClassesAsync(
        DateOnly from, DateOnly to, string? clientId, CancellationToken cancellationToken)
    {
        var timeZone = await GetSiteTimeZoneAsync(cancellationToken);
        var start = StudioTime.AtStartOfDay(from, timeZone);
        var end = StudioTime.AtEndOfDay(to, timeZone);
        var results = new List<StudioClassDto>();
        var truncated = false;
        var offset = 0;

        for (var page = 0; page < MaxPages; page++)
        {
            var request = new GetClassesOperationRequest
            {
                RequestStartDateTime = start,
                RequestEndDateTime = end,
                RequestHideCanceledClasses = true,
                RequestSchedulingWindow = true,
                RequestClientId = clientId,
                RequestLimit = PageSize,
                RequestOffset = offset
            };

            var response = await CallAsync(
                (authorization, token) => _client.ClassApi.GetClasses(
                    request with { SiteId = _settings.SiteId, Authorization = authorization },
                    cancellationToken: token),
                ReadBudget, cancellationToken);

            var classes = response.Classes ?? Array.Empty<Class>();
            foreach (var item in classes)
            {
                if (item.Id is null || item.Active == false || item.IsCanceled == true || item.IsAvailable == false)
                {
                    continue;
                }

                if (item.MaxCapacity is int max && item.TotalBooked is int booked && booked >= max)
                {
                    continue;
                }

                if (item.StartDateTime is null)
                {
                    continue;
                }

                var localStart = StudioTime.ToZone(item.StartDateTime.Value, timeZone);
                if (DateOnly.FromDateTime(localStart.DateTime) < from
                    || DateOnly.FromDateTime(localStart.DateTime) > to)
                {
                    continue;
                }

                var localEnd = StudioTime.ToZone(item.EndDateTime ?? item.StartDateTime.Value, timeZone);
                results.Add(new StudioClassDto
                {
                    Id = item.Id.Value,
                    Name = item.ClassDescription?.Name,
                    StartTime = localStart,
                    EndTime = localEnd,
                    LocationId = item.Location?.Id,
                    LocationName = item.Location?.Name,
                    StaffId = item.Staff?.Id,
                    StaffName = item.Staff?.DisplayName ?? item.Staff?.Name,
                    TotalBooked = item.TotalBooked,
                    MaxCapacity = item.MaxCapacity,
                    IsWaitlistAvailable = item.IsWaitlistAvailable,
                    IsEnrolled = item.IsEnrolled,
                    IsAvailable = item.IsAvailable
                });
            }

            var total = response.PaginationResponse?.TotalResults ?? offset + classes.Count;
            offset += classes.Count;
            if (classes.Count == 0 || offset >= total)
            {
                break;
            }

            if (page == MaxPages - 1)
            {
                truncated = true;
            }
        }

        return (results.OrderBy(item => item.StartTime).ToList(), truncated);
    }

    public async Task<StudioClassDto?> GetClassAsync(
        int classId, string? clientId, CancellationToken cancellationToken)
    {
        var timeZone = await GetSiteTimeZoneAsync(cancellationToken);
        var today = DateOnly.FromDateTime(StudioTime.ToZone(DateTimeOffset.UtcNow, timeZone).DateTime);
        var request = new GetClassesOperationRequest
        {
            RequestClassIds = new[] { classId },
            RequestStartDateTime = StudioTime.AtStartOfDay(today.AddDays(-1), timeZone),
            RequestEndDateTime = StudioTime.AtEndOfDay(today.AddDays(365), timeZone),
            RequestHideCanceledClasses = true,
            RequestSchedulingWindow = true,
            RequestClientId = clientId,
            RequestLimit = 1,
            RequestOffset = 0
        };

        var response = await CallAsync(
            (authorization, token) => _client.ClassApi.GetClasses(
                request with { SiteId = _settings.SiteId, Authorization = authorization },
                cancellationToken: token),
            ReadBudget, cancellationToken);

        var item = response.Classes?.FirstOrDefault();
        if (item?.Id is null || item.StartDateTime is null)
        {
            return null;
        }

        return new StudioClassDto
        {
            Id = item.Id.Value,
            Name = item.ClassDescription?.Name,
            StartTime = StudioTime.ToZone(item.StartDateTime.Value, timeZone),
            EndTime = StudioTime.ToZone(item.EndDateTime ?? item.StartDateTime.Value, timeZone),
            LocationId = item.Location?.Id,
            LocationName = item.Location?.Name,
            StaffId = item.Staff?.Id,
            StaffName = item.Staff?.DisplayName ?? item.Staff?.Name,
            TotalBooked = item.TotalBooked,
            MaxCapacity = item.MaxCapacity,
            IsWaitlistAvailable = item.IsWaitlistAvailable,
            IsEnrolled = item.IsEnrolled,
            IsAvailable = item.IsAvailable
        };
    }

    public async Task<(IReadOnlyList<StudioSlotDto> Slots, string? SessionTypeName, bool Truncated)> GetSlotsAsync(
        int sessionTypeId, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var sessionType = (await GetSessionTypesAsync(cancellationToken))
            .FirstOrDefault(item => item.Id == sessionTypeId);
        if (sessionType is null)
        {
            throw new StudioException(404, $"Session type {sessionTypeId} was not found at the studio.");
        }

        var request = new GetActiveSessionTimesOperationRequest
        {
            RequestSessionTypeIds = new[] { sessionTypeId },
            RequestLimit = PageSize,
            RequestOffset = 0
        };

        var response = await CallAsync(
            (authorization, token) => _client.AppointmentApi.GetActiveSessionTimes(
                request with { SiteId = _settings.SiteId, Authorization = authorization },
                cancellationToken: token),
            ReadBudget, cancellationToken);

        var times = response.SessionTypeActiveSessionTimes?
            .FirstOrDefault(item => item.SessionTypeId == sessionTypeId)?
            .ActiveSessionTimes;

        if (times is null || times.Count == 0)
        {
            times = response.ActiveSessionTimes;
        }

        var parsed = new List<TimeOnly>();
        foreach (var value in times ?? Array.Empty<string>())
        {
            try
            {
                var time = StudioTime.ParseTimeOfDay(value);
                if (!parsed.Contains(time))
                {
                    parsed.Add(time);
                }
            }
            catch (FormatException)
            {
                throw new StudioException(424, $"Mindbody returned an unreadable session time '{value}'.");
            }
        }

        var timeZone = await GetSiteTimeZoneAsync(cancellationToken);
        var length = sessionType.DefaultTimeLength is int minutes && minutes > 0 ? minutes : 60;
        var slots = new List<StudioSlotDto>();
        var truncated = false;

        for (var date = from; date <= to; date = date.AddDays(1))
        {
            foreach (var time in parsed)
            {
                if (slots.Count >= 2000)
                {
                    truncated = true;
                    break;
                }

                var start = StudioTime.Combine(date, time, timeZone);
                slots.Add(new StudioSlotDto
                {
                    StartTime = start,
                    EndTime = start.AddMinutes(length)
                });
            }

            if (truncated)
            {
                break;
            }
        }

        return (slots.OrderBy(slot => slot.StartTime).ToList(), sessionType.Name, truncated);
    }

    public async Task<(IReadOnlyList<StudioTrainerDto> Trainers, bool Truncated)> GetTrainersAsync(
        CancellationToken cancellationToken)
    {
        var staff = new List<Staff>();
        var truncated = false;
        var offset = 0;

        for (var page = 0; page < MaxPages; page++)
        {
            var request = new GetStaffOperationRequest
            {
                RequestIncludeInactive = true,
                RequestLimit = PageSize,
                RequestOffset = offset
            };

            var response = await CallAsync(
                (authorization, token) => _client.StaffApi.GetStaff(
                    request with { SiteId = _settings.SiteId, Authorization = authorization },
                    cancellationToken: token),
                ReadBudget, cancellationToken);

            var members = response.StaffMembers ?? Array.Empty<Staff>();
            staff.AddRange(members);
            var total = response.PaginationResponse?.TotalResults ?? offset + members.Count;
            offset += members.Count;
            if (members.Count == 0 || offset >= total)
            {
                break;
            }

            if (page == MaxPages - 1)
            {
                truncated = true;
            }
        }

        var trainers = staff
            .Where(item => item.AppointmentInstructor == true || item.ClassTeacher == true)
            .Select(item => new StudioTrainerDto
            {
                Id = item.Id ?? 0,
                FirstName = item.FirstName,
                LastName = item.LastName,
                DisplayName = item.DisplayName,
                Email = item.Email,
                MobilePhone = item.MobilePhone,
                HomePhone = item.HomePhone,
                WorkPhone = item.WorkPhone,
                Address = item.Address,
                City = item.City,
                State = item.State,
                PostalCode = item.PostalCode,
                Country = item.Country,
                ImageUrl = item.ImageUrl,
                Active = item.Active,
                AppointmentInstructor = item.AppointmentInstructor,
                ClassTeacher = item.ClassTeacher
            })
            .ToList();

        return (trainers, truncated);
    }

    public async Task<IReadOnlyList<Location>> GetLocationsAsync(CancellationToken cancellationToken)
    {
        return await CachedAsync("studio:locations", async () =>
        {
            var results = new List<Location>();
            var offset = 0;
            for (var page = 0; page < MaxPages; page++)
            {
                var request = new GetLocationsOperationRequest
                {
                    RequestLimit = PageSize,
                    RequestOffset = offset
                };
                var response = await CallAsync(
                    (authorization, token) => _client.SiteApi.GetLocations(
                        request with { SiteId = _settings.SiteId, Authorization = authorization },
                        cancellationToken: token),
                    ReadBudget, cancellationToken);
                var items = response.Locations ?? Array.Empty<Location>();
                results.AddRange(items);
                var total = response.PaginationResponse?.TotalResults ?? offset + items.Count;
                offset += items.Count;
                if (items.Count == 0 || offset >= total)
                {
                    break;
                }

                if (page == MaxPages - 1)
                {
                    throw new StudioException(424, "Mindbody returned more locations than can be processed.");
                }
            }

            return (IReadOnlyList<Location>)results;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<SessionType>> GetSessionTypesAsync(CancellationToken cancellationToken)
    {
        return await CachedAsync("studio:sessiontypes", async () =>
        {
            var results = new List<SessionType>();
            var offset = 0;
            for (var page = 0; page < MaxPages; page++)
            {
                var request = new GetSessionTypesOperationRequest
                {
                    RequestLimit = PageSize,
                    RequestOffset = offset
                };
                var response = await CallAsync(
                    (authorization, token) => _client.SiteApi.GetSessionTypes(
                        request with { SiteId = _settings.SiteId, Authorization = authorization },
                        cancellationToken: token),
                    ReadBudget, cancellationToken);
                var items = response.SessionTypes ?? Array.Empty<SessionType>();
                results.AddRange(items);
                var total = response.PaginationResponse?.TotalResults ?? offset + items.Count;
                offset += items.Count;
                if (items.Count == 0 || offset >= total)
                {
                    break;
                }

                if (page == MaxPages - 1)
                {
                    throw new StudioException(424, "Mindbody returned more session types than can be processed.");
                }
            }

            return (IReadOnlyList<SessionType>)results;
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetReferralTypesAsync(CancellationToken cancellationToken)
    {
        return await CachedAsync("studio:referrals", async () =>
        {
            var request = new GetClientReferralTypesOperationRequest
            {
                RequestIncludeInactive = false
            };
            var response = await CallAsync(
                (authorization, token) => _client.ClientApi.GetClientReferralTypes(
                    request with { SiteId = _settings.SiteId, Authorization = authorization },
                    cancellationToken: token),
                ReadBudget, cancellationToken);
            return (IReadOnlyList<string>)(response.ReferralTypes ?? Array.Empty<string>());
        }, cancellationToken);
    }

    public async Task<ClientWithSuspensionInfo?> GetClientAsync(
        string clientId, CancellationToken cancellationToken)
    {
        var request = new GetClientsOperationRequest
        {
            RequestClientIDs = new[] { clientId },
            RequestIncludeInactive = true,
            RequestLimit = 1,
            RequestOffset = 0
        };
        var response = await CallAsync(
            (authorization, token) => _client.ClientApi.GetClients(
                request with { SiteId = _settings.SiteId, Authorization = authorization },
                cancellationToken: token),
            ReadBudget, cancellationToken);
        return response.Clients?.FirstOrDefault();
    }

    public async Task<ClientDuplicate?> FindClientDuplicateAsync(
        string email, string firstName, string lastName, CancellationToken cancellationToken)
    {
        var request = new GetClientDuplicatesOperationRequest
        {
            RequestEmail = email,
            RequestFirstName = firstName,
            RequestLastName = lastName,
            RequestLimit = 1,
            RequestOffset = 0
        };
        var response = await CallAsync(
            (authorization, token) => _client.ClientApi.GetClientDuplicates(
                request with { SiteId = _settings.SiteId, Authorization = authorization },
                cancellationToken: token),
            ReadBudget, cancellationToken);
        return response.ClientDuplicates?.FirstOrDefault();
    }

    public async Task<Client> AddClientAsync(
        AddClientRequest body, CancellationToken cancellationToken)
    {
        var request = new AddClientOperationRequest { Body = body };
        var response = await CallAsync(
            (authorization, token) => _client.ClientApi.AddClient(
                request with { SiteId = _settings.SiteId, Authorization = authorization },
                cancellationToken: token),
            WriteBudget, cancellationToken);
        if (response.Client?.Id is null)
        {
            throw new StudioException(424, "Mindbody did not return the new client.");
        }

        return response.Client;
    }

    public async Task<StudioClassBookingResult> AddClientToClassAsync(
        string clientId, int classId, CancellationToken cancellationToken)
    {
        var request = new AddClientToClassOperationRequest
        {
            Body = new AddClientToClassRequest
            {
                ClientId = clientId,
                ClassId = classId,
                Waitlist = false,
                SendEmail = false
            }
        };
        var response = await CallAsync(
            (authorization, token) => _client.ClassApi.AddClientToClass(
                request with { SiteId = _settings.SiteId, Authorization = authorization },
                cancellationToken: token),
            WriteBudget, cancellationToken);

        var visit = response.Visit;
        if (visit?.Id is null)
        {
            throw new StudioException(424, "Mindbody did not return the class visit.");
        }

        return new StudioClassBookingResult
        {
            VisitId = visit.Id.Value,
            ClassId = visit.ClassId ?? classId,
            ClientId = visit.ClientId ?? clientId,
            StartTime = visit.StartDateTime ?? DateTimeOffset.MinValue,
            EndTime = visit.EndDateTime ?? visit.StartDateTime ?? DateTimeOffset.MinValue,
            WaitlistEntryId = visit.WaitlistEntryId
        };
    }

    public async Task<StudioAppointmentResult> AddAppointmentAsync(
        string clientId,
        int sessionTypeId,
        long staffId,
        int locationId,
        DateTimeOffset start,
        DateTimeOffset end,
        string? reference,
        CancellationToken cancellationToken)
    {
        var request = new AddAppointmentOperationRequest
        {
            Body = new AddAppointmentRequest
            {
                ClientId = clientId,
                LocationId = locationId,
                SessionTypeId = sessionTypeId,
                StaffId = staffId,
                StartDateTime = start,
                EndDateTime = end,
                ApplyPayment = false,
                SendEmail = false,
                PartnerExternalId = reference
            }
        };
        var response = await CallAsync(
            (authorization, token) => _client.AppointmentApi.AddAppointment(
                request with { SiteId = _settings.SiteId, Authorization = authorization },
                cancellationToken: token),
            WriteBudget, cancellationToken);

        var appointment = response.Appointment;
        if (appointment?.Id is null)
        {
            throw new StudioException(424, "Mindbody did not return the appointment.");
        }

        return new StudioAppointmentResult
        {
            AppointmentId = appointment.Id.Value,
            SessionTypeId = appointment.SessionTypeId ?? sessionTypeId,
            StaffId = appointment.StaffId ?? staffId,
            LocationId = appointment.LocationId ?? locationId,
            StartTime = appointment.StartDateTime ?? start,
            EndTime = appointment.EndDateTime ?? end
        };
    }

    public async Task CancelClassAsync(
        string clientId, int classId, CancellationToken cancellationToken)
    {
        var request = new RemoveClientFromClassOperationRequest
        {
            Body = new RemoveClientFromClassRequest
            {
                ClientId = clientId,
                ClassId = classId,
                SendEmail = false,
                LateCancel = false
            }
        };
        await CallAsync(
            (authorization, token) => _client.ClassApi.RemoveClientFromClass(
                request with { SiteId = _settings.SiteId, Authorization = authorization },
                cancellationToken: token),
            WriteBudget, cancellationToken, acceptUnreadableSuccess: true);
    }

    public async Task CancelAppointmentAsync(long appointmentId, CancellationToken cancellationToken)
    {
        var request = new UpdateAppointmentOperationRequest
        {
            Body = new UpdateAppointmentRequest
            {
                AppointmentId = appointmentId,
                Execute = "cancel",
                SendEmail = false
            }
        };
        await CallAsync(
            (authorization, token) => _client.AppointmentApi.UpdateAppointment(
                request with { SiteId = _settings.SiteId, Authorization = authorization },
                cancellationToken: token),
            WriteBudget, cancellationToken, acceptUnreadableSuccess: true);
    }

    public async Task<IReadOnlyList<Appointment>> GetStaffAppointmentsAsync(
        string clientId,
        DateTimeOffset start,
        DateTimeOffset end,
        long? staffId,
        CancellationToken cancellationToken)
    {
        var results = new List<Appointment>();
        var offset = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var request = new GetStaffAppointmentsOperationRequest
            {
                RequestClientId = clientId,
                RequestStartDate = start,
                RequestEndDate = end,
                RequestStaffIds = staffId is null ? null : new[] { staffId.Value },
                RequestLimit = PageSize,
                RequestOffset = offset
            };
            var response = await CallAsync(
                (authorization, token) => _client.AppointmentApi.GetStaffAppointments(
                    request with { SiteId = _settings.SiteId, Authorization = authorization },
                    cancellationToken: token),
                ReadBudget, cancellationToken);
            var items = response.Appointments ?? Array.Empty<Appointment>();
            results.AddRange(items);
            var total = response.PaginationResponse?.TotalResults ?? offset + items.Count;
            offset += items.Count;
            if (items.Count == 0 || offset >= total)
            {
                break;
            }

            if (page == MaxPages - 1)
            {
                throw new StudioException(424, "Mindbody returned more appointments than can be processed.");
            }
        }

        return results;
    }

    private async Task<T> CachedAsync<T>(
        string key, Func<Task<T>> factory, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue<T>(key, out var cached) && cached is not null)
        {
            return cached;
        }

        var value = await factory();
        _cache.Set(key, value, MetadataCacheDuration);
        return value;
    }

    private async Task<T> CallAsync<T>(
        Func<string, CancellationToken, Task<T>> call,
        TimeSpan budget,
        CancellationToken cancellationToken,
        bool withStaffToken = true,
        bool acceptUnreadableSuccess = false)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(budget);

        for (var attempt = 0; ; attempt++)
        {
            string token;
            try
            {
                token = withStaffToken ? await _tokens.GetTokenAsync(cts.Token) : string.Empty;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new StudioException(424, "The Mindbody call exceeded its time budget.");
            }

            try
            {
                return await call(token, cts.Token);
            }
            catch (ApiException<RawError> ex)
                when (withStaffToken && attempt == 0 && ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _tokens.Invalidate(token);
            }
            catch (ApiException<RawError> ex)
            {
                throw Translate(ex);
            }
            catch (ResponseDeserializationException ex)
                when (acceptUnreadableSuccess && (int)ex.StatusCode is >= 200 and < 300)
            {
                return default!;
            }
            catch (ResponseDeserializationException)
            {
                throw new StudioException(424, "Mindbody returned a response that could not be processed.");
            }
            catch (SdkTimeoutException ex)
            {
                throw new StudioException(424, $"Mindbody did not answer within {ex.Timeout}.");
            }
            catch (SdkConnectionException)
            {
                throw new StudioException(424, "Mindbody could not be reached.");
            }
            catch (AuthSchemeException)
            {
                throw new StudioException(424, "The Mindbody API key is not configured correctly.");
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new StudioException(424, "The Mindbody call exceeded its time budget.");
            }
        }
    }

    private StudioException Translate(ApiException<RawError> ex)
    {
        var status = (int)ex.StatusCode;
        var message = Describe(ex.Error);
        _logger.LogWarning("Mindbody returned {Status} for {Method} {Uri}: {Message}",
            status, ex.Method, ex.RequestUri, message);

        if (status is >= 400 and < 500 and not 401 and not 403 and not 408 and not 429)
        {
            return new StudioException(status, message);
        }

        return new StudioException(424, message);
    }

    private static string Describe(RawError? raw)
    {
        if (raw is null)
        {
            return "Mindbody rejected the request.";
        }

        try
        {
            var body = raw.ReadAsJson<ApiErrorResponseModel>();
            if (body?.Error is { } error)
            {
                var parts = new[] { error.Code, error.Message, error.ReasonCode };
                var text = string.Join(": ", Array.FindAll(parts, p => !string.IsNullOrWhiteSpace(p)));
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }
        catch (Exception)
        {
        }

        try
        {
            var text = raw.ReadAsString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }
        catch (Exception)
        {
        }

        return $"Mindbody rejected the request (HTTP {(int)raw.StatusCode}).";
    }
}
