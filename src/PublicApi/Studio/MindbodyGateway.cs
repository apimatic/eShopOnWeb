using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.Studio;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.ErrorResponse;
using MindbodyPublicApi.Core.Exceptions;
using MindbodyPublicApi.Core.Models;
using MindbodyPublicApi.Errors;
using MindbodyPublicApi.Models;
using MindbodyPublicApi.Models.Enums;
using MindbodyPublicApi.Requests.AppointmentApi;
using MindbodyPublicApi.Requests.ClassApi;
using MindbodyPublicApi.Requests.ClientApi;
using MindbodyPublicApi.Requests.SiteApi;
using MindbodyPublicApi.Requests.StaffApi;
using MindbodyPublicApi.Requests.UserToken;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The one place that talks to the Mindbody Public API SDK. Every call carries the staff token and
/// the configured site id, and every failure is translated to a <see cref="StudioApiException"/>.
/// </summary>
public sealed class MindbodyGateway
{
    private const int PageSize = 100;
    private const int MaxPages = 50;
    private const int MaxRangeDays = 366;

    private readonly MindbodyPublicApiClient _client;
    private readonly MindbodyOptions _options;
    private readonly MindbodyTokenProvider _tokens;
    private readonly SemaphoreSlim _zoneLock = new(1, 1);
    private readonly TimeSpan _callBudget = TimeSpan.FromSeconds(30);

    private TimeZoneInfo? _zone;
    private DateTimeOffset _zoneLoadedUtc;

    public MindbodyGateway(MindbodyPublicApiClient client, IOptions<MindbodyOptions> options, MindbodyTokenProvider tokens)
    {
        _client = client;
        _options = options.Value;
        _tokens = tokens;
    }

    private sealed record Paged<T>(List<T> Items, bool Truncated, int? TotalResults);

    public async Task<TimeZoneInfo> GetTimeZoneAsync(CancellationToken ct)
    {
        if (_zone is not null && DateTimeOffset.UtcNow - _zoneLoadedUtc < TimeSpan.FromHours(12))
        {
            return _zone;
        }

        await _zoneLock.WaitAsync(ct);
        try
        {
            if (_zone is not null && DateTimeOffset.UtcNow - _zoneLoadedUtc < TimeSpan.FromHours(12))
            {
                return _zone;
            }

            var response = await CallAsync(
                (auth, options, token) => _client.SiteApi.GetSites(
                    new GetSitesOperationRequest { Authorization = auth, RequestLimit = PageSize },
                    options,
                    token),
                ct,
                extraOptions: new RequestOptions
                {
                    Headers = new[] { new HeaderParam("siteId", _options.SiteId) }
                });

            var siteId = int.TryParse(_options.SiteId, out var id) ? id : (int?)null;
            var site = response.Sites?.FirstOrDefault(s => s.Id == siteId) ?? response.Sites?.FirstOrDefault();
            var zoneId = site?.TimeZone;
            if (string.IsNullOrWhiteSpace(zoneId))
            {
                throw new StudioApiException(502, "Mindbody did not return the studio time zone.");
            }

            try
            {
                _zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
            }
            catch (Exception)
            {
                throw new StudioApiException(502, $"The studio time zone '{zoneId}' is not available on this host.");
            }

            _zoneLoadedUtc = DateTimeOffset.UtcNow;
            return _zone;
        }
        finally
        {
            _zoneLock.Release();
        }
    }

