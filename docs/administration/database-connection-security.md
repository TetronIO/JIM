---
title: Database Connection Security
description: Encrypt JIM's connection to PostgreSQL and verify the server's certificate, for the bundled database or your own server.
type: reference
audience: operator
---

# Database Connection Security

JIM's services hold a connection to PostgreSQL that carries every identity, credential and setting JIM stores. With `JIM_DB_SSL_MODE` set to `VerifyFull`, the connection is encrypted, and JIM checks that the server's certificate comes from a certificate authority it trusts and names the host it connects to, so nothing on the network between them can read the traffic or pose as the database. The installer sets this up for the bundled PostgreSQL; for your own server, you set it.

```jim-diagram
archetype: comparison
title: What each database connection mode protects against
desc: "Prefer, which JIM uses when JIM_DB_SSL_MODE is not set, encrypts the connection whenever the server offers TLS but checks no certificate, so a server posing as the database is accepted. Require always encrypts but still checks no certificate. VerifyFull always encrypts, checks the certificate was issued by a trusted certificate authority, and checks it names the host in JIM_DB_HOSTNAME, so a server posing as the database is refused. The installer sets VerifyFull for the bundled PostgreSQL, and VerifyFull becomes the default in JIM 2.0."
columns:
  - { label: Prefer, sub: "when unset; deprecated" }
  - { label: Require }
  - { label: VerifyFull, sub: "the installer's choice" }
rows:
  - label: Encrypted
    cells:
      - { text: if the server offers TLS }
      - { text: always }
      - { text: always }
  - label: Certificate checked
    cells:
      - { text: "no" }
      - { text: "no" }
      - { text: "issuer and host name" }
  - label: A server posing as the database
    cells:
      - { text: accepted }
      - { text: accepted }
      - { text: refused }
footer: "`VerifyFull` becomes the default in JIM 2.0"
```

## :material-tune-variant: Settings

| Variable | Description | Default | Example |
|----------|-------------|---------|---------|
| `JIM_DB_SSL_MODE` | Whether JIM's connection to PostgreSQL uses TLS, and whether JIM checks the server's certificate: one of the modes below. | `Prefer` (deprecated: `VerifyFull` from JIM 2.0) | `VerifyFull` |
| `JIM_DB_SSL_ROOT_CERT` | Path, inside JIM's containers, to the certificate of the authority that issued PostgreSQL's certificate, where the containers do not already trust it. Only with `VerifyCA` or `VerifyFull`. | *(none)* | `/run/jim-database-ca/ca.crt` |

| `JIM_DB_SSL_MODE` | Encrypted | Certificate checked |
|-------------------|-----------|---------------------|
| `Disable` | Never | No |
| `Allow` | Only if the server insists | No |
| `Prefer` | Whenever the server offers it | No |
| `Require` | Always | No |
| `VerifyCA` | Always | Issued by a trusted authority |
| `VerifyFull` | Always | Issued by a trusted authority, for the name in `JIM_DB_HOSTNAME` |

JIM refuses to start with a value it does not recognise, with `JIM_DB_SSL_ROOT_CERT` set but `JIM_DB_SSL_MODE` neither `VerifyCA` nor `VerifyFull`, or with `JIM_DB_SSL_ROOT_CERT` naming a file that does not exist. Each service logs how its connection is protected when it starts, as a warning when the certificate is not checked:

```text
Database connection: TLS required, certificate verified (VerifyFull) against /run/jim-database-ca/ca.crt.
```

Where the server supports it, as PostgreSQL does for password sign-in over TLS, JIM also binds its sign-in to the TLS session (channel binding), so a password exchange cannot be relayed through another connection. There is nothing to set.

!!! warning "The default changes in JIM 2.0"
    Unset, `JIM_DB_SSL_MODE` is `Prefer`: encrypted when the server offers TLS, with no check of the server's certificate. This default is deprecated. From JIM 2.0, an unset `JIM_DB_SSL_MODE` means `VerifyFull`, and JIM will not connect to a server whose certificate it cannot verify. Set it explicitly now.

## :material-database-lock-outline: The Bundled PostgreSQL

