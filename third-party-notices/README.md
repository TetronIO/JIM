# Third-Party Notices

JIM's container images carry third-party components under their own licences. The two in the table need
particular terms carried with them, and their licence texts sit beside this file, in the repository and at
`/app/third-party-notices/` inside each image. The rest are covered under
[NuGet packages](#nuget-packages) and [Ubuntu packages](#ubuntu-packages). JIM itself is
licensed separately; see [LICENSE](../LICENSE) and https://junctional.io/license.

Approval and pinning of every dependency follows `engineering/DEPENDENCY_PINNING.md`.

| Component | Version | Used for | Licence | Text |
|-----------|---------|----------|---------|------|
| Oracle Data Provider for .NET, Managed Driver (`Oracle.ManagedDataAccess.Core`) | See `NUGET-PACKAGES.txt` in the image | The JIM SQL Connector's Oracle Database dialect | Oracle Free Distribution, Hosting, and Use Terms and Conditions | [Oracle.ManagedDataAccess.Core-LICENSE.txt](Oracle.ManagedDataAccess.Core-LICENSE.txt) |
| OpenSSL, with the OpenSSL FIPS Provider, built from source into `/opt/jim-openssl` | Core library 3.5.10, FIPS Provider 3.5.9 | Cryptography in FIPS mode (`JIM_FIPS_MODE=true`) | Apache License 2.0 | [OpenSSL-LICENSE.txt](OpenSSL-LICENSE.txt) |

## Oracle Data Provider for .NET, Managed Driver

The Oracle Free Distribution, Hosting, and Use Terms permit the driver to be redistributed unmodified,
used in your business operations and hosted for third parties at no charge, on conditions that include
a copy of the terms accompanying any distribution, no additional fees being charged for the driver
itself, and Oracle's proprietary notices being left in place. JIM ships the driver unmodified and
charges nothing for it. If your organisation has received the driver under its own licence agreement
with Oracle, that agreement governs your use of it instead. Read the terms; nothing here is legal advice.

## OpenSSL

The images carry two copies of OpenSSL. Ubuntu's package is an operating system package like any other (see
below). The second is built by JIM from OpenSSL's published source, unmodified, so that FIPS mode can run the
validated OpenSSL FIPS Provider under a core library at least as new as itself; it is distributed under the
Apache License 2.0, whose text is beside this file.

## NuGet packages

Each image carries the licence and copyright notices of every NuGet package in it, written when the image is
built, in `/app/third-party-notices/NUGET-PACKAGES.txt`. That file also gives the exact version of each package.
The release's SBOMs give each package's licence identifier.

## Ubuntu packages

The images are built on Microsoft's .NET images for Ubuntu, and the operating system packages in them are Ubuntu's,
unmodified by JIM. Many are under the GNU General Public License or the GNU Lesser General Public License, among them
`bash`, `coreutils`, the GNU C Library and, in the Worker image, `cifs-utils`. JIM does not incorporate their code.
Each package's copyright and licence notices are in the image at `/usr/share/doc/<package>/copyright`, and the SBOMs
list every package and version.

Ubuntu publishes the source of each package version. To find it, list the packages in an image with their source
package and version:

```
docker run --rm --entrypoint dpkg-query <image> -W -f '${Package} ${source:Package} ${source:Version}\n'
```

The source is then at `https://launchpad.net/ubuntu/+source/<source package>/<source version>`.