    public async Task<(List<StudioClassDto> Classes, bool Truncated, int? TotalResults)> GetClassesAsync(
        DateOnly from,
        DateOnly to,
        int? locationId,
        CancellationToken ct)
    {
        var zone = await GetTimeZoneAsync(ct);
        var start = StudioTime.At(zone, from.ToDateTime(new TimeOnly(12, 0)));
        var end = StudioTime.At(zone, to.ToDateTime(new TimeOnly(12, 0)));

        var paged = await FetchAllAsync<Class>(
            async (offset, limit, token) =>
            {
                var response = await CallAsync(
                    (auth, options, callToken) => _client.ClassApi.GetClasses(
                        new GetClassesOperationRequest
                        {
                            Authorization = auth,
                            SiteId = _options.SiteId,

                            RequestStartDateTime = start,
                            RequestEndDateTime = end,
                            RequestHideCanceledClasses = true,
                            RequestSchedulingWindow = true,
                            RequestLocationIds = locationId.HasValue ? new[] { locationId.Value } : null,
                            RequestLimit = limit,
                            RequestOffset = offset
                        },
                        options,
                        callToken),
                    token);
                return (response.Classes, response.PaginationResponse);
            },
            ct);

        var classes = paged.Items
            .Where(c => c.Id.HasValue && c.StartDateTime.HasValue && c.EndDateTime.HasValue)
            .Where(c => c.IsCanceled != true && c.Active != false && c.IsAvailable != false)
            .Where(c => !(c.MaxCapacity.HasValue && c.TotalBooked.HasValue &&
                          c.TotalBooked.Value >= c.MaxCapacity.Value && c.IsWaitlistAvailable != true))
            .Select(c => new StudioClassDto
            {
                Id = c.Id!.Value,
                Name = c.ClassDescription?.Name,
                StartTime = StudioTime.FromProvider(zone, c.StartDateTime!.Value),
                EndTime = StudioTime.FromProvider(zone, c.EndDateTime!.Value),
                LocationId = c.Location?.Id,
                LocationName = c.Location?.Name,
                StaffName = c.Staff?.DisplayName ?? c.Staff?.Name,
                AvailableSpots = c.MaxCapacity.HasValue && c.TotalBooked.HasValue
                    ? Math.Max(0, c.MaxCapacity.Value - c.TotalBooked.Value)
                    : null
            })
            .OrderBy(c => c.StartTime)
            .ToList();

        return (classes, paged.Truncated, paged.TotalResults);
    }

    public async Task<Class?> GetClassAsync(int classId, CancellationToken ct)
    {
        var zone = await GetTimeZoneAsync(ct);
        var from = StudioTime.Today(zone);
        var start = StudioTime.At(zone, from.ToDateTime(new TimeOnly(12, 0)));
        var end = StudioTime.At(zone, from.AddDays(365).ToDateTime(new TimeOnly(12, 0)));

        var response = await CallAsync(
            (auth, options, token) => _client.ClassApi.GetClasses(
                new GetClassesOperationRequest
                {
                    Authorization = auth,
                    SiteId = _options.SiteId,
                    RequestClassIds = new[] { classId },
                    RequestStartDateTime = start,
                    RequestEndDateTime = end,
                    RequestLimit = PageSize
                },
                options,
                token),
            ct);

        return response.Classes?.FirstOrDefault(c => c.Id == classId);
    }

