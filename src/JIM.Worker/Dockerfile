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
FROM mcr.microsoft.com/dotnet/runtime:10.0-resolute@sha256:12ef51767d216c4ec9f1093701ad00b334bcd1a7ee28c8bc611771dc9e7b3cb8 AS base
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
        libgssapi-krb5-2=1.22.1-2ubuntu4.4 \
    ); do attempt=$((attempt + 1)); if [ "$attempt" -ge 5 ]; then exit 1; fi; echo "apt: attempt $attempt of 5 failed; trying again in 20 seconds"; sleep 20; done \
    && rm -rf /var/lib/apt/lists/* \
    # Symlink for System.DirectoryServices.Protocols compatibility
    # .NET 10 managed LDAP code loads libldap-2.5.so.0 by name; Ubuntu ships libldap.so.2
    # See: https://github.com/dotnet/runtime/issues/123676
    && ln -sf /usr/lib/$(uname -m)-linux-gnu/libldap.so.2 /usr/lib/$(uname -m)-linux-gnu/libldap-2.5.so.0 \
    # Ubuntu 26.04 base images ship Pebble, a service manager JIM never runs (each image's entrypoint starts dotnet). It is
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

# When the Worker crashes in native code (a segmentation fault, say), .NET writes a crash report: the crashing thread's
# native and managed stack frames and the libraries they are in (#3339). Only the report, never a memory dump, so no
# credential the Worker held reaches the disk. It goes to the log volume, where it survives the restart: the Worker
# reads it when it starts again, names the crash on the Activities it interrupted, and logs it.
ENV DOTNET_DbgEnableMiniDump=1 \
    DOTNET_EnableCrashReportOnly=1 \
    DOTNET_DbgMiniDumpName=/var/log/jim/jim-worker-crash-%t-%p

# Run as non-root for security (built-in 'app' user, UID 1654)
USER app

FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute@sha256:2f692499d06717e99ff5015fa81fb7b62850abcff58bb3934f453d1c3c300995 AS build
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
# The licences and notices of every NuGet package published above. Fails the build for one that has not been reviewed.
COPY ["docker/notices/", "/docker/notices/"]
RUN pwsh -NoProfile -File /docker/notices/Write-ThirdPartyNotices.ps1 -PublishPath /app/publish

# Final stage - use published output
# OpenSSL with the validated FIPS Provider (#256). Built from source because no Ubuntu package carries a FIPS module,
# and because a FIPS provider only runs under a core library of its own version or newer: Ubuntu's libcrypto is older
# than the validated 3.5.9. Every image builds this stage from identical instructions, so BuildKit compiles it once.
# The core library and the FIPS provider are pinned separately: the provider stays at the validated version (CMVP
# certificate #5586) while the core may move on to later 3.5 releases for their security fixes. See
# engineering/DEPENDENCY_PINNING.md for how to update either. Nothing here is used unless JIM_FIPS_MODE is true.
FROM mcr.microsoft.com/dotnet/sdk:10.0-resolute@sha256:2f692499d06717e99ff5015fa81fb7b62850abcff58bb3934f453d1c3c300995 AS openssl
ARG EXTRA_CA_CERTS_BASE64=""
RUN if [ -n "$EXTRA_CA_CERTS_BASE64" ]; then \
        echo "$EXTRA_CA_CERTS_BASE64" | base64 -d > /usr/local/share/ca-certificates/extra-build-ca.crt \
        && update-ca-certificates; \
    fi
RUN attempt=0 \
    && until ( apt-get update \
    && apt-get install -y --no-install-recommends \
        build-essential=12.12ubuntu2.26.04.2 \
    ); do attempt=$((attempt + 1)); if [ "$attempt" -ge 5 ]; then exit 1; fi; echo "apt: attempt $attempt of 5 failed; trying again in 20 seconds"; sleep 20; done \
    && rm -rf /var/lib/apt/lists/*
ARG OPENSSL_CORE_VERSION=3.5.10
ARG OPENSSL_CORE_SHA256=809c73022dfbda5dc7c6c6908cb838d59cbbace61c02f4e6b5cbf0b3c456ca03
ARG OPENSSL_FIPS_PROVIDER_VERSION=3.5.9
ARG OPENSSL_FIPS_PROVIDER_SHA256=603f5602e2eef00d77fbd429d34dcd5822bb301757a1bc9cdb24c670f1eb859a
RUN set -eu \
    && fetch() { \
        curl -fsSL --retry 5 -o "/tmp/openssl-$1.tar.gz" "https://github.com/openssl/openssl/releases/download/openssl-$1/openssl-$1.tar.gz" \
        && echo "$2  /tmp/openssl-$1.tar.gz" | sha256sum -c - \
        && tar -xzf "/tmp/openssl-$1.tar.gz" -C /tmp; \
    } \
    && fetch "$OPENSSL_CORE_VERSION" "$OPENSSL_CORE_SHA256" \
    && cd "/tmp/openssl-$OPENSSL_CORE_VERSION" \
    && ./Configure enable-fips --prefix=/opt/jim-openssl --libdir=lib \
    && make -j"$(nproc)" >/dev/null \
    && make install_sw >/dev/null \
    # The provider is built from its own release, exactly as the module's security policy describes, whenever the
    # core has moved past it; while the two versions match, the core's build already produced it.
    && if [ "$OPENSSL_FIPS_PROVIDER_VERSION" != "$OPENSSL_CORE_VERSION" ]; then \
        fetch "$OPENSSL_FIPS_PROVIDER_VERSION" "$OPENSSL_FIPS_PROVIDER_SHA256" \
        && cd "/tmp/openssl-$OPENSSL_FIPS_PROVIDER_VERSION" \
        && ./Configure enable-fips \
        && make -j"$(nproc)" >/dev/null; \
    fi \
    && mkdir -p /opt/jim-openssl/lib/ossl-modules \
    && install -m 0755 "/tmp/openssl-$OPENSSL_FIPS_PROVIDER_VERSION/providers/fips.so" /opt/jim-openssl/lib/ossl-modules/fips.so \
    # The module's integrity MAC as built. fipsinstall, which the entrypoint runs in each container, computes the MAC
    # from whatever module it finds, so on its own it would accept a module changed after this build; the entrypoint
    # compares its result with this one and refuses to start on a difference.
    && LD_LIBRARY_PATH=/opt/jim-openssl/lib /opt/jim-openssl/bin/openssl fipsinstall -pedantic \
        -module /opt/jim-openssl/lib/ossl-modules/fips.so -out /tmp/fipsmodule.cnf >/dev/null \
    && sed -n 's/^[[:space:]]*module-mac[[:space:]]*=[[:space:]]*//p' /tmp/fipsmodule.cnf \
        > /opt/jim-openssl/lib/ossl-modules/fips.module-mac \
    && test -s /opt/jim-openssl/lib/ossl-modules/fips.module-mac \
    # Only what a running container needs: the libraries, the provider and the openssl tool the entrypoint installs the
    # provider with. The module's configuration is not built in; the entrypoint writes it in each container, as the
    # security policy requires.
    && rm -rf /opt/jim-openssl/include /opt/jim-openssl/share /opt/jim-openssl/ssl /opt/jim-openssl/bin/c_rehash \
        /opt/jim-openssl/lib/*.a /opt/jim-openssl/lib/pkgconfig /opt/jim-openssl/lib/cmake /opt/jim-openssl/lib/engines-3 \
        /opt/jim-openssl/lib/ossl-modules/legacy.so \
    && rm -rf /tmp/openssl-* /tmp/fipsmodule.cnf

FROM base AS final
WORKDIR /app
COPY --from=publish /app/publish .
# The notices of everything in the image that is not a NuGet package, beside those the publish stage wrote;
# see third-party-notices/README.md.
COPY ["third-party-notices/", "./third-party-notices/"]
# FIPS mode (#256): JIM's own OpenSSL, the configuration that puts a process into FIPS mode, and the entrypoint that
# switches to them when JIM_FIPS_MODE is true. With it unset the image behaves exactly as it would without them.
COPY --from=openssl /opt/jim-openssl /opt/jim-openssl
COPY ["docker/fips/openssl.cnf", "/etc/jim/fips/openssl.cnf"]
COPY --chmod=0755 ["docker/fips/jim-entrypoint.sh", "/usr/local/bin/jim-entrypoint"]
ENTRYPOINT ["/usr/local/bin/jim-entrypoint", "JIM.Worker.dll"]
