using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Hostlight.Storage.Postgres;

/// <summary>Used only by `dotnet ef` to create migrations; never connects.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<HostlightDbContext>
{
    public HostlightDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<HostlightDbContext>()
            .UseNpgsql("Host=localhost;Database=hostlight_design")
            .UseSnakeCaseNamingConvention()
            .Options);
}
