# syntax=docker/dockerfile:1
# Hostlight server image. Build from src/server:
#   docker build -t hostlight-server src/server
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY proto/ proto/
COPY Hostlight.Domain/*.csproj Hostlight.Domain/
COPY Hostlight.Storage.Postgres/*.csproj Hostlight.Storage.Postgres/
COPY Hostlight.Storage.ClickHouse/*.csproj Hostlight.Storage.ClickHouse/
COPY Hostlight.ControlPlane/*.csproj Hostlight.ControlPlane/
COPY Hostlight.Ingestion/*.csproj Hostlight.Ingestion/
COPY Hostlight.Server/*.csproj Hostlight.Server/
RUN dotnet restore Hostlight.Server/Hostlight.Server.csproj
COPY . .
RUN dotnet publish Hostlight.Server/Hostlight.Server.csproj -c Release -o /app --no-restore /p:UseAppHost=true

# Chiseled Ubuntu: no shell or package manager, runs as non-root (uid 1654).
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS= \
    DOTNET_gcServer=0 \
    DOTNET_GCHeapHardLimitPercent=0x4B \
    Logging__Console__FormatterName=json
EXPOSE 8080 4317 4318
HEALTHCHECK --interval=10s --timeout=5s --start-period=30s --retries=5 CMD ["/app/hostlight-server", "healthcheck"]
ENTRYPOINT ["/app/hostlight-server"]
