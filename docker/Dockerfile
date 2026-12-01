# syntax=docker/dockerfile:1

# ---------------------------------------------------------------------------
# Build stage: restore, compile and publish the API.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy project files first so package restore is cached independently of source edits.
COPY Directory.Build.props ./
COPY src/ServiceManagement.Domain/ServiceManagement.Domain.csproj src/ServiceManagement.Domain/
COPY src/ServiceManagement.Application/ServiceManagement.Application.csproj src/ServiceManagement.Application/
COPY src/ServiceManagement.Infrastructure/ServiceManagement.Infrastructure.csproj src/ServiceManagement.Infrastructure/
COPY src/ServiceManagement.Api/ServiceManagement.Api.csproj src/ServiceManagement.Api/

RUN dotnet restore src/ServiceManagement.Api/ServiceManagement.Api.csproj

# Now copy the sources and publish a release build.
COPY src/ src/
RUN dotnet publish src/ServiceManagement.Api/ServiceManagement.Api.csproj \
        --configuration Release \
        --no-restore \
        --output /app/publish \
        /p:UseAppHost=false

# ---------------------------------------------------------------------------
# Runtime stage: minimal ASP.NET Core image, non-root user.
# ---------------------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_NOLOGO=true \
    DOTNET_CLI_TELEMETRY_OPTOUT=true

# curl is used by the healthcheck below; the runtime image does not ship it.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*

COPY --from=build /app/publish .

# The base image ships an unprivileged 'app' user.
USER $APP_UID

EXPOSE 8080

# Probes the liveness endpoint, not the runtime. The previous check ran
# `dotnet --info`, which exits 0 even when the API is hung, so orchestrators never
# restarted a broken container.
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD curl --fail --silent --show-error --max-time 4 http://127.0.0.1:8080/health/live || exit 1

ENTRYPOINT ["dotnet", "ServiceManagement.Api.dll"]
