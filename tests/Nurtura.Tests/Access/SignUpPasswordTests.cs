using System.Net;
using Microsoft.EntityFrameworkCore;
using Nurtura.Tests.Infrastructure;

namespace Nurtura.Tests.Access;

// The password rule on the mother sign-up form: at least 12 characters, nothing else required.
public sealed class SignUpPasswordTests(NurturaAppFactory factory) : IntegrationTest(factory)
{
    private const string Email = "new.mother@test.nurtura";

    [Fact]
    public async Task ElevenCharacters_Refused_NoAccount()
    {
        using var visitor = Anonymous();

        var response = await SignUpAsync(visitor, passwordLength: 11);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // The whole message: the hint under the box also says "at least 12 characters".
        Assert.Contains("The password must be at least 12 characters long.", await response.Content.ReadAsStringAsync());
        Assert.Equal((0, 0), await AccountsAsync());
    }

    [Fact]
    public async Task TwelveCharacters_Accepted()
    {
        using var visitor = Anonymous();

        AssertRedirect(await SignUpAsync(visitor, passwordLength: 12), "/Mother");

        Assert.Equal((1, 1), await AccountsAsync());
    }

    // A password of lowercase letters and digits, made up for this run.
    private static Task<HttpResponseMessage> SignUpAsync(AppClient visitor, int passwordLength)
    {
        var password = Guid.NewGuid().ToString("N")[..passwordLength];
        return visitor.PostAsync("/Account/Register", new()
        {
            ["DisplayName"] = "New Mother",
            ["Email"] = Email,
            ["Password"] = password,
            ["ConfirmPassword"] = password
        });
    }

    // How many users have the new email, and how many mother profiles there are besides the test mothers A and B.
    private Task<(int Users, int Profiles)> AccountsAsync() =>
        Data.DbAsync(async db => (
            await db.Users.CountAsync(u => u.Email == Email),
            await db.MotherProfiles.CountAsync(p => p.Id != Users.A.ProfileId && p.Id != Users.B.ProfileId)));
}
