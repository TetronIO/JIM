---
title: Troubleshooting
description: Fix a JIM installation that will not start or serve HTTPS, by the message it shows.
type: troubleshooting
audience: operator
validated: v1.1.0
---

# Troubleshooting

This page covers installing and starting JIM, and reaching it over HTTPS. When JIM runs but will not let someone in, see [Troubleshooting Sign-in](troubleshooting-sign-in.md). For a synchronisation that goes wrong (a run that ends with a warning or an error, or an object that will not join, import or export), see [Troubleshooting Synchronisation](troubleshooting-synchronisation.md), and for an export a Connected System refuses or never confirms, [Troubleshooting Exports](troubleshooting-exports.md).

```jim-diagram
archetype: decision
title: A service that waits for the database, diagnosed
desc: "When a service logs The database is not reachable yet, first see whether it connects in the end: if it logs Connected to the database, the wait was normal at start-up and nothing was lost. If it keeps waiting, check that PostgreSQL is running; if it is not, start it, or for an external server ask whoever runs it. If it is running, read the reason the line gives. Name or service not known means the name does not resolve: check JIM_DB_HOSTNAME. Connection refused means nothing is listening at that address and port: check the host name and its port. No route to host means nothing answered or something refused the connection on the way: check the firewall or, on Podman, JIM's network."
start: {label: Database not reachable yet}
questions:
- {id: connects, label: 'Connects in the end?', sub: '`Connected to the database` logged'}
- {id: running, label: 'Is PostgreSQL running?'}
- {id: reason, label: 'What reason does the line give?'}
outcomes:
- {id: normal, label: Normal at start-up, sub: nothing lost while it waited, good: true}
- {id: start, label: Start PostgreSQL, sub: 'external: ask whoever runs it'}
- {id: name, label: Name does not resolve, sub: 'check `JIM_DB_HOSTNAME`'}
- {id: port, label: Nothing listening there, sub: 'check the host and `:port`'}
- {id: route, label: Nothing answered, sub: 'firewall, or Podman''s network'}
answers:
- {from: connects, to: normal, label: 'yes'}
- {from: connects, to: running, label: 'no, it keeps waiting'}
- {from: running, to: start, label: 'no'}
- {from: running, to: reason, label: 'yes'}
- {from: reason, to: name, label: '`Name or service not known`'}
- {from: reason, to: port, label: '`Connection refused`'}
- {from: reason, to: route, label: '`No route to host`'}
```

## :material-rocket-launch-outline: Start-up

### A service logs `The database is not reachable yet`

At start-up, `jim.worker`, `jim.web` and `jim.scheduler` each wait for PostgreSQL before doing anything else, and log every attempt with the time spent so far and the reason:

```text
The database is not reachable yet (attempt 5, 18s elapsed): jim.database:5432: Name or service not known. Retrying in 15s.
```

Where the name resolves, the line also gives the address it led to on that attempt, such as `jim-database:5432 (10.89.1.14): No route to host`.

**What it means.** The service cannot reach PostgreSQL at the server named in the line (`JIM_DB_HOSTNAME`). A few of these lines are normal while the bundled PostgreSQL container starts, or while an external database server restarts: the service carries on as soon as PostgreSQL answers, logging `Connected to the database after 8 attempts (63s).`, and nothing is lost while it waits.

**How to fix, if it keeps waiting.**

