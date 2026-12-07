using System.Buffers.Binary;
using Hostlight.ControlPlane.Identity;
using Hostlight.Storage.Postgres;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Hostlight.IntegrationTests;

/// <summary>Password hashes use OWASP's PBKDF2 work factor, and older hashes are upgraded at sign-in.</summary>
public sealed class PasswordHashingTests(Databases db) : IAsyncLifetime
{
    private readonly HostlightApp _app = new(db, "hostlight_pwhash");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    /// <summary>Iteration count stored in an ASP.NET Core Identity V3 hash (format marker, PRF, iterations, ...).</summary>
    private static int Iterations(string hash)
    {
        var bytes = Convert.FromBase64String(hash);
        Assert.Equal(0x01, bytes[0]);
        return (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(5, 4));
    }

    private async Task<string> StoredHashAsync(string userName)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<HostlightDbContext>();
        return (await ctx.Users.AsNoTracking().SingleAsync(u => u.UserName == userName, Ct)).PasswordHash;
    }

    [Fact]
    public async Task New_hashes_use_210000_iterations_and_old_ones_are_upgraded_at_sign_in()
    {
        var name = await _app.CreateUserAsync(prefix: "pwhash");
        Assert.Equal(UserService.PasswordIterations, Iterations(await StoredHashAsync(name)));
        Assert.Equal(210_000, UserService.PasswordIterations);

        // A hash from an earlier version (ASP.NET Core's default 100,000 iterations).
        var old = new PasswordHasher<Storage.Postgres.User>().HashPassword(null!, HostlightApp.Password);
        Assert.Equal(100_000, Iterations(old));
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var ctx = scope.ServiceProvider.GetRequiredService<HostlightDbContext>();
            await ctx.Users.Where(u => u.UserName == name).ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, old), Ct);
        }

        using var client = _app.CreateClient();
        using var resp = await HostlightApp.LoginAsync(client, name, HostlightApp.Password);
        resp.EnsureSuccessStatusCode();
        Assert.Equal(UserService.PasswordIterations, Iterations(await StoredHashAsync(name)));
    }
}