    public async Task<(List<StudioSlotDto> Slots, string? SessionTypeName, bool Truncated)> GetSlotsAsync(
        int sessionTypeId,
        DateOnly from,
        DateOnly to,
        CancellationToken ct)
    {
        var zone = await GetTimeZoneAsync(ct);

        var sessionTypes = await FetchAllAsync<SessionType>(
            async (offset, limit, token) =>
            {
                var response = await CallAsync(
                    (auth, options, callToken) => _client.SiteApi.GetSessionTypes(
                        new GetSessionTypesOperationRequest
                        {
                            Authorization = auth,
                            SiteId = _options.SiteId,

                            RequestLimit = limit,
                            RequestOffset = offset
                        },
                        options,
                        callToken),
                    token);
                return (response.SessionTypes, response.PaginationResponse);
            },
            ct);

        var sessionType = sessionTypes.Items.FirstOrDefault(s => s.Id == sessionTypeId);
        if (sessionType is null)
        {
            throw new StudioApiException(404, $"Session type {sessionTypeId} was not found.");
        }

        if (sessionType.Type != TypeSessionType.Appointment)
        {
            throw new StudioApiException(400, $"Session type {sessionTypeId} is not an appointment session type.");
        }

        var duration = sessionType.DefaultTimeLength ?? sessionType.StaffTimeLength;
        if (!duration.HasValue || duration.Value <= 0)
        {
            throw new StudioApiException(422, $"Session type {sessionTypeId} does not have a duration.");
        }

        var times = await FetchAllAsync<string>(
            async (offset, limit, token) =>
            {
                var response = await CallAsync(
                    (auth, options, callToken) => _client.AppointmentApi.GetActiveSessionTimes(
                        new GetActiveSessionTimesOperationRequest
                        {
                            Authorization = auth,
                            SiteId = _options.SiteId,

                            RequestSessionTypeIds = new[] { sessionTypeId },
                            RequestLimit = limit,
                            RequestOffset = offset
                        },
                        options,
                        callToken),
                    token);
                return (response.ActiveSessionTimes, response.PaginationResponse);
            },
            ct);

        var responseForType = await CallAsync(
            (auth, options, token) => _client.AppointmentApi.GetActiveSessionTimes(
                new GetActiveSessionTimesOperationRequest
                {
                    Authorization = auth,
                    SiteId = _options.SiteId,
                    RequestSessionTypeIds = new[] { sessionTypeId },
                    RequestLimit = PageSize
                },
                options,
                token),
            ct);

        var specific = responseForType.SessionTypeActiveSessionTimes?.FirstOrDefault(s => s.SessionTypeId == sessionTypeId)?.ActiveSessionTimes;
        var timeValues = specific is { Count: > 0 } ? specific : times.Items;
        if (timeValues is null || timeValues.Count == 0)
        {
            return (new List<StudioSlotDto>(), sessionType.Name, false);
        }

        var dayCount = to.DayNumber - from.DayNumber + 1;
        if (dayCount <= 0 || dayCount > MaxRangeDays)
        {
            throw new StudioApiException(400, $"The date range must be between 1 and {MaxRangeDays} days.");
        }

        if ((long)dayCount * timeValues.Count > 20000)
        {
            throw new StudioApiException(400, "The requested date range produces too many session times.");
        }

        var slots = new List<StudioSlotDto>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            foreach (var value in timeValues)
            {
                var start = StudioTime.AtDate(zone, date, StudioTime.ParseProviderTime(value));
                slots.Add(new StudioSlotDto
                {
                    Date = date,
                    StartTime = start,
                    EndTime = start.AddMinutes(duration.Value)
                });
            }
        }

