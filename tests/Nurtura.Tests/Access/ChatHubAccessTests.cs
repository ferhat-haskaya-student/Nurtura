using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.EntityFrameworkCore;
using Nurtura.Core;
using Nurtura.Core.Entities;
using Nurtura.Tests.Infrastructure;

namespace Nurtura.Tests.Access;

// The consultation chat (SignalR hub): only the mother and the professional of that appointment get in,
// and a deactivated professional gets into none. Sending, editing and End session follow the room clock
// (opens 5 minutes before the start, closes at the end of the hour or at End session); those tests set the
// app's clock themselves. Every refusal also checks that nothing in the database changed.
public sealed class ChatHubAccessTests(NurturaAppFactory factory) : IntegrationTest(factory)
{
    // The chat tests' session: a weekday in the near future, 14:00-15:00 Poland time (room opens 13:55).
    private const int ChatHour = 14;

    private static readonly DateOnly ChatDay = Weekday(PolandTime.Today.AddDays(2));

    private static DateOnly Weekday(DateOnly date)
    {
        while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            date = date.AddDays(1);
        }

        return date;
    }

    private static async Task<JsonElement> JoinAsync(AppClient client, int appointmentId)
    {
        await using var hub = client.Hub();
        await hub.StartAsync();
        return await hub.InvokeAsync<JsonElement>("JoinRoom", appointmentId);
    }

    private static async Task AssertRefusedAsync(AppClient client, int appointmentId)
    {
        var error = await Assert.ThrowsAsync<HubException>(() => JoinAsync(client, appointmentId));
        Assert.Contains("NotFound", error.Message);
    }

    // A booked P2: one upcoming confirmed appointment, one past completed one with a message in it.
    private async Task<(int Upcoming, int Past)> SeedP2AppointmentsAsync()
    {
        var upcoming = await Data.AddAppointmentAsync(Users.A.ProfileId, Users.P2.ProfileId, TestData.UpcomingDate(), AppointmentStatus.Confirmed);
        var past = await Data.AddAppointmentAsync(Users.A.ProfileId, Users.P2.ProfileId, TestData.PastDate(), AppointmentStatus.Completed);
        await Data.AddChatMessageAsync(past, AppointmentParty.Mother, TestData.Marker("Chat"));
        return (upcoming, past);
    }

    // Mother A's confirmed appointment with P2 on ChatDay at 14:00.
    private Task<int> SeedRoomAsync() =>
        Data.AddAppointmentAsync(Users.A.ProfileId, Users.P2.ProfileId, ChatDay, AppointmentStatus.Confirmed, hour: ChatHour);

    // Sets the app's clock to ChatDay at this Poland time.
    private void At(int hour, int minute, int second = 0) => Factory.Clock.SetPoland(ChatDay, new TimeOnly(hour, minute, second));

    private static DateTime Utc(int hour, int minute, int second = 0)
    {
        Assert.True(PolandTime.TryToUtc(ChatDay, new TimeOnly(hour, minute, second), out var utc));
        return utc;
    }

    // Signs in and opens a hub connection. Call it after setting the clock, so the cookie uses the same time.
    private async Task<HubConnection> ConnectAsync(string email)
    {
        using var client = await SignInAsync(email);
        var hub = client.Hub();
        await hub.StartAsync();
        return hub;
    }

    private static Task SendAsync(HubConnection hub, int appointmentId, string text) =>
        hub.InvokeAsync("SendMessage", appointmentId, text);

    private static Task EditAsync(HubConnection hub, int appointmentId, int messageId, string text) =>
        hub.InvokeAsync("EditMessage", appointmentId, messageId, text);

    private static Task EndAsync(HubConnection hub, int appointmentId) =>
        hub.InvokeAsync("EndSession", appointmentId);

    private static Task<JsonElement> JoinAsync(HubConnection hub, int appointmentId) =>
        hub.InvokeAsync<JsonElement>("JoinRoom", appointmentId);

    // The call is refused with this code and nothing in the chat or the appointments changed.
    private async Task AssertRefusedAsync(string code, Func<Task> call)
    {
        var before = await SnapshotAsync();
        var error = await Assert.ThrowsAsync<HubException>(call);
        Assert.Contains(code, error.Message);
        Assert.Equal(before, await SnapshotAsync());
    }

    // Every chat message and every appointment's session fields, as one comparable string.
    private Task<string> SnapshotAsync() =>
        Data.DbAsync(async db =>
        {
            var messages = await db.ChatMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
            var appointments = await db.Appointments.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
            return string.Join("\n", messages
                .Select(m => $"M|{m.Id}|{m.AppointmentId}|{m.Sender}|{m.Text}|{m.SentAt:O}|{m.EditedAt:O}")
                .Concat(appointments.Select(a => $"A|{a.Id}|{a.Status}|{a.SessionEndedAt:O}|{a.SessionEndedBy}|{a.UpdatedAt:O}")));
        });

    private Task<ChatMessage> MessageAsync(string text) =>
        Data.DbAsync(db => db.ChatMessages.AsNoTracking().SingleAsync(m => m.Text == text));

    private Task<Appointment> AppointmentAsync(int appointmentId) =>
        Data.DbAsync(db => db.Appointments.AsNoTracking().SingleAsync(a => a.Id == appointmentId));

    private static JsonElement MessageIn(JsonElement room, int messageId) =>
        room.GetProperty("messages").EnumerateArray().Single(m => m.GetProperty("id").GetInt32() == messageId);

    [Fact]
    public async Task JoinRoom_OwnAppointment_Succeeds()
    {
        var (upcoming, past) = await SeedP2AppointmentsAsync();
        using var p2 = await SignInAsync(Users.P2.Email);

        Assert.Equal("Professional", (await JoinAsync(p2, upcoming)).GetProperty("me").GetString());
        Assert.Equal(1, (await JoinAsync(p2, past)).GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task JoinRoom_OtherProfessionalsAppointment_Refused()
    {
        var (upcoming, past) = await SeedP2AppointmentsAsync();
        using var p1 = await SignInAsync(Users.P1.Email);

        await AssertRefusedAsync(p1, upcoming);
        await AssertRefusedAsync(p1, past);
    }

    [Fact]
    public async Task JoinRoom_DeactivatedProfessional_Refused()
    {
        var (upcoming, past) = await SeedP2AppointmentsAsync();
        using var p2 = await SignInAsync(Users.P2.Email);
        await JoinAsync(p2, upcoming);

        // Set directly: the admin's Deactivate would also cancel the upcoming appointment, which would hide
        // whether the refusal comes from the deactivation itself.
        await Data.DbAsync(db => db.ProfessionalProfiles.Where(p => p.Id == Users.P2.ProfileId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsActive, false)));

        await AssertRefusedAsync(p2, upcoming);
        await AssertRefusedAsync(p2, past);
    }

    // --- Only the mother and the professional of that appointment ---

    [Fact]
    public async Task SendMessage_OtherMotherOrProfessional_Refused()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var b = await ConnectAsync(Users.B.Email);
        await using var p1 = await ConnectAsync(Users.P1.Email);
        await using var a = await ConnectAsync(Users.A.Email);

        await AssertRefusedAsync("CantSend", () => SendAsync(b, room, TestData.Marker("FromB")));
        await AssertRefusedAsync("CantSend", () => SendAsync(p1, room, TestData.Marker("FromP1")));

        var text = TestData.Marker("FromA");
        await SendAsync(a, room, text);
        Assert.Equal(AppointmentParty.Mother, (await MessageAsync(text)).Sender);
    }

    [Fact]
    public async Task EditMessage_OtherMotherOrProfessional_Refused()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var b = await ConnectAsync(Users.B.Email);
        await using var p1 = await ConnectAsync(Users.P1.Email);
        await using var a = await ConnectAsync(Users.A.Email);
        var text = TestData.Marker("FromA");
        await SendAsync(a, room, text);
        var messageId = (await MessageAsync(text)).Id;

        await AssertRefusedAsync("CantEdit", () => EditAsync(b, room, messageId, TestData.Marker("ByB")));
        await AssertRefusedAsync("CantEdit", () => EditAsync(p1, room, messageId, TestData.Marker("ByP1")));

        var edited = TestData.Marker("ByA");
        await EditAsync(a, room, messageId, edited);
        Assert.Equal(messageId, (await MessageAsync(edited)).Id);
    }

    [Fact]
    public async Task EndSession_OtherMotherOrProfessional_Refused()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var b = await ConnectAsync(Users.B.Email);
        await using var p1 = await ConnectAsync(Users.P1.Email);
        await using var a = await ConnectAsync(Users.A.Email);

        await AssertRefusedAsync("CantEnd", () => EndAsync(b, room));
        await AssertRefusedAsync("CantEnd", () => EndAsync(p1, room));

        await EndAsync(a, room);
        Assert.Equal(AppointmentParty.Mother, (await AppointmentAsync(room)).SessionEndedBy);
    }

    [Fact]
    public async Task ChatHub_Admin_CannotConnect()
    {
        await SeedRoomAsync();
        At(14, 10);
        var before = await SnapshotAsync();
        using var admin = await SignInAsync(Users.AdminEmail);
        await using var hub = admin.Hub();

        // The hub is for mothers and professionals only: no connection, so no method can be called at all.
        await Assert.ThrowsAsync<HttpRequestException>(() => hub.StartAsync());
        Assert.Equal(before, await SnapshotAsync());
    }

    // --- SendMessage ---

    [Fact]
    public async Task SendMessage_RoomOpen_BothSidesAllowed()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var a = await ConnectAsync(Users.A.Email);
        await using var p2 = await ConnectAsync(Users.P2.Email);
        var fromA = TestData.Marker("FromA");
        var fromP2 = TestData.Marker("FromP2");

        await SendAsync(a, room, fromA);
        await SendAsync(p2, room, fromP2);

        var mine = await MessageAsync(fromA);
        var theirs = await MessageAsync(fromP2);
        Assert.Equal(AppointmentParty.Mother, mine.Sender);
        Assert.Equal(AppointmentParty.Professional, theirs.Sender);
        Assert.Equal(Utc(14, 10), mine.SentAt);
        Assert.Equal(2, (await JoinAsync(a, room)).GetProperty("messages").GetArrayLength());
        Assert.Equal(2, (await JoinAsync(p2, room)).GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task SendMessage_BeforeRoomOpens_Refused()
    {
        var room = await SeedRoomAsync();
        At(13, 54, 59);
        await using var a = await ConnectAsync(Users.A.Email);

        await AssertRefusedAsync("CantSend", () => SendAsync(a, room, TestData.Marker("Early")));

        At(13, 55);
        var text = TestData.Marker("Open");
        await SendAsync(a, room, text);
        Assert.Equal(Utc(13, 55), (await MessageAsync(text)).SentAt);
    }

    [Fact]
    public async Task SendMessage_AfterEndOfHour_Refused()
    {
        var room = await SeedRoomAsync();
        At(14, 59, 59);
        await using var a = await ConnectAsync(Users.A.Email);
        await using var p2 = await ConnectAsync(Users.P2.Email);
        var text = TestData.Marker("LastSecond");
        await SendAsync(a, room, text);
        Assert.Equal(Utc(14, 59, 59), (await MessageAsync(text)).SentAt);

        At(15, 0);

        await AssertRefusedAsync("CantSend", () => SendAsync(a, room, TestData.Marker("LateA")));
        await AssertRefusedAsync("CantSend", () => SendAsync(p2, room, TestData.Marker("LateP2")));
    }

    [Fact]
    public async Task SendMessage_AfterEndSession_Refused()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var a = await ConnectAsync(Users.A.Email);
        await using var p2 = await ConnectAsync(Users.P2.Email);
        var text = TestData.Marker("BeforeEnd");
        await SendAsync(a, room, text);
        await MessageAsync(text);

        At(14, 20);
        await EndAsync(a, room);

        await AssertRefusedAsync("CantSend", () => SendAsync(a, room, TestData.Marker("AfterA")));
        await AssertRefusedAsync("CantSend", () => SendAsync(p2, room, TestData.Marker("AfterP2")));
    }

    [Fact]
    public async Task SendMessage_Over1000Characters_Refused()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var a = await ConnectAsync(Users.A.Email);
        var longest = TestData.Marker("Max").PadRight(ChatMessage.TextMaxLength, 'x');
        Assert.Equal(1000, longest.Length);

        await SendAsync(a, room, longest);
        await MessageAsync(longest);

        var tooLong = TestData.Marker("Over").PadRight(ChatMessage.TextMaxLength + 1, 'x');
        await AssertRefusedAsync("CantSend", () => SendAsync(a, room, tooLong));
    }

    // --- EditMessage ---

    [Fact]
    public async Task EditMessage_OwnMessageWithin3Minutes_ShownAsEdited()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var a = await ConnectAsync(Users.A.Email);
        await using var p2 = await ConnectAsync(Users.P2.Email);
        var fromA = TestData.Marker("FromA");
        var fromP2 = TestData.Marker("FromP2");
        await SendAsync(a, room, fromA);
        await SendAsync(p2, room, fromP2);
        var aId = (await MessageAsync(fromA)).Id;
        var p2Id = (await MessageAsync(fromP2)).Id;

        At(14, 12);
        var editedA = TestData.Marker("EditedA");
        var editedP2 = TestData.Marker("EditedP2");
        await EditAsync(a, room, aId, editedA);
        await EditAsync(p2, room, p2Id, editedP2);

        var savedA = await MessageAsync(editedA);
        Assert.Equal(aId, savedA.Id);
        Assert.Equal(Utc(14, 12), savedA.EditedAt);
        Assert.Equal(Utc(14, 10), savedA.SentAt);
        Assert.NotNull((await MessageAsync(editedP2)).EditedAt);

        // Each side sees the other's message changed and marked edited.
        var seenByP2 = MessageIn(await JoinAsync(p2, room), aId);
        Assert.Equal(editedA, seenByP2.GetProperty("text").GetString());
        Assert.True(seenByP2.GetProperty("edited").GetBoolean());
        var seenByA = MessageIn(await JoinAsync(a, room), p2Id);
        Assert.Equal(editedP2, seenByA.GetProperty("text").GetString());
        Assert.True(seenByA.GetProperty("edited").GetBoolean());
    }

    [Fact]
    public async Task EditMessage_After3Minutes_Refused()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var a = await ConnectAsync(Users.A.Email);
        var text = TestData.Marker("FromA");
        await SendAsync(a, room, text);
        var messageId = (await MessageAsync(text)).Id;

        At(14, 12, 59);
        var edited = TestData.Marker("InTime");
        await EditAsync(a, room, messageId, edited);
        Assert.Equal(messageId, (await MessageAsync(edited)).Id);

        At(14, 13);
        await AssertRefusedAsync("CantEdit", () => EditAsync(a, room, messageId, TestData.Marker("TooLate")));
    }

    [Fact]
    public async Task EditMessage_OtherPersonsMessage_Refused()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var a = await ConnectAsync(Users.A.Email);
        await using var p2 = await ConnectAsync(Users.P2.Email);
        var text = TestData.Marker("FromP2");
        await SendAsync(p2, room, text);
        var messageId = (await MessageAsync(text)).Id;

        await AssertRefusedAsync("CantEdit", () => EditAsync(a, room, messageId, TestData.Marker("ByA")));

        var edited = TestData.Marker("ByP2");
        await EditAsync(p2, room, messageId, edited);
        Assert.Equal(messageId, (await MessageAsync(edited)).Id);
    }

    [Fact]
    public async Task EditMessage_AfterSessionEnded_Refused()
    {
        var room = await SeedRoomAsync();
        At(14, 10);
        await using var a = await ConnectAsync(Users.A.Email);
        var text = TestData.Marker("FromA");
        await SendAsync(a, room, text);
        var messageId = (await MessageAsync(text)).Id;

        At(14, 11);
        var edited = TestData.Marker("BeforeEnd");
        await EditAsync(a, room, messageId, edited);
        Assert.Equal(messageId, (await MessageAsync(edited)).Id);

        At(14, 11, 30);
        await EndAsync(a, room);

        // Still inside the 3 minutes, but the session is over.
        At(14, 12);
        await AssertRefusedAsync("CantEdit", () => EditAsync(a, room, messageId, TestData.Marker("AfterEnd")));
    }

    // --- EndSession ---

    [Fact]
    public async Task EndSession_BeforeRoomOpens_Refused()
    {
        var room = await SeedRoomAsync();
        At(13, 50);
        await using var a = await ConnectAsync(Users.A.Email);
        await using var p2 = await ConnectAsync(Users.P2.Email);

        await AssertRefusedAsync("CantEnd", () => EndAsync(a, room));
        await AssertRefusedAsync("CantEnd", () => EndAsync(p2, room));

        At(14, 0);
        await EndAsync(p2, room);
        Assert.Equal(AppointmentParty.Professional, (await AppointmentAsync(room)).SessionEndedBy);
    }

    [Fact]
    public async Task EndSession_InFiveMinutesBeforeStart_Refused()
    {
        var room = await SeedRoomAsync();
        At(13, 55);
        await using var a = await ConnectAsync(Users.A.Email);
        await using var p2 = await ConnectAsync(Users.P2.Email);

        // The room is already open (sending works), but the session has not started.
        var text = TestData.Marker("Early");
        await SendAsync(a, room, text);
        await MessageAsync(text);
        await AssertRefusedAsync("CantEnd", () => EndAsync(a, room));
        await AssertRefusedAsync("CantEnd", () => EndAsync(p2, room));

        At(13, 59, 59);
        await AssertRefusedAsync("CantEnd", () => EndAsync(a, room));
        await AssertRefusedAsync("CantEnd", () => EndAsync(p2, room));

        At(14, 0);
        await EndAsync(a, room);
        Assert.Equal(Utc(14, 0), (await AppointmentAsync(room)).SessionEndedAt);
    }

    [Theory]
    [InlineData(AppointmentParty.Mother)]
    [InlineData(AppointmentParty.Professional)]
    public async Task EndSession_FromStart_ClosesRoomForBoth(AppointmentParty ender)
    {
        var room = await SeedRoomAsync();
        At(14, 0);
        await using var a = await ConnectAsync(Users.A.Email);
        await using var p2 = await ConnectAsync(Users.P2.Email);

        await EndAsync(ender == AppointmentParty.Mother ? a : p2, room);

        var saved = await AppointmentAsync(room);
        Assert.Equal(Utc(14, 0), saved.SessionEndedAt);
        Assert.Equal(ender, saved.SessionEndedBy);

        At(14, 5);
        await AssertRefusedAsync("CantSend", () => SendAsync(a, room, TestData.Marker("AfterA")));
        await AssertRefusedAsync("CantSend", () => SendAsync(p2, room, TestData.Marker("AfterP2")));

        var enderName = ender == AppointmentParty.Mother ? Users.A.DisplayName : Users.P2.DisplayName;
        foreach (var hub in new[] { a, p2 })
        {
            var state = await JoinAsync(hub, room);
            Assert.Equal("Closed", state.GetProperty("state").GetString());
            Assert.Equal(enderName, state.GetProperty("endedByName").GetString());
        }
    }
}
