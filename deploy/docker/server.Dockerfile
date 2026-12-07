# syntax=docker/dockerfile:1
# Hostlight server image (API, OTLP ingestion and the web UI). Build from the
# repository root:
#   docker build -f deploy/docker/server.Dockerfile -t hostlight-server .

# Web UI: static files only; no Node.js at runtime (ADR-005).
# The web and build stages run on the build machine's platform and cross-compile,
# so a multi-platform build (linux/amd64,linux/arm64) needs no emulation for them.
FROM --platform=$BUILDPLATFORM node:22-alpine AS web
WORKDIR /web
COPY src/web/package.json src/web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY src/web/ .
RUN npm run build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY global.json Directory.Build.props Directory.Packages.props ./
WORKDIR /src/src/server
COPY src/server/proto/ proto/
COPY src/server/Hostlight.Domain/*.csproj Hostlight.Domain/
COPY src/server/Hostlight.Storage.Postgres/*.csproj Hostlight.Storage.Postgres/
COPY src/server/Hostlight.Storage.ClickHouse/*.csproj Hostlight.Storage.ClickHouse/
COPY src/server/Hostlight.ControlPlane/*.csproj Hostlight.ControlPlane/
COPY src/server/Hostlight.Ingestion/*.csproj Hostlight.Ingestion/
COPY src/server/Hostlight.Query/*.csproj Hostlight.Query/
COPY src/server/Hostlight.Alerting/*.csproj Hostlight.Alerting/
COPY src/server/Hostlight.Server/*.csproj Hostlight.Server/
RUN dotnet restore Hostlight.Server/Hostlight.Server.csproj ${TARGETARCH:+-a $TARGETARCH}
COPY src/server/ .
# Release builds pass the version and source commit (.github/workflows/release.yml);
# without them the server reports 0.0.0-dev.
ARG HOSTLIGHT_VERSION=0.0.0-dev
ARG HOSTLIGHT_COMMIT=
RUN dotnet publish Hostlight.Server/Hostlight.Server.csproj -c Release -o /app --no-restore ${TARGETARCH:+-a $TARGETARCH} --self-contained false /p:UseAppHost=true \
    "/p:Version=${HOSTLIGHT_VERSION}" "/p:SourceRevisionId=${HOSTLIGHT_COMMIT}"

# Chiseled Ubuntu: no shell or package manager, runs as non-root (uid 1654).
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled AS runtime
WORKDIR /app
COPY --from=build /app .
COPY --from=web /web/dist ./wwwroot
ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS= \
    DOTNET_gcServer=0 \
    DOTNET_GCHeapHardLimitPercent=0x4B \
    Logging__Console__FormatterName=json
EXPOSE 8080 4317 4318
HEALTHCHECK --interval=10s --timeout=5s --start-period=30s --retries=5 CMD ["/app/hostlight-server", "healthcheck"]
ENTRYPOINT ["/app/hostlight-server"]
