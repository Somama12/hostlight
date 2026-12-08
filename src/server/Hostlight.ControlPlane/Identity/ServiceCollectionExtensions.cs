using Hostlight.Domain;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Hostlight.ControlPlane.Identity;

public static class IdentityServiceCollectionExtensions
{
    /// <summary>Registers users, sessions, the session cookie scheme and the role policies.</summary>
    public static IServiceCollection AddHostlightIdentity(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<AuthOptions>(config.GetSection(AuthOptions.Section));
        services.Configure<DemoOptions>(config.GetSection(DemoOptions.Section));
        services.AddSingleton<SetupCode>();
        services.AddScoped<UserService>();
        services.AddHostedService<SetupAnnouncer>();
        // No default scheme: only endpoints whose policy names the session scheme look at the
        // cookie, so static files and agent/OTLP traffic never cause a session lookup.
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(SessionAuthenticationHandler.SchemeName, null);
        services.AddAuthorizationBuilder()
            .AddPolicy(AuthPolicies.Viewer, p => p.AddAuthenticationSchemes(SessionAuthenticationHandler.SchemeName)
                .RequireAuthenticatedUser().RequireRole(Roles.Admin, Roles.Viewer))
            .AddPolicy(AuthPolicies.Admin, p => p.AddAuthenticationSchemes(SessionAuthenticationHandler.SchemeName)
                .RequireAuthenticatedUser().RequireRole(Roles.Admin));
        return services;
    }
}

/// <summary>Prints the setup code at start-up while no user exists (first run).</summary>
internal sealed class SetupAnnouncer(IServiceScopeFactory scopes, SetupCode code, ILogger<SetupAnnouncer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        bool required;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            required = await scope.ServiceProvider.GetRequiredService<UserService>().IsSetupRequiredAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IdentityUnavailableException)
        {
            required = true; // Harmless if wrong: setup refuses once a user exists.
        }
        catch (Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            required = true;
        }
        catch (Npgsql.PostgresException)
        {
            required = true; // Schema not migrated yet.
        }
        if (required)
        {
            logger.LogWarning("First-run setup: open Hostlight in a browser and enter the setup code {SetupCode} to create the administrator account.", code.Value);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
