using Microsoft.EntityFrameworkCore;
using Nurtura.Core.Entities;

namespace Nurtura.Core.Services;

// The mother's side of booking: free slots by topic, professional profiles, and sending a request.
// Methods that take a userId work only with the logged-in mother's own profile, babies and records.
public class BookingService
{
    private readonly INurturaDbContext _db;

    public BookingService(INurturaDbContext db)
    {
        _db = db;
    }

    public static bool IsBabyTopic(Topic topic) => topic is Topic.BabySleep or Topic.BabyFeeding;

    public static DateTime SlotStart(DateOnly date, int hour) => date.ToDateTime(new TimeOnly(hour, 0));

    // Poland time she has to wait for: the professional must confirm by 2 hours before the start.
    public static DateTime ConfirmBy(DateOnly date, int hour) => SlotStart(date, hour) - Appointment.ConfirmBefore;

    // Free slots for the topic, grouped by day: open, of an approved and active professional who covers the topic
    // (and speaks the language, when one is chosen), starting 12 hours to 4 weeks from now, with no
    // active appointment, and not at an hour where she already has an appointment.
    // When rescheduling, the hour of the appointment being replaced does not count as taken.
    // Null when the user has no mother profile.
    public async Task<IReadOnlyList<FreeSlotDay>?> GetFreeSlotsAsync(
        string userId,
        Topic topic,
        Language? language,
        int? rescheduleId = null,
        CancellationToken cancellationToken = default)
    {
        var motherId = await GetMotherIdAsync(userId, cancellationToken);
        if (motherId is null)
        {
            return null;
        }

        await AppointmentExpiry.ExpireOverdueAsync(_db, cancellationToken);

        var now = PolandTime.Now;
        var busy = (await GetActiveAsync(motherId.Value, rescheduleId, cancellationToken))
            .Select(a => (a.Date, a.Hour))
            .ToHashSet();
        var slots = await GetCandidateSlotsAsync(topic, language, null, now, cancellationToken);

        return slots
            .Where(s => !busy.Contains((s.Date, s.Hour)))
            .GroupBy(s => s.Date)
            .Select(g => new FreeSlotDay(g.Key, g.ToList()))
            .ToList();
    }

    // Her appointment to reschedule: requested or confirmed and its chat room not yet open. Null otherwise.
    public async Task<RescheduleInfo?> GetRescheduleAsync(string userId, int appointmentId, CancellationToken cancellationToken = default)
    {
        var motherId = await GetMotherIdAsync(userId, cancellationToken);
        if (motherId is null)
        {
            return null;
        }

        await AppointmentExpiry.ExpireOverdueAsync(_db, cancellationToken);

        var row = await (
                from a in _db.Appointments
                where a.Id == appointmentId && a.MotherProfileId == motherId && Appointment.ActiveStatuses.Contains(a.Status)
                join s in _db.AvailabilitySlots on a.AvailabilitySlotId equals s.Id
                join p in _db.ProfessionalProfiles on s.ProfessionalProfileId equals p.Id
                select new { a.Id, s.Date, s.StartHour, a.Topic, ProfessionalId = p.Id, p.DisplayName, a.Status, a.ConcernText, a.BabyId })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null || !ConsultationRoom.BeforeOpening(row.Date, row.StartHour, PolandTime.Now))
        {
            return null;
        }

