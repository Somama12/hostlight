using Hostlight.ControlPlane.Identity;
using Hostlight.Domain;
using Microsoft.Extensions.Options;

namespace Hostlight.UnitTests;

public class IdentityTests
{
    [Theory]
    [InlineData("", "at least 12")]
    [InlineData("elevenchars", "at least 12")]
    [InlineData("            ", "only spaces")]
    [InlineData("alice-the-admin", "same as the user name")]
    public void Password_policy_rejects(string password, string expected) =>
        Assert.Contains(expected, PasswordPolicy.Validate(password, "Alice-The-Admin"), StringComparison.Ordinal);

    [Theory]
    [InlineData("twelve chars")]
    [InlineData("correct horse battery staple")]
    [InlineData("пароль-пароль-пароль")]
    public void Password_policy_accepts_long_passphrases_without_composition_rules(string password) =>
        Assert.Null(PasswordPolicy.Validate(password, "alice"));

    [Fact]
    public void Password_policy_caps_length() =>
        Assert.NotNull(PasswordPolicy.Validate(new string('x', PasswordPolicy.MaxLength + 1), "alice"));

    [Theory]
    [InlineData("  Alice@Example.COM ", "alice@example.com", true)]
    [InlineData("ops.team_1", "ops.team_1", true)]
    [InlineData("a", "a", false)]
    [InlineData("-leading", "-leading", false)]
    [InlineData("has space", "has space", false)]
    [InlineData("<script>", "<script>", false)]
    public void User_names_are_normalized_and_validated(string input, string normalized, bool valid)
    {
        var n = UserService.NormalizeUserName(input);
        Assert.Equal(normalized, n);
        Assert.Equal(valid, UserService.ValidateUserName(n) is null);
    }

    [Fact]
    public void Generated_setup_codes_are_random_and_readable()
    {
        var a = new SetupCode(Options.Create(new AuthOptions()));
        var b = new SetupCode(Options.Create(new AuthOptions()));
        Assert.NotEqual(a.Value, b.Value);
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$", a.Value);
    }

    [Theory]
    [InlineData("ABCD-EFGH-JKMN", true)]
    [InlineData("abcdefghjkmn", true)]
    [InlineData(" abcd efgh jkmn ", true)]
    [InlineData("ABCD-EFGH-JKMP", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Setup_code_matching_ignores_case_dashes_and_spaces(string? candidate, bool matches) =>
        Assert.Equal(matches, new SetupCode(Options.Create(new AuthOptions { SetupCode = "ABCD-EFGH-JKMN" })).Matches(candidate));

    [Fact]
    public void Session_principal_round_trips()
    {
        var user = new SessionUser(Guid.NewGuid(), Guid.NewGuid(), "alice", "Alice A.", Roles.Admin, DateTimeOffset.UnixEpoch.AddDays(1));
        var principal = SessionAuthenticationHandler.ToPrincipal(user);
        Assert.True(principal.IsInRole(Roles.Admin));
        Assert.Equal(user, SessionAuthenticationHandler.FromPrincipal(principal));
    }

    [Fact]
    public void Session_tokens_are_prefixed_for_secret_scanners()
    {
        var token = Secrets.Generate(Secrets.SessionTokenPrefix);
        Assert.StartsWith("hlst_", token, StringComparison.Ordinal);
        Assert.True(Secrets.LooksLike(token, Secrets.SessionTokenPrefix));
        Assert.False(Secrets.LooksLike(token, Secrets.AgentKeyPrefix));
    }
}
