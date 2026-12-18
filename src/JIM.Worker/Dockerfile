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

LABEL org.opencontainers.image.title="JIM Worker"
LABEL org.opencontainers.image.description="JIM (Junctional Identity Manager) - Background worker service"
LABEL org.opencontainers.image.version="${VERSION}"
LABEL org.opencontainers.image.vendor="Tetron"
LABEL org.opencontainers.image.source="https://github.com/TetronIO/JIM"
LABEL org.opencontainers.image.licenses="See https://junctional.io/license"
WORKDIR /app

# Pin apt package versions for reproducible builds
# Update these versions when bumping base image digests
# Note: libldap-2.5-0 was renamed to libldap2 in Ubuntu 24.04 (OpenLDAP 2.6)
# libgssapi-krb5-2 (MIT Kerberos) also carries PowerShell remoting's Kerberos sign-in and message encryption to
# Exchange (#2021); the web image pins the same version for the same reason.
#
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
    && apt-get install -y --no-install-recommends \
        libldap-common=2.6.13+dfsg-0ubuntu0.26.04.1 \
        libldap2=2.6.13+dfsg-0ubuntu0.26.04.1 \
        cifs-utils=2:7.4-1ubuntu0.26.04.4 \
        libgssapi-krb5-2=1.22.1-2ubuntu4.3 \
    ); do attempt=$((attempt + 1)); if [ "$attempt" -ge 5 ]; then exit 1; fi; echo "apt: attempt $attempt of 5 failed; trying again in 20 seconds"; sleep 20; done \
    && rm -rf /var/lib/apt/lists/* \
    # Symlink for System.DirectoryServices.Protocols compatibility
    # .NET 10 managed LDAP code loads libldap-2.5.so.0 by name; Ubuntu ships libldap.so.2
    # See: https://github.com/dotnet/runtime/issues/123676
    && ln -sf /usr/lib/$(uname -m)-linux-gnu/libldap.so.2 /usr/lib/$(uname -m)-linux-gnu/libldap-2.5.so.0 \
    # Ubuntu 26.04 base images ship Pebble, a service manager JIM never runs (each image's entrypoint is dotnet). It is
    # removed so its Go runtime cannot carry vulnerabilities into JIM's images (#3239).
    && rm -f /usr/bin/pebble && rm -rf /var/lib/pebble

# Create data directories writable by non-root user before switching.
# /connector-files is the formal File Connector mount point; creating it here
# with app:app ownership ensures Docker inherits the correct ownership when
# the jim-connector-files-volume is mounted on first container start.
RUN mkdir -p /data/keys /var/log/jim /connector-files \
    && chown -R app:app /data/keys /var/log/jim /connector-files

# PowerShell remoting to Exchange (#2021) hosts System.Management.Automation, which creates its cache under
# $HOME/.cache on first use. The root filesystem is read-only, so without this every PowerShell type fails to
# initialise and no session opens; /tmp is the one writable path. Telemetry is off: JIM is air-gap deployable,
# and only remote runspaces are ever created, so nothing runs PowerShell in this process.
ENV XDG_CACHE_HOME=/tmp/.cache \
    POWERSHELL_TELEMETRY_OPTOUT=1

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
COPY ["src/JIM.Worker/JIM.Worker.csproj", "JIM.Worker/"]
COPY ["src/JIM.Worker/packages.lock.json", "JIM.Worker/"]
COPY ["src/JIM.Models/JIM.Models.csproj", "JIM.Models/"]
COPY ["src/JIM.Models/packages.lock.json", "JIM.Models/"]
COPY ["src/JIM.Application/JIM.Application.csproj", "JIM.Application/"]
COPY ["src/JIM.Application/packages.lock.json", "JIM.Application/"]
COPY ["src/JIM.PostgresData/JIM.PostgresData.csproj", "JIM.PostgresData/"]
COPY ["src/JIM.PostgresData/packages.lock.json", "JIM.PostgresData/"]
COPY ["src/JIM.Utilities/JIM.Utilities.csproj", "JIM.Utilities/"]
COPY ["src/JIM.Utilities/packages.lock.json", "JIM.Utilities/"]
COPY ["src/JIM.Connectors/JIM.Connectors.csproj", "JIM.Connectors/"]
COPY ["src/JIM.Connectors/packages.lock.json", "JIM.Connectors/"]
COPY ["src/JIM.Data/JIM.Data.csproj", "JIM.Data/"]
COPY ["src/JIM.Data/packages.lock.json", "JIM.Data/"]

RUN dotnet restore "./JIM.Worker/JIM.Worker.csproj" /p:RestoreLockedMode=true

COPY src/ .
WORKDIR "/src/JIM.Worker"

# Publish stage - optimised for production
FROM build AS publish
ARG VERSION_SUFFIX=
RUN dotnet publish "JIM.Worker.csproj" -c Release -o /app/publish /p:VersionSuffix="${VERSION_SUFFIX}" /p:RestoreLockedMode=true

# Final stage - use published output
FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
# Third-party licence texts the image is bound to carry (the Oracle managed driver in particular);
# see third-party-notices/README.md.
COPY ["third-party-notices/", "./third-party-notices/"]
ENTRYPOINT ["dotnet", "JIM.Worker.dll"]