1. Check that PostgreSQL is running: for the bundled database, `jim.database` should be listed as running in `docker compose ps` (remember the `--profile with-db` flag), or on Podman `jim-database-postgres` in `sudo podman ps` (see [Operating JIM](podman.md#operating-jim)); for an external server, ask whoever runs it.
2. Check that `JIM_DB_HOSTNAME` in `.env` (on Podman, `jim-config.yaml`) names that server, with `:port` appended if it does not listen on 5432 (see [Configuration](configuration.md)). `Name or service not known` means the name does not resolve; `Connection refused` means nothing is listening at that address and port. For the bundled database, compare the address in the line with the database's own (`sudo podman inspect jim-database-postgres --format '{{.NetworkSettings.Networks.jim.IPAddress}}'` on Podman): a different address means the name still points at a database that has since moved.
3. `No route to host` means nothing answered for the address, or something on the way refused the connection. For an external server, check that a firewall allows the JIM host to reach it. For the bundled database on rootful Podman, check that the database is still plugged into JIM's network: `sudo bridge link` lists one interface per pod on the network's bridge (`sudo podman network inspect jim` names the bridge, such as `podman1`), so a JIM and its database show two. With one missing, and `nmcli device` showing NetworkManager connecting an interface named `veth…`, NetworkManager unplugged the database: tell it to leave Podman's interfaces alone (see [Firewall, SELinux, AppArmor and NetworkManager](podman.md#firewall-selinux-and-apparmor)), then restart JIM and its database, as step 4 shows.
4. On a rootful Podman host running firewalld, a firewalld reload also removes the rules Podman adds for JIM's network, unless `netavark-firewalld-reload.service` is enabled to put them back; JIM's services then log `No route to host` or, where they can no longer resolve names on their network, `Resource temporarily unavailable`. Restart JIM and its database to bring them back: `sudo systemctl stop jim.service jim-database.service && sudo systemctl start jim-database.service jim.service`. To stop it happening again, enable the service, which the installer does: `sudo systemctl enable --now netavark-firewalld-reload.service`.

A service waits for five minutes. Then it logs one final line, `The database was not reachable within 300s (…); stopping so that the service is restarted`, and stops with exit code 1; Docker's restart policy, or Podman's, starts it again, which begins a fresh five-minute wait. On Podman the restarted service keeps its pod's network, so a fault in that network outlasts the restart: restart JIM and its database, as step 4 shows.

### The bundled database restarts with `could not map anonymous shared memory`

The bundled PostgreSQL asks for more memory than the host can give, so it stops as it starts, and JIM never becomes ready. Its log (`docker compose ... --profile with-db logs jim.database`, or on Podman `podman logs jim-database-postgres`) says:

```text
FATAL:  could not map anonymous shared memory: Cannot allocate memory
```

Size the database's memory for the host, as [Bundled PostgreSQL Memory](configuration.md#bundled-postgresql-memory) describes, and restart it. Releases up to v0.16.0 do not read those settings, and asked for 8 GB of `shared_buffers`, which a host with less than about 10 GB of memory cannot give: upgrade, or until then override the database's `command` and `shm_size` in a compose file of your own.

### A service stops with `password authentication failed`

Waiting cannot fix rejected credentials, so the service does not wait for them: it stops straight away, with exit code 1 and PostgreSQL's own error, for example `28P01: password authentication failed for user "jim"`. Check `JIM_DB_USERNAME` and `JIM_DB_PASSWORD` in `.env` against the database server, then start JIM again.

### A service stops with `Exception while performing SSL handshake` or `pg_hba.conf rejects connection`

The service and the database disagree about TLS: see [When a Service Cannot Connect](database-connection-security.md#when-a-service-cannot-connect).

### The worker stops with `permission denied for schema public`

On its first start against your own PostgreSQL server, JIM never becomes ready. On Docker, the installer stops with `dependency failed to start: container jim.worker is unhealthy`. The worker's log (`docker logs jim.worker`, or on Podman `sudo podman logs jim-worker`) shows PostgreSQL's error each time the worker starts:

```text
42501: permission denied for schema public
```

**What it means.** JIM's user cannot create JIM's tables in its database. Since PostgreSQL 15, only a database's owner can create tables in its `public` schema, and `GRANT ALL PRIVILEGES ON DATABASE`, which is all that earlier versions of [Before You Install](deployment.md#before-you-install) gave JIM's user, does not allow it. JIM stops before creating anything, so there is nothing to clean up.

**How to fix.** Connected to the server as a superuser such as `postgres`, make JIM's user the database's owner, then start JIM again:

```sql
ALTER DATABASE jim OWNER TO jim;
```

## :material-package-variant-closed: Podman

Problems particular to running JIM on Podman, such as a rootless JIM that will not start, or Ubuntu's AppArmor profiles stopping JIM's containers, are on [Troubleshooting Podman](troubleshooting-podman.md).

## :material-certificate-outline: HTTPS

### The browser cannot connect at `http://<server>`

The browser reports that the site cannot be reached or refused the connection, or, with a port in the address, that the page sent no data.

**What it means.** JIM serves HTTPS only. Nothing answers plain HTTP on port 80, and JIM's own port does not answer plain HTTP either. Nothing is wrong with JIM.

**How to fix.** Open JIM at its `https://` address, such as `https://jim.example.com`. After a first visit over HTTPS, browsers switch to `https://` for JIM's name on their own.

### `docker compose up` fails with `bind source path does not exist: .../tls/tls.crt`

Docker Compose first warns that a `secret file ... does not exist`, then stops without starting `jim.web`.

**What it means.** JIM's certificate or key is missing from the installation's `tls` folder. Nothing has changed in your installation; `jim.web` has not been started.

**How to fix.** Run the installer's certificate step, which creates a certificate or installs your organisation's: `sudo /opt/jim/setup.sh --certificate` (from an installation made by hand, run the `setup.sh` you downloaded or the one in the release bundle, with `JIM_INSTALL_DIR=/opt/jim`). To place the files yourself instead, see [The certificate](tls-and-reverse-proxy.md#the-certificate). Then run your `docker compose ... up -d` command again.

### `jim.web` keeps restarting with `Access to the path '/run/jim-tls/tls.key' is denied`

The `jim.web` log shows `System.UnauthorizedAccessException: Access to the path '/run/jim-tls/tls.key' is denied`, and the container restarts again and again.

**What it means.** JIM runs as UID `1654` with every capability dropped, and Docker mounts the key with the owner and mode it has on the host, so JIM cannot read a key that belongs to anyone else. The other services, and your data, are unaffected.

**How to fix.** As root, in the installation folder:

```bash
cd /opt/jim
chown 1654:1654 tls/tls.key && chmod 400 tls/tls.key
docker compose -f docker-compose.yml -f docker-compose.production.yml restart jim.web
```

The installer's certificate step (`sudo /opt/jim/setup.sh --certificate`) sets the owner itself.

### Signing in through nginx fails with `502 Bad Gateway`

Sign-in reaches your identity provider, but the return to JIM (`/signin-oidc`) shows nginx's `502 Bad Gateway` page, and nginx's error log records `upstream sent too big header while reading response header from upstream`.

**What it means.** JIM's response to a sign-in sets cookies larger than nginx's default buffer for a response's headers, so nginx gives up on it. Nothing is wrong with JIM or your identity provider.

**How to fix.** Add these to the nginx `location` that proxies JIM, as the [nginx example](tls-and-reverse-proxy.md#nginx-example) does, then reload nginx:

```nginx
proxy_buffer_size 16k;
proxy_buffers 8 16k;
```

## :material-shield-key-outline: Authentication

[Troubleshooting Sign-in](troubleshooting-sign-in.md) has the cause and fix for each of these:

- [Sign-in loops between JIM and the identity provider](troubleshooting-sign-in.md#sign-in-loops-between-jim-and-the-identity-provider){#sign-in-loops-between-jim-and-the-identity-provider}
- [A setting stopped sign-in](troubleshooting-sign-in.md#a-setting-stopped-sign-in){#a-setting-stopped-sign-in}
- [Opening JIM shows **Sign-in is unavailable**](troubleshooting-sign-in.md#opening-jim-shows-sign-in-is-unavailable){#opening-jim-shows-sign-in-is-unavailable}
- [A script's API key is refused with `401 Unauthorized`](troubleshooting-sign-in.md#a-scripts-api-key-is-refused-with-401-unauthorized){#a-scripts-api-key-is-refused-with-401-unauthorized}
- [`Invalid parameter: redirect_uri` when running `Connect-JIM` interactively](troubleshooting-sign-in.md#invalid-parameter-redirect_uri-when-running-connect-jim-interactively){#invalid-parameter-redirect_uri-when-running-connect-jim-interactively}

## :material-bell-off-outline: Known noisy log lines

Some messages in the container logs look alarming but are expected and harmless. They are documented here so operators can confirm at a glance that nothing is actually wrong.

### `jim.scheduler`: `Cannot load library libgssapi_krb5.so.2`

During startup you may see:

```text
jim.scheduler  | Cannot load library libgssapi_krb5.so.2
jim.scheduler  | Error: libgssapi_krb5.so.2: cannot open shared object file: No such file or directory
```

**What it means.** JIM's PostgreSQL client library probes for the GSS/Kerberos authentication library on startup to advertise that capability to the server. The scheduler image deliberately does not include it.

**Why it is safe.** The scheduler authenticates to PostgreSQL using password credentials and does not talk to any LDAP or Kerberos-backed service. The missing library is never used.

**Why we do not install it.** Adding `libgssapi-krb5-2` to the scheduler image would silence the message, but it would also add an unused dependency to the container's attack surface. JIM is designed for high-assurance environments; we keep images minimal and only install libraries that are actually needed at runtime.

**How to confirm the scheduler is healthy despite the message.** Immediately after the probe lines you should see:

```text
jim.scheduler  | info: Microsoft.Hosting.Lifetime[0]
jim.scheduler  |       Application started. Press Ctrl+C to shut down.
```

The container should also transition to `healthy` in `docker ps`.

## :material-lifebuoy: Still stuck?

Collect these before asking for help:

- **The JIM version,** shown at the foot of every portal page and by `Connect-JIM`, or the release you installed.
- **How JIM is installed:** Docker or Podman, with the bundled database or your own, and behind a reverse proxy or not.
- **The services' logs from the time of the problem:** `docker logs jim.web`, and likewise `jim.worker`, `jim.scheduler` and `jim.database`; on Podman, `sudo podman logs jim-web` and the rest (see [Troubleshooting Podman](troubleshooting-podman.md#still-stuck)).
- **For a sign-in problem,** the `jim.web` warning beginning `Sign-in stopped` or `Sign-in problem`, what `Get-JIMSignInDiagnostic` shows, and the failed sign-in in the [security audit log](security-audit-events.md).

Then ask in the [Q&A](https://github.com/TetronIO/JIM/discussions/categories/q-a) category of GitHub Discussions, or open a [GitHub Issue](https://github.com/TetronIO/JIM/issues) for a bug. Leave secrets out of anything you share: `.env` and `jim-config.yaml` hold them.
