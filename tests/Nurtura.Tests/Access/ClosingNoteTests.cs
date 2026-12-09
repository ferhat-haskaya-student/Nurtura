using System.Net;
using Microsoft.EntityFrameworkCore;
using Nurtura.Core;
using Nurtura.Core.Entities;
using Nurtura.Core.Services;
using Nurtura.Tests.Infrastructure;

namespace Nurtura.Tests.Access;

// The closing note and the consultation page (design doc, "Closing note and past consultations"): only the
// professional of that appointment writes the note, only after the session has ended (end of the hour or End
// session), 1 to 2000 characters. The first save completes the appointment and notifies the mother once; she can
// edit it for 24 hours, and edits notify nobody. Only the two people of the appointment open the consultation page.
// The tests set the app's clock themselves. Every refusal also checks that nothing in the database changed, and
// the service is called directly as well, so its own checks are tested without the role filter and the form.
public sealed class ClosingNoteTests(NurturaAppFactory factory) : IntegrationTest(factory)
{
    // The tests' session: a weekday in the near future, 14:00-15:00 Poland time.
    private const int SessionHour = 14;

    private const string ProfessionalIndex = "/Professional/Appointments";

    private static readonly DateOnly NoteDay = Weekday(PolandTime.Today.AddDays(2));

    private static DateOnly Weekday(DateOnly date)
    {
        while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            date = date.AddDays(1);
        }