        return new RescheduleInfo(
            row.Id, row.Date, row.StartHour, row.Topic, row.ProfessionalId, row.DisplayName,
            row.Status == AppointmentStatus.Confirmed, row.ConcernText, row.BabyId);
    }

    // An approved and active professional's profile; null for any other id.
    public async Task<ProfessionalDetails?> GetProfessionalAsync(int profileId, CancellationToken cancellationToken = default)
    {
        var profile = await _db.ProfessionalProfiles
            .Where(p => p.Id == profileId && p.ApprovalStatus == ApprovalStatus.Approved && p.IsActive)
            .Select(p => new { p.Id, p.DisplayName, p.ProfessionalType, p.Bio })
            .SingleOrDefaultAsync(cancellationToken);
        if (profile is null)
        {
            return null;
        }

        var topics = await _db.ProfessionalCategories
            .Where(c => c.ProfessionalProfileId == profileId)
            .Select(c => c.Category)
            .ToListAsync(cancellationToken);
        var languages = await _db.ProfessionalLanguages
            .Where(l => l.ProfessionalProfileId == profileId)
            .OrderBy(l => l.Id)
            .Select(l => l.Language)
            .ToListAsync(cancellationToken);

        return new ProfessionalDetails(
            profile.Id,
            profile.DisplayName,
            profile.ProfessionalType,
            topics.Order().ToList(),
            languages,
            profile.Bio);
    }

    // The request page for a slot. Null when the user has no mother profile or the slot does not exist
    // for this topic at all; Problem is set when it exists but she cannot request it now.
    public async Task<BookingRequestPage?> GetRequestPageAsync(
        string userId,
        int slotId,
        Topic topic,
        int? rescheduleId = null,
        CancellationToken cancellationToken = default)
    {
        var motherId = await GetMotherIdAsync(userId, cancellationToken);
        if (motherId is null)
        {
            return null;
        }

        await AppointmentExpiry.ExpireOverdueAsync(_db, cancellationToken);

        var now = PolandTime.Now;
        var slot = (await GetCandidateSlotsAsync(topic, null, slotId, now, cancellationToken)).SingleOrDefault();
        BookingStatus? problem = null;
        if (slot is null)
        {
            // Show the time and professional even though it can no longer be requested.
            slot = await GetSlotAsync(slotId, topic, cancellationToken);
            if (slot is null)
            {
                return null;
            }

            problem = BookingStatus.SlotTaken;
        }
        else
        {
            problem = await CheckMotherAsync(motherId.Value, slot, now, rescheduleId, cancellationToken);
        }

        var babies = await _db.Babies
            .Where(b => b.MotherProfileId == motherId)
            .OrderBy(b => b.BirthDate)
            .ThenBy(b => b.Id)
            .ToListAsync(cancellationToken);

        return new BookingRequestPage(slot, problem, babies);
    }

    // Sends the request: all checks and the optional sharing happen in one transaction. When two mothers
    // request the same slot at the same moment, the unique index lets only one of them in; the other gets SlotTaken.
    public async Task<BookingResult> RequestAsync(
        string userId,
        BookingRequest request,
        CancellationToken cancellationToken = default)
    {
        // Same as the form: "\r\n" counts as one character and is stored as "\n".
        var concern = request.Concern.ReplaceLineEndings("\n").Trim();
        if (concern.Length == 0 || concern.Length > Appointment.ConcernMaxLength)
        {
            return new BookingResult(BookingStatus.Invalid);
        }

        var motherId = await GetMotherIdAsync(userId, cancellationToken);
        if (motherId is null)
        {
            return new BookingResult(BookingStatus.Invalid);
        }

        // The baby the consultation is about: for baby topics one of hers, required when she has any;
        // for other topics none, and nothing of a baby's is shared.
        Baby? baby = null;
        if (IsBabyTopic(request.Topic))
        {
            if (request.BabyId is { } babyId)
            {
                baby = await _db.Babies.SingleOrDefaultAsync(b => b.Id == babyId && b.MotherProfileId == motherId, cancellationToken);
                if (baby is null)
                {
                    return new BookingResult(BookingStatus.Invalid);
                }
            }
            else if (await _db.Babies.AnyAsync(b => b.MotherProfileId == motherId, cancellationToken) || request.ShareBaby)
            {
                return new BookingResult(BookingStatus.Invalid);
            }
        }
        else if (request.BabyId is not null || request.ShareBaby)
        {
            return new BookingResult(BookingStatus.Invalid);
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        await AppointmentExpiry.ExpireOverdueAsync(_db, cancellationToken);

        var now = PolandTime.Now;
        var slot = (await GetCandidateSlotsAsync(request.Topic, null, request.SlotId, now, cancellationToken)).SingleOrDefault();
        if (slot is null)
        {
            return new BookingResult(BookingStatus.SlotTaken);
        }

        if (await CheckMotherAsync(motherId.Value, slot, now, request.RescheduleId, cancellationToken) is { } problem)
        {
            return new BookingResult(problem);
        }

        var utcNow = DateTime.UtcNow;

        // For the notifications: her name, and the user behind each professional.
        var motherName = await _db.MotherProfiles
            .Where(m => m.Id == motherId)
            .Select(m => m.DisplayName)
            .SingleAsync(cancellationToken);
        var professionalUserId = await _db.ProfessionalProfiles
            .Where(p => p.Id == slot.Professional.Id)
            .Select(p => p.UserId)
            .SingleAsync(cancellationToken);

        // Rescheduling: the old appointment is cancelled in the same transaction, only if it is still hers,
        // requested or confirmed, for the same topic and its chat room not yet open. If the new request then fails, the
        // transaction is rolled back and the old appointment stays as it was.
        var old = request.RescheduleId is { } rescheduleId
            ? await (
                    from a in _db.Appointments
                    where a.Id == rescheduleId && a.MotherProfileId == motherId
                    join s in _db.AvailabilitySlots on a.AvailabilitySlotId equals s.Id
                    join p in _db.ProfessionalProfiles on s.ProfessionalProfileId equals p.Id
                    select new { a.Id, s.Date, s.StartHour, ProfessionalId = p.Id, p.UserId })
                .SingleOrDefaultAsync(cancellationToken)
            : null;
        if (request.RescheduleId is { } oldId)
        {
            if (old is null)
            {
                return new BookingResult(BookingStatus.RescheduleGone);
            }

            var (today, hour) = ConsultationRoom.OpeningCutoff(now);
            var cancelled = await _db.Appointments
                .Where(a => a.Id == oldId && a.MotherProfileId == motherId && a.Topic == request.Topic
                    && Appointment.ActiveStatuses.Contains(a.Status)
                    && _db.AvailabilitySlots.Any(s => s.Id == a.AvailabilitySlotId
                        && (s.Date > today || (s.Date == today && s.StartHour > hour))))
                .ExecuteUpdateAsync(
                    set => set
                        .SetProperty(a => a.Status, AppointmentStatus.Cancelled)
                        .SetProperty(a => a.CancelledBy, AppointmentParty.Mother)
                        .SetProperty(a => a.UpdatedAt, utcNow),
                    cancellationToken);
            if (cancelled != 1)
            {
                return new BookingResult(BookingStatus.RescheduleGone);
            }
        }

        var appointment = new Appointment
        {
            MotherProfileId = motherId.Value,
            AvailabilitySlotId = slot.SlotId,
            Topic = request.Topic,
            BabyId = baby?.Id,
            ConcernText = concern,
            Status = AppointmentStatus.Requested,
            CreatedAt = utcNow,
            UpdatedAt = utcNow
        };
        _db.Appointments.Add(appointment);

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Another mother's request for this slot was saved first.
            return new BookingResult(BookingStatus.SlotTaken);
        }

        // The professional hears about it. Moving to another time with the same professional is one
        // "moved" notification; moving to another professional is a cancel for the old one and a request for the new one.
        if (old is not null && old.ProfessionalId == slot.Professional.Id)
        {
            NotificationWriter.Add(
                _db, utcNow, professionalUserId, NotificationType.Rescheduled, appointment.Id, motherName, slot.Date, slot.Hour,
                previousDate: old.Date, previousHour: old.StartHour);
        }
        else
        {
            if (old is not null)
            {
                NotificationWriter.Add(
                    _db, utcNow, old.UserId, NotificationType.CancelledByMother, old.Id, motherName, old.Date, old.StartHour);
            }

            NotificationWriter.Add(
                _db, utcNow, professionalUserId, NotificationType.NewRequest, appointment.Id, motherName, slot.Date, slot.Hour);
        }

        await _db.SaveChangesAsync(cancellationToken);

        // One-tap sharing sets the same shared switch the records already have.
        if (request.ShareCheckIns)
        {
            var today = PolandTime.Today;
            var from = today.AddDays(-(Appointment.ShareDays - 1));
            await _db.DailyCheckIns
                .Where(c => c.MotherProfileId == motherId && !c.IsShared && c.Date >= from && c.Date <= today)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(c => c.IsShared, true).SetProperty(c => c.UpdatedAt, utcNow),
                    cancellationToken);
        }

        if (baby is not null && request.ShareBaby)
        {
            var from = utcNow.AddDays(-Appointment.ShareDays);
            await _db.SleepRecords
                .Where(r => r.BabyId == baby.Id && !r.IsShared && r.StartTime >= from)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(r => r.IsShared, true).SetProperty(r => r.UpdatedAt, utcNow),
                    cancellationToken);
            await _db.FeedingRecords
                .Where(r => r.BabyId == baby.Id && !r.IsShared && r.Time >= from)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(r => r.IsShared, true).SetProperty(r => r.UpdatedAt, utcNow),
                    cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return new BookingResult(BookingStatus.Sent, slot.Professional.DisplayName, ConfirmBy(slot.Date, slot.Hour));
    }

    // The mother-side limits: at most MaxUpcoming upcoming appointments, and none already at that date and hour.
    // The appointment being rescheduled (if any) does not count for either.
    private async Task<BookingStatus?> CheckMotherAsync(
        int motherId,
        FreeSlot slot,
        DateTime now,
        int? rescheduleId,
        CancellationToken cancellationToken)
    {
        var active = await GetActiveAsync(motherId, rescheduleId, cancellationToken);
        if (active.Any(a => a.Date == slot.Date && a.Hour == slot.Hour))
        {
            return BookingStatus.SameTime;
        }

        if (active.Count(a => SlotStart(a.Date, a.Hour) > now) >= Appointment.MaxUpcoming)
        {
            return BookingStatus.TooMany;
        }

        return null;
    }

    // Her requested and confirmed appointments, as slot date and hour, leaving out the one with exceptId.
    private async Task<List<(DateOnly Date, int Hour)>> GetActiveAsync(int motherId, int? exceptId, CancellationToken cancellationToken)
    {
        return (await _db.Appointments
                .Where(a => a.MotherProfileId == motherId && Appointment.ActiveStatuses.Contains(a.Status) && a.Id != exceptId)
                .Join(_db.AvailabilitySlots, a => a.AvailabilitySlotId, s => s.Id, (a, s) => new { s.Date, s.StartHour })
                .ToListAsync(cancellationToken))
            .Select(s => (s.Date, s.StartHour))
            .ToList();
    }

    // Slots that can be requested now for the topic (optionally one slot, optionally a language), never on a Sunday,
    // ordered by time and professional name.
    private async Task<List<FreeSlot>> GetCandidateSlotsAsync(
        Topic topic,
        Language? language,
        int? slotId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var earliest = now + Appointment.MinNotice;
        var latest = now.AddDays(Appointment.MaxDaysAhead);
        var firstDate = DateOnly.FromDateTime(earliest);
        var lastDate = DateOnly.FromDateTime(latest);

        var query = _db.AvailabilitySlots
            .Where(s => s.IsOpen && s.Date >= firstDate && s.Date <= lastDate
                && !_db.Appointments.Any(a => a.AvailabilitySlotId == s.Id && Appointment.ActiveStatuses.Contains(a.Status))
                && _db.ProfessionalCategories.Any(c => c.ProfessionalProfileId == s.ProfessionalProfileId && c.Category == topic));
        if (slotId is not null)
        {
            query = query.Where(s => s.Id == slotId);
        }

        if (language is not null)
        {
            query = query.Where(s => _db.ProfessionalLanguages
                .Any(l => l.ProfessionalProfileId == s.ProfessionalProfileId && l.Language == language));
        }

        var rows = await query
            .Join(
                _db.ProfessionalProfiles.Where(p => p.ApprovalStatus == ApprovalStatus.Approved && p.IsActive),
                s => s.ProfessionalProfileId,
                p => p.Id,
                (s, p) => new { s.Id, s.Date, s.StartHour, ProfessionalId = p.Id, p.DisplayName, p.ProfessionalType })
            .ToListAsync(cancellationToken);

        rows = rows
            .Where(r => !AvailabilitySlot.IsDayOff(r.Date)
                && SlotStart(r.Date, r.StartHour) >= earliest && SlotStart(r.Date, r.StartHour) <= latest)
            .ToList();

        var languages = await GetLanguagesAsync(rows.Select(r => r.ProfessionalId).Distinct().ToList(), cancellationToken);
        return rows
            .OrderBy(r => r.Date)
            .ThenBy(r => r.StartHour)
            .ThenBy(r => r.DisplayName)
            .Select(r => new FreeSlot(
                r.Id,
                r.Date,
                r.StartHour,
                new ProfessionalCard(r.ProfessionalId, r.DisplayName, r.ProfessionalType, languages[r.ProfessionalId])))
            .ToList();
    }

    // A slot of an approved and active professional who covers the topic, whatever its state; for showing it on the request page.
    private async Task<FreeSlot?> GetSlotAsync(int slotId, Topic topic, CancellationToken cancellationToken)
    {
        var row = await _db.AvailabilitySlots
            .Where(s => s.Id == slotId
                && _db.ProfessionalCategories.Any(c => c.ProfessionalProfileId == s.ProfessionalProfileId && c.Category == topic))
            .Join(
                _db.ProfessionalProfiles.Where(p => p.ApprovalStatus == ApprovalStatus.Approved && p.IsActive),
                s => s.ProfessionalProfileId,
                p => p.Id,
                (s, p) => new { s.Id, s.Date, s.StartHour, ProfessionalId = p.Id, p.DisplayName, p.ProfessionalType })
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null)
        {
            return null;
        }

        var languages = await GetLanguagesAsync([row.ProfessionalId], cancellationToken);
        return new FreeSlot(
            row.Id,
            row.Date,
            row.StartHour,
            new ProfessionalCard(row.ProfessionalId, row.DisplayName, row.ProfessionalType, languages[row.ProfessionalId]));
    }

    private async Task<Dictionary<int, IReadOnlyList<Language>>> GetLanguagesAsync(
        List<int> profileIds,
        CancellationToken cancellationToken)
    {
        var rows = await _db.ProfessionalLanguages
            .Where(l => profileIds.Contains(l.ProfessionalProfileId))
            .OrderBy(l => l.Id)
            .Select(l => new { l.ProfessionalProfileId, l.Language })
            .ToListAsync(cancellationToken);
        return profileIds.ToDictionary(
            id => id,
            id => (IReadOnlyList<Language>)rows.Where(r => r.ProfessionalProfileId == id).Select(r => r.Language).ToList());
    }

    private async Task<int?> GetMotherIdAsync(string userId, CancellationToken cancellationToken)
    {
        return await _db.MotherProfiles
            .Where(m => m.UserId == userId)
            .Select(m => (int?)m.Id)
            .SingleOrDefaultAsync(cancellationToken);
    }
}
