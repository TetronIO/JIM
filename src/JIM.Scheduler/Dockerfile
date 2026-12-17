# syntax=docker/dockerfile:1
# jim-compliance: production-image
# This image ships to customers. Base image digest pinning is enforced by CI
# (see .github/workflows/ci.yml discover-base-images job). Do not remove the
# @sha256: digest from any FROM line or this Dockerfile will fail CI.
# See https://aka.ms/containerfastmode to understand how Visual Studio uses this Dockerfile to build your images for faster debugging.

ARG VERSION=dev

# Ubuntu 26.04 (resolute), for its OpenSSL 3.5: with it every TLS connection JIM accepts or makes offers hybrid
# post-quantum key exchange (X25519MLKEM768) and uses it wherever the other end supports it (#3239). An older Ubuntu
# loses that silently; deployment-boot fails if it is lost.
FROM mcr.microsoft.com/dotnet/runtime:10.0-resolute@sha256:60782e3937e2a7a7d4ea8e436adf0b3c4d005736e120702b20f7318b58337c4c AS base
ARG VERSION

LABEL org.opencontainers.image.title="JIM Scheduler"
LABEL org.opencontainers.image.description="JIM (Junctional Identity Manager) - Job scheduler service"
LABEL org.opencontainers.image.version="${VERSION}"
LABEL org.opencontainers.image.vendor="Tetron"
LABEL org.opencontainers.image.source="https://github.com/TetronIO/JIM"
LABEL org.opencontainers.image.licenses="See https://junctional.io/license"
WORKDIR /app

# Apply Ubuntu's published fixes at build time. Microsoft rebuilds the base image on its own
# cadence, so a digest can trail the Ubuntu archive by weeks; upgrading here is what makes the
# shipped image carry the fixes rather than wait for the rebuild. It runs before the pinned
# installs so a pin is never silently moved: a pin older than what the upgrade installed fails
# the build outright (and apt-pin-check will already have proposed the bump).
# CI and release builds pass today's date as APT_REFRESH, which is part of this layer's cache key, so
# the upgrade runs against the live archive at least once a day instead of being replayed from the
# build cache as it stood when it last ran. Re-running the step without changing its key is not
# enough: BuildKit keys a layer's descendants on the instruction chain, not on the parent's output,
# so a no-cache-filter rebuild of this stage was discarded and the final stage served from the cache
# with the stale layer underneath. See engineering/DEPENDENCY_PINNING.md.
ARG APT_REFRESH
RUN echo "apt refresh: ${APT_REFRESH}" \
    && attempt=0 \
    && until ( apt-get update \
    && apt-get upgrade -y \
    ); do attempt=$((attempt + 1)); if [ "$attempt" -ge 5 ]; then exit 1; fi; echo "apt: attempt $attempt of 5 failed; trying again in 20 seconds"; sleep 20; done \
    && rm -rf /var/lib/apt/lists/* \
    # Ubuntu 26.04 base images ship Pebble, a service manager JIM never runs (each image's entrypoint is dotnet). It is
    # removed so its Go runtime cannot carry vulnerabilities into JIM's images (#3239).
    && rm -f /usr/bin/pebble && rm -rf /var/lib/pebble

# Create data directories writeable by non-root user before switching
# Note: no LDAP/Kerberos packages needed; Scheduler only queues WorkerTasks,
# it never communicates with connected systems directly.
RUN mkdir -p /data/keys /var/log/jim \
    && chown -R app:app /data/keys /var/log/jim

# Run as non-root for security (built-in 'app' user, UID 1654)
USER app

FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute@sha256:a291396c6f8008e53f2feae3c2b1a5f6e7413207ca56b21e72536e41a6215ac1 AS build
# Corporate networks routinely inspect outbound TLS by re-signing it with their own authority, which
# breaks certificate validation for every package restore inside the build. Supplying that authority
# here (base64 of a PEM bundle) lets the build trust it; empty (the default) is a no-op. Build-stage
# only: nothing from this reaches the final image.
ARG EXTRA_CA_CERTS_BASE64=""
RUN if [ -n "$EXTRA_CA_CERTS_BASE64" ]; then \
        echo "$EXTRA_CA_CERTS_BASE64" | base64 -d > /usr/local/share/ca-certificates/extra-build-ca.crt \
        && update-ca-certificates; \
    fi
WORKDIR /src
COPY ["Directory.Build.props", "./"]
# Generates the typed accessors for each project's Resources/*.resx (#3030); without it the build cannot find them.
COPY ["Directory.Build.targets", "./"]
COPY ["VERSION", "./"]
COPY ["src/JIM.Scheduler/JIM.Scheduler.csproj", "JIM.Scheduler/"]
COPY ["src/JIM.Scheduler/packages.lock.json", "JIM.Scheduler/"]

RUN dotnet restore "./JIM.Scheduler/JIM.Scheduler.csproj" /p:RestoreLockedMode=true

COPY src/ .
WORKDIR "/src/JIM.Scheduler"

# Publish stage - optimised for production
FROM build AS publish
ARG VERSION_SUFFIX=
RUN dotnet publish "JIM.Scheduler.csproj" -c Release -o /app/publish /p:VersionSuffix="${VERSION_SUFFIX}" /p:RestoreLockedMode=true

# Final stage - use published output
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
# Third-party licence texts the image is bound to carry (the Oracle managed driver in particular);
# see third-party-notices/README.md.
COPY ["third-party-notices/", "./third-party-notices/"]
ENTRYPOINT ["dotnet", "JIM.Scheduler.dll"]