        slots.Sort((left, right) => left.StartTime.CompareTo(right.StartTime));
        return (slots, sessionType.Name, times.Truncated);
    }

    public async Task<(List<StudioTrainerDto> Trainers, bool Truncated, int? TotalResults)> GetTrainersAsync(CancellationToken ct)
    {
        var paged = await FetchAllAsync<Staff>(
            async (offset, limit, token) =>
            {
                var response = await CallAsync(
                    (auth, options, callToken) => _client.StaffApi.GetStaff(
                        new GetStaffOperationRequest
                        {
                            Authorization = auth,
                            SiteId = _options.SiteId,

                            RequestIncludeInactive = true,
                            RequestLimit = limit,
                            RequestOffset = offset
                        },
                        options,
                        callToken),
                    token);
                return (response.StaffMembers, response.PaginationResponse);
            },
            ct);

        var trainers = paged.Items
            .Where(s => s.ClassTeacher == true || s.AppointmentInstructor == true)
            .Select(s => new StudioTrainerDto
            {
                Id = s.Id ?? 0,
                FirstName = s.FirstName,
                LastName = s.LastName,
                DisplayName = s.DisplayName ?? s.Name,
                Email = s.Email,
                HomePhone = s.HomePhone,
                MobilePhone = s.MobilePhone,
                WorkPhone = s.WorkPhone,
                Address = s.Address,
                City = s.City,
                State = s.State,
                PostalCode = s.PostalCode,
                Country = s.Country,
                Bio = s.Bio,
                ImageUrl = s.ImageUrl,
                Active = s.Active == true,
                ClassTeacher = s.ClassTeacher == true,
                AppointmentInstructor = s.AppointmentInstructor == true
            })
            .OrderBy(s => s.LastName)
            .ThenBy(s => s.FirstName)
            .ToList();

        return (trainers, paged.Truncated, paged.TotalResults);
    }

    public async Task<List<Location>> GetLocationsAsync(CancellationToken ct)
    {
        var paged = await FetchAllAsync<Location>(
            async (offset, limit, token) =>
            {
                var response = await CallAsync(
                    (auth, options, callToken) => _client.SiteApi.GetLocations(
                        new GetLocationsOperationRequest
                        {
                            Authorization = auth,
                            SiteId = _options.SiteId,

                            RequestLimit = limit,
                            RequestOffset = offset
                        },
                        options,
                        callToken),
                    token);
                return (response.Locations, response.PaginationResponse);
            },
            ct);
        return paged.Items;
    }

    public async Task<List<string>> GetReferralTypesAsync(CancellationToken ct)
    {
        var response = await CallAsync(
            (auth, options, token) => _client.ClientApi.GetClientReferralTypes(
                new GetClientReferralTypesOperationRequest { Authorization = auth, SiteId = _options.SiteId },
                options,
                token),
            ct);
        return response.ReferralTypes?.ToList() ?? new List<string>();
    }

    public async Task<List<string>> GetRequiredClientFieldsAsync(CancellationToken ct)
    {
        var response = await CallAsync(
            (auth, options, token) => _client.ClientApi.GetRequiredClientFields(
                new GetRequiredClientFieldsRequest { Authorization = auth, SiteId = _options.SiteId },
                options,
                token),
            ct);
        return response.RequiredClientFields?.ToList() ?? new List<string>();
    }

    public async Task<ClientDuplicate?> FindClientAsync(string firstName, string lastName, string email, CancellationToken ct)
    {
        var paged = await FetchAllAsync<ClientDuplicate>(
            async (offset, limit, token) =>
            {
                var response = await CallAsync(
                    (auth, options, callToken) => _client.ClientApi.GetClientDuplicates(
                        new GetClientDuplicatesOperationRequest
                        {
                            Authorization = auth,
                            SiteId = _options.SiteId,

                            RequestFirstName = firstName,
                            RequestLastName = lastName,
                            RequestEmail = email,
                            RequestLimit = limit,
                            RequestOffset = offset
                        },
                        options,
                        callToken),
                    token);
                return (response.ClientDuplicates, response.PaginationResponse);
            },
            ct);

        return paged.Items.FirstOrDefault(c =>
            string.Equals(c.Email, email, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.FirstName, firstName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.LastName, lastName, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<AddClientResponse> AddClientAsync(AddClientRequest body, CancellationToken ct)
    {
        return await CallAsync(
            (auth, options, token) => _client.ClientApi.AddClient(
                new AddClientOperationRequest { Authorization = auth, SiteId = _options.SiteId, Body = body },
                options,
                token),
            ct,
            write: true);
    }

    public async Task<Availability?> FindAvailabilityAsync(
        int sessionTypeId,
        long staffId,
        DateTimeOffset start,
        int? locationId,
        CancellationToken ct)
    {
        var zone = await GetTimeZoneAsync(ct);
        var date = DateOnly.FromDateTime(start.DateTime);
        var startBound = StudioTime.At(zone, date.AddDays(-1).ToDateTime(new TimeOnly(12, 0)));
        var endBound = StudioTime.At(zone, date.AddDays(1).ToDateTime(new TimeOnly(12, 0)));

        var paged = await FetchAllAsync<Availability>(
            async (offset, limit, token) =>
            {
                var response = await CallAsync(
                    (auth, options, callToken) => _client.AppointmentApi.GetBookableItems(
                        new GetBookableItemsOperationRequest
                        {
                            Authorization = auth,
                            SiteId = _options.SiteId,

                            RequestSessionTypeIds = new[] { sessionTypeId },
                            RequestStaffIds = new[] { staffId },
                            RequestLocationIds = locationId.HasValue ? new[] { locationId.Value } : null,
                            RequestStartDate = startBound,
                            RequestEndDate = endBound,
                            RequestIgnoreDefaultSessionLength = true,
                            RequestLimit = limit,
                            RequestOffset = offset
                        },
                        options,
                        callToken),
                    token);
                return (response.Availabilities, response.PaginationResponse);
            },
            ct);

        return paged.Items.FirstOrDefault(a =>
            a.StartDateTime.HasValue &&
            a.Staff?.Id == staffId &&
            a.SessionType?.Id == sessionTypeId &&
            (!locationId.HasValue || a.Location?.Id == locationId.Value) &&
            a.StartDateTime.Value.DateTime == start.DateTime &&
            (!a.BookableEndDateTime.HasValue || start <= StudioTime.FromProvider(zone, a.BookableEndDateTime.Value)));
    }

    public async Task<AddClientToClassVisit> BookClassAsync(string clientId, int classId, CancellationToken ct)
    {
        var response = await CallAsync(
            (auth, options, token) => _client.ClassApi.AddClientToClass(
                new AddClientToClassOperationRequest
                {
                    Authorization = auth,
                    SiteId = _options.SiteId,
                    Body = new AddClientToClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        SendEmail = false
                    }
                },
                options,
                token),
            ct,
            write: true);

        if (response.Visit is null)
        {
            throw new StudioApiException(502, "Mindbody did not return the class booking.");
        }

        return response.Visit;
    }

    public async Task<Appointment> BookAppointmentAsync(
        string clientId,
        int locationId,
        int sessionTypeId,
        long staffId,
        DateTimeOffset start,
        CancellationToken ct)
    {
        var response = await CallAsync(
            (auth, options, token) => _client.AppointmentApi.AddAppointment(
                new AddAppointmentOperationRequest
                {
                    Authorization = auth,
                    SiteId = _options.SiteId,
                    Body = new AddAppointmentRequest
                    {
                        ClientId = clientId,
                        LocationId = locationId,
                        SessionTypeId = sessionTypeId,
                        StaffId = staffId,
                        StartDateTime = start,
                        ApplyPayment = false,
                        SendEmail = false
                    }
                },
                options,
                token),
            ct,
            write: true);

        if (response.Appointment is null)
        {
            throw new StudioApiException(502, "Mindbody did not return the appointment booking.");
        }

        return response.Appointment;
    }

    public async Task<Visit?> FindClassVisitAsync(int classId, string clientId, DateTimeOffset start, CancellationToken ct)
    {
        var zone = await GetTimeZoneAsync(ct);
        var date = DateOnly.FromDateTime(start.DateTime);
        var startBound = StudioTime.At(zone, date.AddDays(-1).ToDateTime(new TimeOnly(12, 0)));
        var endBound = StudioTime.At(zone, date.AddDays(1).ToDateTime(new TimeOnly(12, 0)));

        var paged = await FetchAllAsync<Visit>(
            async (offset, limit, token) =>
            {
                var response = await CallAsync(
                    (auth, options, callToken) => _client.ClientApi.GetClientVisits(
                        new GetClientVisitsOperationRequest
                        {
                            Authorization = auth,
                            SiteId = _options.SiteId,
                            RequestClientId = clientId,
                            RequestStartDate = startBound,
                            RequestEndDate = endBound,
                            RequestLimit = limit,
                            RequestOffset = offset
                        },
                        options,
                        callToken),
                    token);
                return (response.Visits, response.PaginationResponse);
            },
            ct);

        return paged.Items
            .Where(v => v.ClassId == classId && string.Equals(v.ClientId, clientId, StringComparison.Ordinal))
            .OrderByDescending(v => v.Id)
            .FirstOrDefault(v => v.LateCancelled != true);
    }

    public async Task<Appointment?> FindAppointmentAsync(string clientId, DateTimeOffset start, CancellationToken ct)
    {
        var zone = await GetTimeZoneAsync(ct);
        var date = DateOnly.FromDateTime(start.DateTime);
        var startBound = StudioTime.At(zone, date.AddDays(-1).ToDateTime(new TimeOnly(12, 0)));
        var endBound = StudioTime.At(zone, date.AddDays(1).ToDateTime(new TimeOnly(12, 0)));

        var paged = await FetchAllAsync<Appointment>(
            async (offset, limit, token) =>
            {
                var response = await CallAsync(
                    (auth, options, callToken) => _client.AppointmentApi.GetStaffAppointments(
                        new GetStaffAppointmentsOperationRequest
                        {
                            Authorization = auth,
                            SiteId = _options.SiteId,

                            RequestClientId = clientId,
                            RequestStartDate = startBound,
                            RequestEndDate = endBound,
                            RequestLimit = limit,
                            RequestOffset = offset
                        },
                        options,
                        callToken),
                    token);
                return (response.Appointments, response.PaginationResponse);
            },
            ct);

        return paged.Items
            .Where(a => string.Equals(a.ClientId, clientId, StringComparison.Ordinal))
            .Where(a => a.StartDateTime.HasValue && a.StartDateTime.Value.DateTime == start.DateTime)
            .OrderByDescending(a => a.Id)
            .FirstOrDefault();
    }

    public async Task<Appointment?> GetAppointmentAsync(long appointmentId, CancellationToken ct)
    {
        var response = await CallAsync(
            (auth, options, token) => _client.AppointmentApi.GetStaffAppointments(
                new GetStaffAppointmentsOperationRequest
                {
                    Authorization = auth,
                    SiteId = _options.SiteId,
                    RequestAppointmentIds = new[] { checked((int)appointmentId) },
                    RequestLimit = PageSize
                },
                options,
                token),
            ct);

        return response.Appointments?.FirstOrDefault(a => a.Id == appointmentId);
    }

    public async Task CancelClassAsync(string clientId, int classId, CancellationToken ct)
    {
        await CallAsync(
            (auth, options, token) => _client.ClassApi.RemoveClientFromClass(
                new RemoveClientFromClassOperationRequest
                {
                    Authorization = auth,
                    SiteId = _options.SiteId,
                    Body = new RemoveClientFromClassRequest
                    {
                        ClientId = clientId,
                        ClassId = classId,
                        SendEmail = false,
                        LateCancel = false
                    }
                },
                options,
                token),
            ct,
            write: true);
    }

    public async Task<Appointment> CancelAppointmentAsync(long appointmentId, CancellationToken ct)
    {
        var response = await CallAsync(
            (auth, options, token) => _client.AppointmentApi.UpdateAppointment(
                new UpdateAppointmentOperationRequest
                {
                    Authorization = auth,
                    SiteId = _options.SiteId,
                    Body = new UpdateAppointmentRequest
                    {
                        AppointmentId = appointmentId,
                        Execute = "cancel",
                        SendEmail = false
                    }
                },
                options,
                token),
            ct,
            write: true);

        return response.Appointment ?? new Appointment { Id = appointmentId };
    }

    private async Task<Paged<T>> FetchAllAsync<T>(
        Func<int, int, CancellationToken, Task<(IReadOnlyList<T>? Items, PaginationResponse? Pagination)>> fetch,
        CancellationToken ct)
    {
        var items = new List<T>();
        var offset = 0;
        int? total = null;
        var truncated = false;

        for (var page = 0; page < MaxPages; page++)
        {
            var (pageItems, pagination) = await fetch(offset, PageSize, ct);
            total = pagination?.TotalResults ?? total;

            if (pageItems is null || pageItems.Count == 0)
            {
                break;
            }

            items.AddRange(pageItems);
            offset += pageItems.Count;

            if (total.HasValue && items.Count >= total.Value)
            {
                break;
            }

            if (!total.HasValue && pageItems.Count < PageSize)
            {
                break;
            }

            if (page == MaxPages - 1)
            {
                truncated = true;
            }
        }

        return new Paged<T>(items, truncated, total);
    }

    private async Task<T> CallAsync<T>(
        Func<string, RequestOptions?, CancellationToken, Task<T>> call,
        CancellationToken ct,
        bool write = false,
        RequestOptions? extraOptions = null)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var auth = await _tokens.GetAuthorizationAsync(forceRefresh: attempt > 0, ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_callBudget);
            var requestOptions = extraOptions ?? (write ? new RequestOptions { MaxRetries = 0 } : null);

            try
            {
                return await call(auth, requestOptions, cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new StudioApiException(408, "The studio did not answer in time.");
            }
            catch (ApiException ex) when (attempt == 0 && IsAuthenticationFailure(ex.StatusCode))
            {
                _tokens.Invalidate();
            }
            catch (ApiException<IssueTokenError> ex)
            {
                throw TranslateIssueToken(ex);
            }
            catch (ApiException<RawError> ex)
            {
                throw TranslateRaw(ex);
            }
            catch (ResponseDeserializationException)
            {
                throw new StudioApiException(502, "Mindbody returned a response that could not be processed.");
            }
            catch (ApiException ex)
            {
                throw new StudioApiException(MapProviderStatus(ex.StatusCode), DescribeApiException(ex));
            }
            catch (SdkTimeoutException)
            {
                throw new StudioApiException(408, "The studio did not answer in time.");
            }
            catch (SdkConnectionException)
            {
                throw new StudioApiException(502, "The studio could not be reached.");
            }
            catch (AuthSchemeException)
            {
                throw new StudioApiException(502, "The studio credentials are not configured correctly.");
            }
        }

        throw new StudioApiException(502, "The studio could not be reached.");
    }

    private static bool IsAuthenticationFailure(System.Net.HttpStatusCode status)
    {
        return (int)status is 401 or 403;
    }

    private static int MapProviderStatus(System.Net.HttpStatusCode status)
    {
        var code = (int)status;
        if (code is 401 or 403)
        {
            return 502;
        }

        if (code is >= 400 and < 500)
        {
            return code;
        }

        return 502;
    }

    private static string DescribeApiException(ApiException ex)
    {
        var detail = TryReadRaw(ex);
        return string.IsNullOrWhiteSpace(detail) ? "Mindbody rejected the request." : detail;
    }

    private static string TryReadRaw(ApiException ex)
    {
        try
        {
            if (ex is ApiException<RawError> raw)
            {
                return DescribeRaw(raw.Error);
            }
        }
        catch
        {
            // fall through to the generic message
        }

        return string.Empty;
    }

    private static string DescribeRaw(RawError raw)
    {
        try
        {
            var model = raw.ReadAsJson<ApiErrorResponseModel>();
            var message = model?.Error?.Message;
            if (!string.IsNullOrWhiteSpace(message))
            {
                return message!;
            }
        }
        catch
        {
            // the body may not be JSON
        }

        try
        {
            var text = raw.ReadAsString();
            if (!string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }
        catch
        {
            // no readable body
        }

        return string.Empty;
    }

    private static StudioApiException TranslateRaw(ApiException<RawError> ex)
    {
        var detail = DescribeRaw(ex.Error);
        return new StudioApiException(
            MapProviderStatus(ex.StatusCode),
            string.IsNullOrWhiteSpace(detail) ? "Mindbody rejected the request." : detail);
    }

    private static StudioApiException TranslateIssueToken(ApiException<IssueTokenError> ex)
    {
        var reason = "Mindbody staff credentials were rejected.";
        if (ex.Error.TryGetApiErrorResponseModel(out var body) &&
            !string.IsNullOrWhiteSpace(body?.Error?.Message))
        {
            reason = body!.Error!.Message!;
        }
        else if (ex.Error.TryGetRawError(out var raw))
        {
            var detail = DescribeRaw(raw!);
            if (!string.IsNullOrWhiteSpace(detail))
            {
                reason = detail;
            }
        }

        return new StudioApiException(502, reason);
    }
}
