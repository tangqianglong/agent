# syntax=docker/dockerfile:1.7.1@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e

# These source images are version- and digest-pinned. Refresh them deliberately with the
# application dependencies, then rebuild, scan, sign, and promote the resulting image digest.
ARG UBUNTU_SNAPSHOT=20260819T000000Z
ARG UBUNTU_BASE_SOURCES_SHA256=9a4af756e974a7a6b0a447705d1d12366cfa4d860d8722b652d69d8e1b44e34f
ARG CA_CERTIFICATES_VERSION=20260601~24.04.1
ARG GIT_VERSION=1:2.43.0-1ubuntu7.3

FROM mcr.microsoft.com/dotnet/sdk:10.0.400-noble@sha256:e1ffd2a92ae84c1291bc1b6887501f8af98e6331e7af6d4c8d37168c5e87a64c AS build
ENV DOTNET_NUGET_SIGNATURE_VERIFICATION=true \
    NUGET_CERT_REVOCATION_MODE=online \
    NUGET_PACKAGES=/tmp/coding-agent-nuget/packages \
    NUGET_HTTP_CACHE_PATH=/tmp/coding-agent-nuget/http-cache
WORKDIR /src

COPY global.json Directory.Build.props NuGet.Config CodingAgent.slnx ./
COPY src/CodingAgent.Domain/CodingAgent.Domain.csproj src/CodingAgent.Domain/packages.lock.json src/CodingAgent.Domain/
COPY src/CodingAgent.Application/CodingAgent.Application.csproj src/CodingAgent.Application/packages.lock.json src/CodingAgent.Application/
COPY src/CodingAgent.Infrastructure/CodingAgent.Infrastructure.csproj src/CodingAgent.Infrastructure/packages.lock.json src/CodingAgent.Infrastructure/
COPY src/CodingAgent.Api/CodingAgent.Api.csproj src/CodingAgent.Api/packages.lock.json src/CodingAgent.Api/
COPY tools/CodingAgent.SourceIdentityPreflight/CodingAgent.SourceIdentityPreflight.csproj tools/CodingAgent.SourceIdentityPreflight/packages.lock.json tools/CodingAgent.SourceIdentityPreflight/
COPY tools/CodingAgent.DeveloperSessionResultPreflight/CodingAgent.DeveloperSessionResultPreflight.csproj tools/CodingAgent.DeveloperSessionResultPreflight/packages.lock.json tools/CodingAgent.DeveloperSessionResultPreflight/
COPY tools/CodingAgent.DeveloperSessionCleanupPreflight/CodingAgent.DeveloperSessionCleanupPreflight.csproj tools/CodingAgent.DeveloperSessionCleanupPreflight/packages.lock.json tools/CodingAgent.DeveloperSessionCleanupPreflight/
COPY tools/CodingAgent.ReplayContractPreflight/CodingAgent.ReplayContractPreflight.csproj tools/CodingAgent.ReplayContractPreflight/packages.lock.json tools/CodingAgent.ReplayContractPreflight/
RUN test ! -e /tmp/coding-agent-nuget \
    && test ! -L /tmp/coding-agent-nuget \
    && install -d -m 0700 /tmp/coding-agent-nuget \
    && install -d -m 0700 "${NUGET_PACKAGES}" "${NUGET_HTTP_CACHE_PATH}" \
    && test -d "${NUGET_PACKAGES}" \
    && test ! -L "${NUGET_PACKAGES}" \
    && test -d "${NUGET_HTTP_CACHE_PATH}" \
    && test ! -L "${NUGET_HTTP_CACHE_PATH}" \
    && dotnet restore src/CodingAgent.Api/CodingAgent.Api.csproj --nologo --configfile NuGet.Config --locked-mode --no-http-cache \
    && dotnet restore tools/CodingAgent.SourceIdentityPreflight/CodingAgent.SourceIdentityPreflight.csproj --nologo --configfile NuGet.Config --locked-mode --no-http-cache \
    && dotnet restore tools/CodingAgent.DeveloperSessionResultPreflight/CodingAgent.DeveloperSessionResultPreflight.csproj --nologo --configfile NuGet.Config --locked-mode --no-http-cache \
    && dotnet restore tools/CodingAgent.DeveloperSessionCleanupPreflight/CodingAgent.DeveloperSessionCleanupPreflight.csproj --nologo --configfile NuGet.Config --locked-mode --no-http-cache \
    && dotnet restore tools/CodingAgent.ReplayContractPreflight/CodingAgent.ReplayContractPreflight.csproj --nologo --configfile NuGet.Config --locked-mode --no-http-cache

