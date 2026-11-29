using EasyTab.Model.Models;
using EasyTab.Model.Exceptions;
using EasyTab.Model.Requests;
using EasyTab.Model;
using EasyTab.Model.SearchObjects;
using EasyTab.Model.Serialization;
using EasyTab.Services.BaseServices.Implementation;
using EasyTab.Services.Database;
using EasyTab.Services.Interfaces;
using EasyTab.Services.ReservationStateMachine;
using EasyTab.Services;
using FluentValidation;
using MapsterMapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using EasyTab.Services.PayPal;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace EasyTab.Services.Services
{
    public class ReservationService : BaseCRUDService<Reservations, ReservationSearchObject, Reservation, ReservationInsertRequest, ReservationUpdateRequest>, IReservationService
    {
        private readonly ILogger<ReservationService> _logger;
        private readonly IServiceProvider _serviceProvider;
        private readonly ILocaleAccessService _localeAccessService;
        private readonly ICurrentUserService _currentUser;
        private readonly IOptions<PayPalOptions> _payPalOptions;

        public ReservationService(_220030Context context, IMapper mapper, ILogger<ReservationService> logger, IServiceProvider serviceProvider, IValidator<ReservationInsertRequest> insertValidator, IValidator<ReservationUpdateRequest> updateValidator, ILocaleAccessService localeAccessService, ICurrentUserService currentUser, IOptions<PayPalOptions> payPalOptions) : base(context, mapper, insertValidator, updateValidator)
        {
            _logger = logger;
            _serviceProvider = serviceProvider;
            _localeAccessService = localeAccessService;
            _currentUser = currentUser;
            _payPalOptions = payPalOptions;
        }

        protected override IQueryable<Reservation> ApplyFilter(IQueryable<Reservation> query, ReservationSearchObject search)
        {
            query = query.Include(r => r.Table)
                         .ThenInclude(t => t.Locale)
                         .Include(r => r.User);

            if (_currentUser.IsAdmin)
            {
                if (search?.UserId.HasValue == true)
                    query = query.Where(x => x.UserId == search.UserId.Value);
            }
            else if (_currentUser.Role == RoleNames.Vlasnik)
            {
                query = query.Where(x => x.Table.Locale.OwnerId == _currentUser.UserId);
            }
            else if (_currentUser.Role == RoleNames.Radnik)
            {
                query = query.Where(x => x.Table.Locale.Workers.Any(worker =>
                    worker.UserId == _currentUser.UserId && !worker.IsDeleted));
            }
            else
            {
                query = query.Where(x => x.UserId == _currentUser.UserId);
            }

            if (!string.IsNullOrWhiteSpace(search?.SearchTerm))
            {
                var term = string.Join(" ", search.SearchTerm.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                    .ToLowerInvariant();
                query = query.Where(x =>
                    x.TableName.ToLower().Contains(term) ||
                    x.User.FirstName.ToLower().Contains(term) ||
                    x.User.LastName.ToLower().Contains(term) ||
                    (x.User.FirstName.Trim() + " " + x.User.LastName.Trim()).ToLower().Contains(term));
            }

            if (search?.TableId.HasValue == true)
                query = query.Where(x => x.TableId == search.TableId);

            if (search?.LocaleId.HasValue == true)
                query = query.Where(x => x.Table.LocaleId == search.LocaleId);

            if (search?.ReservationDate.HasValue == true)
            {
                ReservationTime.EnsureSupportedDate(search.ReservationDate.Value);
                var date = search.ReservationDate.Value.Date;
                var nextDate = date.AddDays(1);
                if (_currentUser.Role == RoleNames.Vlasnik && search.IsUpcoming != false)
                {
                    var previousDate = date.AddDays(-1);
                    query = query.Where(x =>
                        (x.ReservationDate >= date && x.ReservationDate < nextDate) ||
                        (x.ReservationDate >= previousDate && x.ReservationDate < date &&
                         (x.ReservationState == PendingReservationState.StateName ||
                          x.ReservationState == ConfirmedReservationState.StateName) &&
                         x.EndTime < x.StartTime && x.EndTime > TimeOnly.MinValue));
                }
                else
                    query = query.Where(x => x.ReservationDate >= date && x.ReservationDate < nextDate);
            }

            if (search?.ReservationState != null)
                query = query.Where(x => x.ReservationState == search.ReservationState);

            if (!string.IsNullOrWhiteSpace(search?.PaymentStatus))
            {
                query = search.PaymentStatus switch
                {
                    "Paid" => query.Where(r => Context.Payments.Any(p => p.ReservationId == r.Id && p.Status == PaymentStatus.Completed)
                        && !Context.Payments.Any(p => p.ReservationId == r.Id && p.Status == PaymentStatus.Refunded)),
                    "Refunded" => query.Where(r => Context.Payments.Any(p => p.ReservationId == r.Id && p.Status == PaymentStatus.Refunded)),
                    "Unpaid" => query.Where(r => !Context.Payments.Any(p => p.ReservationId == r.Id &&
                        (p.Status == PaymentStatus.Completed || p.Status == PaymentStatus.Refunded))),
                    _ => throw new UserException("Nepoznat status plaćanja.")
                };
            }

            // Aktivne su otvorene rezervacije, a historija njihova tačna negacija (pravilo je u ReservationQueryExtensions).
            if (search?.IsUpcoming.HasValue == true)
            {
                var now = LocalClock.Now;
                query = search.IsUpcoming.Value ? query.Open(now) : query.Closed(now);
            }

            if (string.IsNullOrWhiteSpace(search?.SortBy))
            {
                if (search?.IsUpcoming == true)
                {
                    query = query.OrderBy(x => x.ReservationDate)
                                 .ThenBy(x => x.StartTime)
                                 .ThenBy(x => x.Id);
                }
                else if (search?.IsUpcoming == false)
                {
                    query = query.OrderByDescending(x => x.ReservationState == CancelledReservationState.StateName)
                                 .ThenByDescending(x => x.CancelledAt)
                                 .ThenByDescending(x => x.ReservationDate)
                                 .ThenByDescending(x => x.StartTime)
                                 .ThenByDescending(x => x.Id);
                }
                else
                {
                    query = query.OrderByDescending(x => x.ReservationDate)
                                 .ThenBy(x => x.StartTime)
                                 .ThenBy(x => x.Id);
                }
            }

            return query;
        }

        protected override Reservations MapToResponse(Reservation entity)
        {
            var dto = base.MapToResponse(entity);
            dto.HasStarted = ReservationTime.HasStarted(entity.ReservationDate, entity.StartTime);

            if (entity.User != null)
            {
                dto.FirstName = entity.User.FirstName;
                dto.LastName = entity.User.LastName;
                dto.Username = entity.User.Username;
                dto.Email = entity.User.Email;
                dto.PhoneNumber = entity.User.PhoneNumber;
            }

            // Naziv i kapacitet stola su oni iz trenutka rezervacije, ne trenutne vrijednosti stola.
            dto.TableName = entity.TableName;
            dto.NumberOfGuests = entity.TableCapacity;

            if (entity.Table?.Locale != null)
            {
                dto.LocaleId = entity.Table.Locale.Id;
                dto.LocaleName = entity.Table.Locale.Name;
                dto.LocaleAddress = entity.Table.Locale.Address;
                dto.LocaleLogo = entity.Table.Locale.Logo;
                dto.ReservationPrice = entity.Table.Locale.ReservationPrice;
            }

            return dto;
        }

        public override async Task<PagedResult<Reservations>> GetAsync(ReservationSearchObject search)
        {
            var pagedResult = await base.GetAsync(search);

            if (pagedResult.Items != null && pagedResult.Items.Count > 0)
            {
                var reservationIds = pagedResult.Items.Select(r => r.Id).ToList();
                var payments = await Context.Payments
                    .AsNoTracking()
                    .Where(p => p.ReservationId.HasValue && reservationIds.Contains(p.ReservationId.Value) &&
                        (p.Status == PaymentStatus.Completed || p.Status == PaymentStatus.Refunded))
                    .OrderByDescending(p => p.Status == PaymentStatus.Refunded)
                    .ThenByDescending(p => p.CompletedAt ?? p.CreatedAt)
                    .ThenByDescending(p => p.Id)
                    .ToListAsync();
                var byReservation = payments.GroupBy(p => p.ReservationId!.Value)
                    .ToDictionary(g => g.Key, g => g.First());

                foreach (var item in pagedResult.Items)
                {
                    byReservation.TryGetValue(item.Id, out var payment);
                    SetPaymentDetails(item, payment);
                }
            }

            return pagedResult;
        }

        public override async Task<Reservations?> GetByIdAsync(int id)
        {
            var entity = await Context.Reservations
                .Include(r => r.Table)
                    .ThenInclude(t => t.Locale)
                        .ThenInclude(l => l.Workers)
                .Include(r => r.User)
                .FirstOrDefaultAsync(r => r.Id == id);

            if (entity == null)
                return null;

            if (!CanAccessReservation(entity))
                return null;

            var dto = MapToResponse(entity);
            var payment = await Context.Payments
                .AsNoTracking()
                .Where(p => p.ReservationId == id && (p.Status == PaymentStatus.Completed || p.Status == PaymentStatus.Refunded))
                .OrderByDescending(p => p.Status == PaymentStatus.Refunded)
                .ThenByDescending(p => p.CompletedAt ?? p.CreatedAt)
                .ThenByDescending(p => p.Id)
                .FirstOrDefaultAsync();

            SetPaymentDetails(dto, payment);

            return dto;
        }

        private static void SetPaymentDetails(Reservations dto, Payment? payment)
        {
            dto.ReservationPrice = payment?.AmountKm ?? dto.ReservationPrice;
            dto.IsPaid = payment?.Status == PaymentStatus.Completed;
            dto.PaidAmountKm = dto.IsPaid ? payment!.AmountKm : null;
            dto.RefundedAmountKm = payment?.Status == PaymentStatus.Refunded ? payment.AmountKm : null;
            dto.PaidAt = payment?.CompletedAt;
            dto.RefundedAt = payment?.RefundedAt;
        }

        public async Task<PaymentSummary> GetPaymentSummaryAsync(PaymentSummarySearchObject search)
        {
            if (!_currentUser.IsAdmin && _currentUser.Role != RoleNames.Vlasnik)
                throw new ForbiddenException("Nemate dozvolu za pregled izvještaja o plaćanju.");

            if (search.From.HasValue)
                ReservationTime.EnsureSupportedDate(search.From.Value);
            if (search.To.HasValue)
                ReservationTime.EnsureSupportedDate(search.To.Value);

            var to = search.To?.Date ?? LocalClock.Now.Date;
            var from = search.From?.Date ?? to.AddDays(-29);
            if (to < from)
                throw new UserException("Datum do ne smije biti prije datuma od.");

            if (!_currentUser.IsAdmin && search.LocaleId.HasValue &&
                !await Context.Locales.AnyAsync(l => l.Id == search.LocaleId.Value && l.OwnerId == _currentUser.UserId))
                throw new ForbiddenException("Nemate dozvolu za pregled plaćanja ovog lokala.");

            var startUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(from, DateTimeKind.Unspecified), TimeZoneInfo.Local);
            var endUtc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(to.AddDays(1), DateTimeKind.Unspecified), TimeZoneInfo.Local);
            var payments = Context.Payments.AsNoTracking();
            // Select one effective locale per payment; no join/concat can duplicate a payment.
            var locales = Context.Locales.AsNoTracking();
            if (!_currentUser.IsAdmin)
                locales = locales.Where(l => l.OwnerId == _currentUser.UserId);
            if (search.LocaleId.HasValue)
                locales = locales.Where(l => l.Id == search.LocaleId.Value);
            payments = payments.Where(p => locales.Any(l => l.Id ==
                (p.Reservation != null ? (int?)p.Reservation.Table.LocaleId :
                    Context.Tables.Where(t => t.Id == p.TableId).Select(t => (int?)t.LocaleId).FirstOrDefault())));

            return await payments.GroupBy(p => 1).Select(g => new PaymentSummary
            {
                TotalCollectedKm = g.Sum(p =>
                    (p.Status == PaymentStatus.Completed || p.Status == PaymentStatus.Refunded) &&
                    p.CompletedAt >= startUtc && p.CompletedAt < endUtc ? p.AmountKm : 0m),
                TotalRefundedKm = g.Sum(p => p.Status == PaymentStatus.Refunded &&
                    p.RefundedAt >= startUtc && p.RefundedAt < endUtc ? p.AmountKm : 0m)
            }).SingleOrDefaultAsync() ?? new PaymentSummary();
        }

        private bool CanAccessReservation(Reservation reservation)
        {
            if (_currentUser.IsAdmin)
                return true;

            if (_currentUser.Role == RoleNames.Vlasnik)
                return reservation.Table.Locale.OwnerId == _currentUser.UserId;

            if (_currentUser.Role == RoleNames.Radnik)
                return reservation.Table.Locale.Workers.Any(worker =>
                    worker.UserId == _currentUser.UserId && !worker.IsDeleted);

            return reservation.UserId == _currentUser.UserId;
        }

        public async Task<List<TimeSlots>> GetAvailableSlotsAsync(int tableId, DateTime date, int? excludedCheckoutId = null)
        {
            ReservationTime.EnsureSupportedDate(date);

            // Bez excludedCheckoutId ovo je prikaz termina prijavljenom gostu, pa se njegovi aktivni checkouti ne računaju kao zauzeti.
            // IsAvailableAsync uvijek šalje excludedCheckoutId, pa ta putanja ne čita trenutnog korisnika i radi i u pozadinskom poslu.
            int? viewerId = excludedCheckoutId.HasValue ? null : _currentUser.UserId;

            var localeEntity = await Context.Tables.OnLayout()
                .Where(x => x.Id == tableId).Select(x => x.Locale).AsNoTracking().FirstOrDefaultAsync();

            if (localeEntity == null)
            {
                _logger.LogWarning("Cannot fetch available slots because locale was not found. TableId: {TableId}", tableId);
                throw new UserException("Lokal nije pronađen!");
            }

            if (localeEntity.IsDeleted)
                throw new UserException("Lokal je deaktiviran. Rezervacije nisu dostupne.");

            if (localeEntity.StartOfWorkingHours == localeEntity.EndOfWorkingHours)
                throw new UserException("Početak i kraj radnog vremena ne mogu biti isti.");
            if (!double.IsFinite(localeEntity.LengthOfReservation) || localeEntity.LengthOfReservation < 0.5 ||
                localeEntity.LengthOfReservation > 5 || localeEntity.LengthOfReservation * 2 != Math.Truncate(localeEntity.LengthOfReservation * 2))
                throw new UserException(ReservationDurationMessages.InvalidValue);

            var open = ReservationTime.GetStart(date, localeEntity.StartOfWorkingHours);
            var close = ReservationTime.GetEnd(date, localeEntity.StartOfWorkingHours, localeEntity.EndOfWorkingHours);
            var slotLength = TimeSpan.FromHours(localeEntity.LengthOfReservation);
            var from = date.Date.AddDays(-1);
            var until = date.Date.AddDays(2);

            // Include adjacent start dates: an occupied interval may cross either midnight.
            var reserved = await Context.Reservations.AsNoTracking()
                .Where(r => r.TableId == tableId &&
                            r.ReservationDate >= from && r.ReservationDate < until &&
                            r.ReservationState != CancelledReservationState.StateName)
                .Select(r => new { r.ReservationDate, r.StartTime, r.EndTime }).ToListAsync();
            var checkouts = await Context.Payments.AsNoTracking()
                .ActiveCheckouts(_payPalOptions.Value.CheckoutHoldMinutes)
                .Where(p => p.TableId == tableId &&
                    (!excludedCheckoutId.HasValue || p.Id != excludedCheckoutId.Value) &&
                    (!viewerId.HasValue || p.UserId != viewerId.Value) &&
                    p.ReservationDate >= from && p.ReservationDate < until &&
                    p.StartTime.HasValue && p.EndTime.HasValue)
                .Select(p => new { p.ReservationDate, p.StartTime, p.EndTime }).ToListAsync();
            var occupied = reserved.Select(r =>
                (Start: ReservationTime.GetStart(r.ReservationDate, r.StartTime),
                 End: ReservationTime.GetEnd(r.ReservationDate, r.StartTime, r.EndTime)))
                .Concat(checkouts.Select(p =>
                    (Start: ReservationTime.GetStart(p.ReservationDate!.Value, p.StartTime!.Value),
                     End: ReservationTime.GetEnd(p.ReservationDate!.Value, p.StartTime!.Value, p.EndTime!.Value))))
                .ToList();
            var now = LocalClock.Now;
            var slots = new List<TimeSlots>();
            for (var start = open; start + slotLength <= close; start += slotLength)
            {
                var end = start + slotLength;
                if (start <= now || occupied.Any(interval => start < interval.End && interval.Start < end))
                    continue;
                slots.Add(new TimeSlots
                {
                    ReservationDate = start.Date,
                    Start = start.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
                    End = end.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
                });
            }

            _logger.LogDebug("Available slots fetched. TableId: {TableId}, Count: {Count}", tableId, slots.Count);
            return slots;
        }

        public async Task CancelReservationAsync(int id, string reason)
        {
            _logger.LogWarning("Cancelling reservation. ReservationId: {ReservationId}", id);
            var reservation = await Context.Reservations
                .Include(x => x.Table)
                    .ThenInclude(x => x.Locale)
                        .ThenInclude(x => x.Workers)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (reservation == null)
            {
                _logger.LogWarning("Cannot cancel reservation because it was not found. ReservationId: {ReservationId}", id);
                throw new NotFoundException("Rezervacija nije pronađena.");
            }

            if (string.IsNullOrWhiteSpace(reason))
            {
                throw new UserException("Razlog otkazivanja je obavezan.");
            }

            reason = reason.Trim();
            if (reason.Length > 500)
            {
                throw new UserException("Razlog otkazivanja može imati najviše 500 karaktera.");
            }

            if (IsLocaleStaff)
            {
                await _localeAccessService.EnsureCanManageLocaleAsync(reservation.Table.LocaleId);
            }
            else if (reservation.UserId != _currentUser.UserId)
            {
                throw new UserException("Možete otkazati samo vlastitu rezervaciju.");
            }
            else if (ReservationTime.HasStarted(reservation.ReservationDate, reservation.StartTime))
            {
                throw new UserException("Rezervaciju možete otkazati samo prije početka termina.");
            }

            var state = GetStateMachine(reservation.ReservationState);
            await state.CancelAsync(id, reason, _currentUser.UserId);
            _logger.LogWarning("Reservation cancelled successfully. ReservationId: {ReservationId}", id);
        }

        public override Task<Reservations> CreateAsync(ReservationInsertRequest request)
        {
            throw new UserException("Rezervacija se kreira tek nakon uspješnog plaćanja. Pokrenite plaćanje za odabrani stol i termin.");
        }

        public async Task<Reservations> ConfirmAsync(int id)
        {
            var reservation = await Context.Reservations
                .Include(x => x.Table)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (reservation == null)
            {
                throw new NotFoundException("Rezervacija nije pronađena.");
            }

            await _localeAccessService.EnsureCanManageLocaleAsOwnerAsync(reservation.Table.LocaleId);

            var state = GetStateMachine(reservation.ReservationState);
            return await state.ConfirmAsync(id, _currentUser.UserId);
        }

        public async Task<Reservations> CompleteAsync(int id)
        {
            var reservation = await Context.Reservations
                .Include(x => x.Table)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (reservation == null)
            {
                throw new NotFoundException("Rezervacija nije pronađena.");
            }

            await _localeAccessService.EnsureCanManageLocaleAsOwnerAsync(reservation.Table.LocaleId);

            var state = GetStateMachine(reservation.ReservationState);
            return await state.CompleteAsync(id);
        }

        public async Task<List<string>> GetAllowedActionsAsync(int id)
        {
            var reservation = await Context.Reservations
                .Include(x => x.Table)
                    .ThenInclude(x => x.Locale)
                        .ThenInclude(x => x.Workers)
                .FirstOrDefaultAsync(x => x.Id == id);
            if (reservation == null)
            {
                throw new NotFoundException("Rezervacija nije pronađena.");
            }

            if (!CanAccessReservation(reservation))
                throw new ForbiddenException("Nemate dozvolu za pregled ove rezervacije.");

            var actions = GetStateMachine(reservation.ReservationState).GetAllowedActions();

            if (!_currentUser.IsAdmin && _currentUser.Role != RoleNames.Vlasnik)
            {
                actions.Remove(nameof(BaseReservationState.ConfirmAsync));
                actions.Remove(nameof(BaseReservationState.CompleteAsync));
            }
            if (!ReservationTime.HasStarted(reservation.ReservationDate, reservation.StartTime))
                actions.Remove(nameof(BaseReservationState.CompleteAsync));
            return actions;
        }

        private bool IsLocaleStaff =>
            _currentUser.IsAdmin || _currentUser.Role == RoleNames.Vlasnik || _currentUser.Role == RoleNames.Radnik;

        public async Task ProcessAutomaticTransitionsAsync(DateTime localNow)
        {
            var date = localNow.Date;
            var time = TimeOnly.FromDateTime(localNow);
            var overduePendingIds = await Context.Reservations
                .AsNoTracking()
                .Where(r =>
                    r.ReservationState == PendingReservationState.StateName &&
                    (r.ReservationDate.Date < date ||
                     (r.ReservationDate.Date == date && r.StartTime <= time)))
                .OrderBy(r => r.Id)
                .Select(r => r.Id)
                .ToListAsync();

            foreach (var id in overduePendingIds)
            {
                try
                {
                    var state = GetStateMachine(PendingReservationState.StateName);
                    await state.CancelBySystemAsync(
                        id,
                        "Automatski otkazana: nije potvrđena do termina");
                    _logger.LogInformation(
                        "Automatically cancelled overdue pending reservation {ReservationId}.",
                        id);
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogInformation(
                        ex,
                        "Skipped automatic cancellation for reservation {ReservationId} because its state changed.",
                        id);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Error automatically cancelling reservation {ReservationId}. Skipping until next cycle.",
                        id);
                }
            }

            var overdueConfirmedIds = await Context.Reservations
                .AsNoTracking()
                .Where(r =>
                    r.ReservationState == ConfirmedReservationState.StateName &&
                    (r.ReservationDate.Date.AddDays(r.EndTime < r.StartTime ? 1 : 0) < date ||
                     (r.ReservationDate.Date.AddDays(r.EndTime < r.StartTime ? 1 : 0) == date && r.EndTime <= time)))
                .OrderBy(r => r.Id)
                .Select(r => r.Id)
                .ToListAsync();

            foreach (var id in overdueConfirmedIds)
            {
                try
                {
                    var state = GetStateMachine(ConfirmedReservationState.StateName);
                    await state.CompleteBySystemAsync(id);
                    _logger.LogInformation(
                        "Automatically completed overdue confirmed reservation {ReservationId}.",
                        id);
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogInformation(
                        ex,
                        "Skipped automatic completion for reservation {ReservationId} because its state changed.",
                        id);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Error automatically completing reservation {ReservationId}. Skipping until next cycle.",
                        id);
                }
            }
        }

        private BaseReservationState GetStateMachine(string stateName)
        {
            return new BaseReservationState(Context, _mapper, _serviceProvider).GetReservationState(stateName);
        }
    }
}