The bundled PostgreSQL serves TLS only, at TLS 1.2 or later, and refuses any connection over the network without it. It prefers hybrid post-quantum key exchange, which JIM's connections to it use (see [Key Exchange](tls-and-reverse-proxy.md#key-exchange)). The installer gives it a certificate at install, or on the first `--upgrade` of an installation that has none, from a certificate authority that exists only for it: the authority can sign certificates for `jim.database` and `jim-database` and nothing else, so it cannot be used to impersonate any other host. Nothing outside the installation needs to trust it, and there is nothing to distribute. The installer sets `JIM_DB_SSL_MODE=VerifyFull` and `JIM_DB_SSL_ROOT_CERT=/run/jim-database-ca/ca.crt`.

| File in `/opt/jim/database-tls/` | What it is |
|-----------------------------------|------------|
| `ca.key` | The authority's private key, readable by root only. Only renewal uses it |
| `server/server.crt`, `server/server.key` | The database's certificate and key, which the database reads as it starts |
| `trust/ca.crt` | The authority's certificate, which JIM's services read at `/run/jim-database-ca/ca.crt` |

On Podman, the installer also stores the certificate and key as the secret `jim-database-tls`, and the authority's certificate as `jim-database-ca`.

### Renewing the Certificate

The certificate and its authority last ten years. From 60 days before either expires, administrators see a notice above every page of the portal with the command below, and the [Operations page](../configuration/operations.md#certificates) lists both dates at any time. The installer also prints the expiry date at the end of every install and upgrade; to read it on the server:

```bash
openssl x509 -in /opt/jim/database-tls/server/server.crt -noout -enddate
```

To renew, run the installation's copy of the installer, outside a synchronisation run:

```bash
sudo /opt/jim/setup.sh --renew-database-certificate
```

It creates a new authority and certificate, replaces the old ones, and restarts the database (on Podman, the database and the whole JIM pod). JIM's services trust the new authority from their next connection. A Run Profile running at the time loses its database connection and fails, so pick a quiet moment. The command refuses on an installation that uses its own PostgreSQL server, which has no certificate from the installer.

## :material-server-network-outline: Your Own PostgreSQL Server

Enable TLS on the server, then set `JIM_DB_SSL_MODE=VerifyFull`, with `JIM_DB_HOSTNAME` set to a name the server's certificate carries. If an authority JIM's containers do not already trust issued the certificate, give JIM that authority's certificate:

=== "Docker"

    Copy the certificate to `database-tls/trust/ca.crt` in the installation's folder, which JIM's services read at `/run/jim-database-ca/`, set `JIM_DB_SSL_ROOT_CERT=/run/jim-database-ca/ca.crt` in `.env`, and restart JIM.

=== "Podman"

    Store the certificate as the Podman secret `jim-database-ca`, which JIM's pod reads at `/run/jim-database-ca/`, set `JIM_DB_SSL_ROOT_CERT: "/run/jim-database-ca/ca.crt"` in `jim-config.yaml`, and restart `jim.service`:

    ```bash
    printf 'apiVersion: v1\nkind: Secret\nmetadata:\n  name: jim-database-ca\ndata:\n  ca.crt: %s\n' "$(base64 -w0 /path/to/ca.crt)" \
      | sudo podman kube play --replace -
    ```

Renew the server's certificate the way your organisation renews any other.

## :material-alert-circle-outline: When a Service Cannot Connect

A service that cannot set up its database connection stops as it starts, with exit code 1 and the reason in its log.

**`Exception while performing SSL handshake`**, with `The remote certificate was rejected by the provided RemoteCertificateValidationCallback.` beneath it: JIM does not trust the database's certificate, for one of two reasons.

- **The certificate is not for the name in `JIM_DB_HOSTNAME`**. Set `JIM_DB_HOSTNAME` to a name the certificate carries: for the bundled PostgreSQL, `jim.database` on Docker and `jim-database` on Podman, never an IP address. For your own server, list its names with `openssl s_client -connect <server>:5432 -starttls postgres </dev/null 2>/dev/null | openssl x509 -noout -ext subjectAltName`.
- **An authority JIM does not trust issued it**. Check that `JIM_DB_SSL_ROOT_CERT` names the issuing authority's certificate. For the bundled PostgreSQL, if `database-tls/trust/ca.crt` was replaced or removed, run `sudo /opt/jim/setup.sh --renew-database-certificate` to issue a matching pair again.

**`pg_hba.conf rejects connection ... no encryption`**: the bundled PostgreSQL accepts TLS connections only, and `JIM_DB_SSL_MODE` is `Disable`. Remove the setting or set it to `VerifyFull`, set `JIM_DB_SSL_ROOT_CERT=/run/jim-database-ca/ca.crt`, and restart JIM.