COPY src/ src/
COPY tools/CodingAgent.SourceIdentityPreflight/ tools/CodingAgent.SourceIdentityPreflight/
COPY tools/CodingAgent.DeveloperSessionResultPreflight/ tools/CodingAgent.DeveloperSessionResultPreflight/
COPY tools/CodingAgent.DeveloperSessionCleanupPreflight/ tools/CodingAgent.DeveloperSessionCleanupPreflight/
COPY tools/CodingAgent.ReplayContractPreflight/ tools/CodingAgent.ReplayContractPreflight/
RUN --network=none dotnet publish src/CodingAgent.Api/CodingAgent.Api.csproj \
    --configuration Release \
    --no-restore \
    --output /out \
    --nologo \
    /p:UseAppHost=false \
    /p:PublishReadyToRun=false \
    && dotnet publish tools/CodingAgent.SourceIdentityPreflight/CodingAgent.SourceIdentityPreflight.csproj \
       --configuration Release \
       --no-restore \
       --output /preflight \
       --nologo \
       /p:UseAppHost=false \
       /p:PublishReadyToRun=false \
    && dotnet publish tools/CodingAgent.DeveloperSessionResultPreflight/CodingAgent.DeveloperSessionResultPreflight.csproj \
       --configuration Release \
       --no-restore \
       --output /result-preflight \
       --nologo \
       /p:UseAppHost=false \
       /p:PublishReadyToRun=false \
    && dotnet publish tools/CodingAgent.DeveloperSessionCleanupPreflight/CodingAgent.DeveloperSessionCleanupPreflight.csproj \
       --configuration Release \
       --no-restore \
       --output /cleanup-preflight \
       --nologo \
       /p:UseAppHost=false \
       /p:PublishReadyToRun=false \
    && dotnet publish tools/CodingAgent.ReplayContractPreflight/CodingAgent.ReplayContractPreflight.csproj \
       --configuration Release \
       --no-restore \
       --output /replay-preflight \
       --nologo \
       /p:UseAppHost=false \
       /p:PublishReadyToRun=false

FROM docker:29.10.0-cli@sha256:34507eb5069d8be82c95dd3b6987d4250fd5fee49b82e2509b7d7a7030740d6d AS docker-cli

FROM mcr.microsoft.com/dotnet/aspnet:10.0.11-noble@sha256:a4556ed033fa96f984bb7a8d348851cb2d36b1281dd2420070045f664fbb5f94 AS runtime
ARG VCS_REF=unknown
ARG BUILD_DATE=unknown
ARG VERSION=0.0.0-unknown
ARG SOURCE_URL=https://example.invalid/replace-with-source-repository
ARG UBUNTU_SNAPSHOT
ARG UBUNTU_BASE_SOURCES_SHA256
ARG CA_CERTIFICATES_VERSION
ARG GIT_VERSION

USER 0
# The base source layout, Ubuntu archive timestamp, requested package versions, signature
# verification policy, and installed-package manifest are all fail-closed and immutable.
# hadolint ignore=DL3008
RUN --mount=type=bind,source=tools/container/install-ubuntu-snapshot-packages.sh,target=/usr/local/libexec/install-ubuntu-snapshot-packages.sh,readonly \
    bash /usr/local/libexec/install-ubuntu-snapshot-packages.sh \
      "${UBUNTU_SNAPSHOT}" \
      "${UBUNTU_BASE_SOURCES_SHA256}" \
      /usr/share/coding-agent/manifests/ubuntu-packages.tsv \
      "ca-certificates=${CA_CERTIFICATES_VERSION}" \
      "git=${GIT_VERSION}"

COPY --from=docker-cli /usr/local/bin/docker /usr/local/bin/docker
WORKDIR /app
COPY --from=build --chown=1654:1654 /out/ ./
COPY --from=build --chown=1654:1654 /preflight/ /opt/coding-agent/tools/source-identity-preflight/
COPY --from=build --chown=1654:1654 /result-preflight/ /opt/coding-agent/tools/developer-session-result-preflight/
COPY --from=build --chown=1654:1654 /cleanup-preflight/ /opt/coding-agent/tools/developer-session-cleanup-preflight/
COPY --from=build --chown=1654:1654 /replay-preflight/ /opt/coding-agent/tools/replay-contract-preflight/
COPY --chown=1654:1654 deploy/replay-contract-manifests/coding-agent-worker-v1.json /opt/coding-agent/replay-contract-manifests/coding-agent-worker-v1.json
COPY --chown=1654:1654 docs/sql-server-schema.sql /opt/coding-agent/migrations/sql-server-schema.sql
COPY --chown=0:0 tools/runtime/materialize-operator-tls.sh /usr/local/libexec/materialize-operator-tls

RUN --network=none chmod 0555 /usr/local/libexec/materialize-operator-tls \
    && install -d -o 1654 -g 1654 \
      /var/lib/coding-agent/home \
      /var/lib/coding-agent/conversations \
      /var/lib/coding-agent/jobs \
      /var/lib/coding-agent/workspaces \
      /opt/coding-agent/deployment-route \
      /opt/coding-agent/docker-cli-empty \
    && chmod 0750 /var/lib/coding-agent /var/lib/coding-agent/* \
    && chmod 0555 /app \
    && find /opt/coding-agent -type d -exec chmod 0555 {} + \
    && find /opt/coding-agent -type f -exec chmod 0444 {} +

LABEL org.opencontainers.image.title="Coding Agent API" \
      org.opencontainers.image.description="Durable coding-agent API and background worker host" \
      org.opencontainers.image.source="${SOURCE_URL}" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${VCS_REF}" \
      org.opencontainers.image.created="${BUILD_DATE}" \
      io.coding-agent.build.ubuntu-snapshot="${UBUNTU_SNAPSHOT}" \
      io.coding-agent.build.ubuntu-packages="ca-certificates=${CA_CERTIFICATES_VERSION};git=${GIT_VERSION}"

ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_EnableDiagnostics=0 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1 \
    DOTNET_NOLOGO=1 \
    HOME=/var/lib/coding-agent/home \
    TMPDIR=/tmp

EXPOSE 8080
EXPOSE 8081
EXPOSE 8443
USER 1654:1654
ENTRYPOINT ["dotnet", "CodingAgent.Api.dll"]