        return date;
    }

    // Mother A's confirmed appointment with P2 on NoteDay at 14:00.
    private Task<int> SeedRoomAsync() =>
        Data.AddAppointmentAsync(Users.A.ProfileId, Users.P2.ProfileId, NoteDay, AppointmentStatus.Confirmed, hour: SessionHour);

    // Sets the app's clock to NoteDay at this Poland time.
    private void At(int hour, int minute, int second = 0) => Factory.Clock.SetPoland(NoteDay, new TimeOnly(hour, minute, second));

    // Sets the app's clock to this exact UTC moment (so "24 hours later" stays exact across a clock change).
    private void AtUtc(DateTime utc)
    {
        var local = PolandTime.ToLocal(utc);
        Factory.Clock.SetPoland(DateOnly.FromDateTime(local), TimeOnly.FromDateTime(local));
    }

    private static DateTime Utc(int hour, int minute, int second = 0)
    {
        Assert.True(PolandTime.TryToUtc(NoteDay, new TimeOnly(hour, minute, second), out var utc));
        return utc;
    }

    // The professional's closing note form, as the page posts it.
    private static Task<HttpResponseMessage> SaveAsync(AppClient client, int appointmentId, string text) =>
        client.PostAsync("/Professional/Appointments/ClosingNote", new()
        {
            ["Id"] = appointmentId.ToString(),
            ["Text"] = text
        });

    private Task<NoteSaveResult> ServiceSaveAsync(string userId, int appointmentId, string text) =>
        Data.ServiceAsync<ConsultationService, NoteSaveResult>(s => s.SaveNoteAsync(userId, appointmentId, text));

    // P2 writes the note through the page; it is saved and she is sent to the consultation page.
    private async Task SaveAsP2Async(int appointmentId, string text)
    {
        using var p2 = await SignInAsync(Users.P2.Email);
        AssertRedirectTo(await SaveAsync(p2, appointmentId, text), $"/Professional/Appointments/Consultation/{appointmentId}");
    }

    private static void AssertRedirectTo(HttpResponseMessage response, string path)
    {
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!;
        Assert.Equal(path, location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString, ignoreCase: true);
    }

    // The call is refused and nothing in the notes, the appointments or the notifications changed.
    private async Task AssertRefusedAsync(Func<Task> call)
    {
        var before = await SnapshotAsync();
        await call();
        Assert.Equal(before, await SnapshotAsync());
    }

    // The form is refused: P2 is sent back to Appointments ("can't change"), nothing changed.
    private Task AssertFormRefusedAsync(AppClient client, int appointmentId, string text) =>
        AssertRefusedAsync(async () => AssertRedirectTo(await SaveAsync(client, appointmentId, text), ProfessionalIndex));

    // A mother or the admin: the Professional area itself is closed to her, nothing changed.
    private Task AssertAccessDeniedAsync(AppClient client, int appointmentId, string text) =>
        AssertRefusedAsync(async () => AssertRedirect(await SaveAsync(client, appointmentId, text), "/Account/AccessDenied"));

    private Task AssertServiceRefusedAsync(string userId, int appointmentId, string text) =>
        AssertRefusedAsync(async () => Assert.Equal(NoteSaveResult.NotAllowed, await ServiceSaveAsync(userId, appointmentId, text)));

    // Every closing note, every appointment's status and every notification, as one comparable string.
    private Task<string> SnapshotAsync() =>
        Data.DbAsync(async db =>
        {
            var notes = await db.ConsultationNotes.AsNoTracking().OrderBy(n => n.Id).ToListAsync();
            var appointments = await db.Appointments.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
            var notifications = await db.Notifications.AsNoTracking().OrderBy(n => n.Id).ToListAsync();
            return string.Join("\n", notes
                .Select(n => $"N|{n.Id}|{n.AppointmentId}|{n.Text}|{n.CreatedAt:O}|{n.UpdatedAt:O}")
                .Concat(appointments.Select(a => $"A|{a.Id}|{a.Status}|{a.UpdatedAt:O}"))
                .Concat(notifications.Select(n => $"X|{n.Id}|{n.UserId}|{n.Type}|{n.AppointmentId}")));
        });

    private Task<ConsultationNote?> NoteAsync(int appointmentId) =>
        Data.DbAsync(db => db.ConsultationNotes.AsNoTracking().SingleOrDefaultAsync(n => n.AppointmentId == appointmentId));

    private Task<Appointment> AppointmentAsync(int appointmentId) =>
        Data.DbAsync(db => db.Appointments.AsNoTracking().SingleAsync(a => a.Id == appointmentId));

    private Task<List<Notification>> NotificationsAsync() =>
        Data.DbAsync(db => db.Notifications.AsNoTracking().OrderBy(n => n.Id).ToListAsync());

    // --- Only the professional of that appointment ---

    [Fact]
    public async Task SaveNote_OtherProfessional_Refused()
    {
        var room = await SeedRoomAsync();
        At(15, 0);
        using var p1 = await SignInAsync(Users.P1.Email);

        await AssertFormRefusedAsync(p1, room, TestData.Marker("ByP1"));
        await AssertServiceRefusedAsync(Users.P1.UserId, room, TestData.Marker("ByP1"));

        var text = TestData.Marker("ByP2");
        await SaveAsP2Async(room, text);
        Assert.Equal(text, (await NoteAsync(room))!.Text);
    }

    [Fact]
    public async Task SaveNote_Mother_Refused()
    {
        var room = await SeedRoomAsync();
        At(15, 0);
        using var a = await SignInAsync(Users.A.Email);
        using var b = await SignInAsync(Users.B.Email);

        // Her own appointment's mother and another mother.
        await AssertAccessDeniedAsync(a, room, TestData.Marker("ByA"));
        await AssertAccessDeniedAsync(b, room, TestData.Marker("ByB"));
        await AssertServiceRefusedAsync(Users.A.UserId, room, TestData.Marker("ByA"));
        await AssertServiceRefusedAsync(Users.B.UserId, room, TestData.Marker("ByB"));

        var text = TestData.Marker("ByP2");
        await SaveAsP2Async(room, text);
        Assert.Equal(text, (await NoteAsync(room))!.Text);
    }

    [Fact]
    public async Task SaveNote_Admin_Refused()
    {
        var room = await SeedRoomAsync();
        At(15, 0);
        using var admin = await SignInAsync(Users.AdminEmail);
        var adminId = await Data.DbAsync(db => db.Users.Where(u => u.Email == Users.AdminEmail).Select(u => u.Id).SingleAsync());

        await AssertAccessDeniedAsync(admin, room, TestData.Marker("ByAdmin"));
        await AssertServiceRefusedAsync(adminId, room, TestData.Marker("ByAdmin"));

        var text = TestData.Marker("ByP2");
        await SaveAsP2Async(room, text);
        Assert.Equal(text, (await NoteAsync(room))!.Text);
    }

    // --- Only after the session has ended ---

    [Fact]
    public async Task SaveNote_BeforeSessionEnds_Refused()
    {
        var room = await SeedRoomAsync();

        foreach (var (minute, second) in new[] { (10, 0), (59, 59) })
        {
            At(SessionHour, minute, second);
            using var p2 = await SignInAsync(Users.P2.Email);
            AssertRedirectTo(await p2.GetAsync($"/Professional/Appointments/ClosingNote/{room}"), ProfessionalIndex);
            await AssertFormRefusedAsync(p2, room, TestData.Marker("Early"));
            await AssertServiceRefusedAsync(Users.P2.UserId, room, TestData.Marker("Early"));
        }

        At(15, 0);
        var text = TestData.Marker("AfterEnd");
        await SaveAsP2Async(room, text);
        var note = (await NoteAsync(room))!;
        Assert.Equal(text, note.Text);
        Assert.Equal(Utc(15, 0), note.CreatedAt);
    }

    [Fact]
    public async Task SaveNote_AfterEarlyEndSession_Allowed()
    {
        var room = await SeedRoomAsync();
        At(14, 20);
        Assert.NotNull(await Data.ServiceAsync<ChatService, ChatRoomInfo?>(s => s.EndSessionAsync(Users.A.UserId, room)));

        // Still inside the hour, but the session is over.
        At(14, 21);
        var text = TestData.Marker("AfterEndSession");
        await SaveAsP2Async(room, text);
        var note = (await NoteAsync(room))!;
        Assert.Equal(text, note.Text);
        Assert.Equal(Utc(14, 21), note.CreatedAt);
    }

    // --- 1 to 2000 characters ---

    [Fact]
    public async Task SaveNote_EmptyOrOver2000_Refused()
    {
        var room = await SeedRoomAsync();
        At(15, 0);
        using var p2 = await SignInAsync(Users.P2.Email);
        var tooLong = TestData.Marker("Over").PadRight(ConsultationNote.TextMaxLength + 1, 'x');
        Assert.Equal(2001, tooLong.Length);

        foreach (var text in new[] { "", "   \n  ", tooLong })
        {
            // The form comes back with its error; nothing is saved.
            await AssertRefusedAsync(async () => Assert.Equal(HttpStatusCode.OK, (await SaveAsync(p2, room, text)).StatusCode));
            await AssertServiceRefusedAsync(Users.P2.UserId, room, text);
        }

        var longest = TestData.Marker("Max").PadRight(ConsultationNote.TextMaxLength, 'x');
        Assert.Equal(2000, longest.Length);
        await SaveAsP2Async(room, longest);
        Assert.Equal(longest, (await NoteAsync(room))!.Text);
    }

    [Fact]
    public async Task SaveNote_OneCharacter_Allowed()
    {
        var room = await SeedRoomAsync();
        At(15, 0);

        await SaveAsP2Async(room, "x");

        Assert.Equal("x", (await NoteAsync(room))!.Text);
    }

    // --- First save ---

    [Fact]
    public async Task SaveNote_FirstSave_CompletesAndNotifiesMotherOnce()
    {
        var room = await SeedRoomAsync();
        At(15, 0);
        Assert.Empty(await NotificationsAsync());

        await SaveAsP2Async(room, TestData.Marker("Note"));

        var appointment = await AppointmentAsync(room);
        Assert.Equal(AppointmentStatus.Completed, appointment.Status);
        Assert.Equal(Utc(15, 0), appointment.UpdatedAt);

        var notification = Assert.Single(await NotificationsAsync());
        Assert.Equal(Users.A.UserId, notification.UserId);
        Assert.Equal(NotificationType.ClosingNoteWritten, notification.Type);
        Assert.Equal(room, notification.AppointmentId);
        Assert.Equal(Users.P2.DisplayName, notification.OtherName);

        // Created at the same moment as the note, from the app's (test) clock.
        var note = (await NoteAsync(room))!;
        Assert.Equal(note.CreatedAt, notification.CreatedAt);
        Assert.Equal(Utc(15, 0), notification.CreatedAt);
    }

    // --- Edit for 24 hours ---

    [Fact]
    public async Task EditNote_Within24Hours_UpdatedWithoutNotification()
    {
        var room = await SeedRoomAsync();
        At(15, 0);
        await SaveAsP2Async(room, TestData.Marker("First"));
        var created = (await NoteAsync(room))!.CreatedAt;

        var lastSecond = created + ConsultationNote.EditWindow - TimeSpan.FromSeconds(1);
        AtUtc(lastSecond);
        var edited = TestData.Marker("Edited");
        await SaveAsP2Async(room, edited);

        var note = (await NoteAsync(room))!;
        Assert.Equal(edited, note.Text);
        Assert.Equal(created, note.CreatedAt);
        Assert.Equal(lastSecond, note.UpdatedAt);
        Assert.Single(await NotificationsAsync());
        Assert.Equal(AppointmentStatus.Completed, (await AppointmentAsync(room)).Status);
    }

    [Fact]
    public async Task EditNote_After24Hours_Refused()
    {
        var room = await SeedRoomAsync();
        At(15, 0);
        var text = TestData.Marker("First");
        await SaveAsP2Async(room, text);
        var created = (await NoteAsync(room))!.CreatedAt;

        AtUtc(created + ConsultationNote.EditWindow);
        using var p2 = await SignInAsync(Users.P2.Email);
        AssertRedirectTo(await p2.GetAsync($"/Professional/Appointments/ClosingNote/{room}"), ProfessionalIndex);
        await AssertFormRefusedAsync(p2, room, TestData.Marker("TooLate"));
        await AssertServiceRefusedAsync(Users.P2.UserId, room, TestData.Marker("TooLate"));

        var note = (await NoteAsync(room))!;
        Assert.Equal(text, note.Text);
        Assert.Equal(created, note.UpdatedAt);
    }

    // --- The consultation page ---

    [Fact]
    public async Task ConsultationPage_OnlyTheTwoPeople()
    {
        var room = await SeedRoomAsync();
        At(15, 0);
        var text = TestData.Marker("Note");
        await SaveAsP2Async(room, text);
        var motherPage = $"/Mother/Appointments/Consultation/{room}";
        var professionalPage = $"/Professional/Appointments/Consultation/{room}";

        using var a = await SignInAsync(Users.A.Email);
        using var p2 = await SignInAsync(Users.P2.Email);
        Assert.Contains(text, await a.GetHtmlAsync(motherPage));
        Assert.Contains(text, await p2.GetHtmlAsync(professionalPage));

        using var b = await SignInAsync(Users.B.Email);
        using var p1 = await SignInAsync(Users.P1.Email);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync(motherPage)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await p1.GetAsync(professionalPage)).StatusCode);

        using var admin = await SignInAsync(Users.AdminEmail);
        AssertRedirect(await admin.GetAsync(motherPage), "/Account/AccessDenied");
        AssertRedirect(await admin.GetAsync(professionalPage), "/Account/AccessDenied");
    }
}
