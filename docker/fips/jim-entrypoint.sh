#!/bin/sh
# Copyright (c) Tetron Limited. All rights reserved.
# Licensed under the Tetron Commercial License. See LICENSE file in the project root.
#
# The entrypoint of every JIM image. It starts the service with `dotnet <service>.dll`, and when JIM_FIPS_MODE is
# true it first puts the process into FIPS mode:
#
#   1. Installs the OpenSSL FIPS Provider for this container: `openssl fipsinstall -pedantic` runs the module's
#      self-tests here, as the module's security policy requires on each platform it runs on, and writes the
#      configuration that activates it in approved mode, with the module's integrity MAC, which must match the MAC
#      the image recorded when it was built. It costs well under a second.
#   2. Points the process at JIM's own OpenSSL build (whose core library matches the validated provider) and at the
#      configuration in /etc/jim/fips, which loads only the FIPS and base providers and fetches every algorithm
#      with fips=yes.
#
# JIM then checks for itself that it is in FIPS mode, and refuses to start if not (FipsModeGuard). Any other value of
# JIM_FIPS_MODE leaves the image's ordinary OpenSSL in charge; a value JIM does not recognise is refused by JIM itself,
# so this script only ever acts on true.
#
# POSIX sh rather than PowerShell: it runs inside the image, where no PowerShell is installed.

set -eu

JIM_OPENSSL=/opt/jim-openssl
fips_mode=$(printf '%s' "${JIM_FIPS_MODE:-}" | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')

if [ "$fips_mode" = "true" ]; then
    # In FIPS mode the process must run with JIM's own OpenSSL configuration, so an OPENSSL_CONF the administrator set
    # would be replaced without a word. Refuse instead: TLS settings for FIPS mode go in /etc/jim/fips/conf.d.
    if [ -n "${OPENSSL_CONF:-}" ]; then
        echo "JIM refused to start: JIM_FIPS_MODE is true, but OPENSSL_CONF is set ($OPENSSL_CONF). In FIPS mode JIM uses its own OpenSSL configuration; remove OPENSSL_CONF and put TLS settings in a file mounted into /etc/jim/fips/conf.d instead." >&2
        exit 78
    fi

    # /tmp is the one writable path under the read-only root filesystem.
    mkdir -p /tmp/jim-fips

    # Before fipsinstall, so the openssl tool loads JIM's own core library rather than the image's older one.
    export LD_LIBRARY_PATH="$JIM_OPENSSL/lib${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"

    if ! "$JIM_OPENSSL/bin/openssl" fipsinstall -pedantic \
            -module "$JIM_OPENSSL/lib/ossl-modules/fips.so" \
            -out /tmp/jim-fips/fipsmodule.cnf >/tmp/jim-fips/fipsinstall.log 2>&1; then
        echo "JIM refused to start: JIM_FIPS_MODE is true, but the OpenSSL FIPS Provider failed its self-tests, so it cannot be used. Its output follows." >&2
        cat /tmp/jim-fips/fipsinstall.log >&2
        exit 78
    fi

    # fipsinstall computes the module's integrity MAC from the module it was given, so it would accept one changed
    # after the image was built. The image records the MAC of the module it was built with; anything else is refused.
    expected_mac=$(cat "$JIM_OPENSSL/lib/ossl-modules/fips.module-mac" 2>/dev/null || true)
    installed_mac=$(sed -n 's/^[[:space:]]*module-mac[[:space:]]*=[[:space:]]*//p' /tmp/jim-fips/fipsmodule.cnf)
    if [ -z "$expected_mac" ] || [ "$installed_mac" != "$expected_mac" ]; then
        echo "JIM refused to start: JIM_FIPS_MODE is true, but the OpenSSL FIPS Provider in this container is not the one the image was built with (its integrity MAC differs), so it cannot be used." >&2
        exit 78
    fi

    export OPENSSL_CONF=/etc/jim/fips/openssl.cnf
    export OPENSSL_MODULES="$JIM_OPENSSL/lib/ossl-modules"
    # JIM's OpenSSL build looks for trusted certificate authorities under its own directory, which holds none; this
    # keeps it on the system trust store the image's ordinary OpenSSL uses.
    export SSL_CERT_DIR=/etc/ssl/certs
    export SSL_CERT_FILE=/etc/ssl/certs/ca-certificates.crt
fi

exec dotnet "$@"
