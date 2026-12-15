# Aiursoft Apkg

<a name="apkg"></a>

[![MIT licensed](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/aiursoftweb/apkg/blob/master/LICENSE)
[![Pipeline stat](https://badge-proxy.aiursoft.com/aiursoft/apkg/badges/master/pipeline.svg)](https://gitlab.aiursoft.com/aiursoft/apkg/-/pipelines)
[![Test Coverage](https://badge-proxy.aiursoft.com/aiursoft/apkg/badges/master/coverage.svg)](https://gitlab.aiursoft.com/aiursoft/apkg/-/pipelines)
[![S360 compliance](https://s360.aiursoft.com/badge.svg?project=aiursoft%2Fapkg)](https://s360.aiursoft.com/SupplyChain?tab=projects&project=aiursoft%2Fapkg&scope=baseline&ecosystem=all)
[![Man hours](https://manhours.aiursoft.com/r/github.com/aiursoftweb/apkg.svg)](https://manhours.aiursoft.com/r/github.com/aiursoftweb/apkg.html)
[![Website](https://img.shields.io/website?url=https%3A%2F%2Fapkg.aiursoft.com)](https://apkg.aiursoft.com)
[![Docker](https://img.shields.io/docker/pulls/aiursoft/apkg.svg)](https://hub.docker.com/r/aiursoft/apkg)

Apkg is an APT repository server and Debian package publishing platform. It mirrors upstream Ubuntu repositories, signs repository snapshots, accepts `.apkg` package uploads, and serves packages through standard `apt update` and `apt install` workflows.

![screenshot](https://raw.githubusercontent.com/aiursoftweb/apkg/master/screenshot.png)

Default user name is `admin@default.com` and default password is `Admin@123456!`.

## Overview

### What is Apkg?

Apkg is built for Debian-compatible distribution work such as AnduinOS. It lets maintainers keep Ubuntu as an upstream source while publishing distribution-specific package overrides from a managed web portal or CI/CD pipeline.

Apkg provides:

- A signed APT repository server for Debian and Ubuntu clients.
- Upstream APT mirror synchronization.
- Repository snapshot signing and static export.
- `.apkg` bundle publishing for custom `.deb` packages.
- AppStream/DEP-11 generation with GNOME Software icons and server-hosted screenshots.
- A web dashboard for repositories, mirrors, certificates, package uploads, jobs, users, roles, and API keys.
- A `dotnet` global CLI for creating, building, publishing, pushing, and installing packages.

## CLI & SDK

### CLI

Install the CLI with the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0):

```bash
dotnet tool install --global Aiursoft.Apkg.Client
```

Update an existing installation:

```bash
dotnet tool update --global Aiursoft.Apkg.Client
```

Remove the CLI:

```bash
dotnet tool uninstall --global Aiursoft.Apkg.Client
```

Run `apkg --help` to explore commands.

See [Package Publishing](#package-publishing) for examples.

### SDK

Add the SDK to your .NET project:

```bash
dotnet add package Aiursoft.Apkg.Sdk
```

## Try

Try a running Apkg [here](https://apkg.aiursoft.com).

## Install with Docker

Run the installer with the desired port (omit it to choose an available port):

```bash
curl -fsSL https://raw.githubusercontent.com/aiursoftweb/apkg/master/install.sh | sudo bash -s -- 8080
```

Installation starts after three seconds; press Ctrl+C to cancel. Then open `http://localhost:8080`.

## Run manually

Requirements about how to run

1. Install [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [Node.js](https://nodejs.org/).
2. The .NET build automatically runs `npm ci` and `npm run build` to prepare the frontend assets. Node.js and npm must be available when building from source.
3. Execute `dotnet run --project src/Aiursoft.Apkg/Aiursoft.Apkg.csproj -- --urls http://localhost:5000` to run the app.
4. Use your browser to view [http://localhost:5000](http://localhost:5000).

## Run in Microsoft Visual Studio

1. Install the requirements described above; the build prepares the frontend assets.
2. Open `Aiursoft.Apkg.sln`, select `Aiursoft.Apkg` as the startup project, and press `F5`.

## Run in Docker

First, install Docker [here](https://docs.docker.com/get-docker/).

Then run the following commands in a Linux shell:

```bash
image=aiursoft/apkg
appName=apkg
sudo docker pull $image
sudo docker run -d --name $appName --restart unless-stopped -p 5000:5000 --mount type=volume,source=$appName-data,target=/data $image
```

That will start a web server at `http://localhost:5000` and you can test the app.

The docker image has the following context:

| Properties  | Value                           |
|-------------|---------------------------------|
| Image       | aiursoft/apkg               |
| Ports       | 5000                            |
| Binary path | /app                            |
| Data path   | /data                           |
| Config path | /data/appsettings.json          |

Keep `/data` persistent for configuration, the SQLite database, uploaded files and Data Protection keys. To use a host directory instead of the named volume, replace the mount argument with `-v /var/www/$appName:/data`.

## Usage

### Package Publishing

Create, build, and push a package:

```bash
apkg new --name my-package
apkg add --path ./my-package --file ./bin/my-tool --target /usr/bin/my-tool
apkg lint --path ./my-package
apkg publish --path ./my-package
apkg push ./my-package/bin/my-package.apkg --source https://apkg.example.com --api-key <your-api-key>
```

In CI, resolve versions and skip the complete build when every target already
exists on the destination:

```bash
apkg guess version --path ./my-package
apkg deploy --path ./my-package \
  --source https://apkg.example.com \
  --api-key <your-api-key> \
  --skip-existing
```

For build-only CI, query public package indexes without an API key or uploads:

```bash
apkg build --all --skip-existing --source https://apkg.example.com
```

The build is skipped only when every exact target version is published. Missing
versions or an unavailable index fall back to the normal build.

Add an Apkg repository to an APT client:

```bash
sudo apkg add-source https://apkg.example.com/api/sources/1
sudo apt update
sudo apt install my-package
```

### Fetch build inputs

Download explicitly named packages without installing them or changing host APT
configuration. Repository, suites, components, architecture, keyring and output
must be supplied; no host settings or extra pockets are inferred:

```bash
apkg fetch grub-common grub2-common grub-efi-arm64-bin \
  --repository https://ports.ubuntu.com/ubuntu-ports \
  --suite resolute --suite resolute-updates --suite resolute-security \
  --component main --arch arm64 \
  --signed-by ./keys/ubuntu-archive-keyring.gpg \
  --output ./grub-inputs --extract
```

`--package NAME` is the explicit alternative to the leading positional package
names. Use `--sources ./ubuntu.sources` for multiple repository/pocket pairs;
this replaces `--repository`, `--suite`, `--component` and `--signed-by`.
The sources file must explicitly specify `Signed-By` in each enabled stanza.
Keyrings must already exist and be trusted by the caller.

`fetch` compares Debian versions across every declared source, verifies repository
signatures and index/package hashes, and writes `manifest.json` plus
`debs/<input-id>/<package>_<version>_<arch>.deb`. `--extract` also produces
`extracted/<input-id>/`. No dependencies are automatically downloaded, no
maintainer scripts are run, and nothing is installed. Extraction requires
`dpkg-deb`; signature verification requires `gpgv` (and `gpg` for armored keys).

Projects can declare `BuildSource` and `BuildInput` items. Fetch them separately
for inspection, or let the existing build pipeline prepare them automatically:

```bash
apkg fetch --path ./my-package --distro ubuntu --suite resolute --arch arm64 \
  --output ./grub-inputs --extract
apkg build --path ./my-package --distro ubuntu --suite resolute --arch arm64
```

Build prepares inputs under `obj/inputs/<distro>/<suite>/<arch>/` and passes
`APKG_INPUTS_DIR` to prebuild commands. See [the build input reference](https://github.com/aiursoftweb/apkg/blob/master/docs/aosproj.md#构建原料-buildsource--buildinput)
for declarations, host/target architectures, source files and failure behavior.

### Package tests

Declare test entry points separately from build hooks:

```xml
<ItemGroup>
  <TestCommand Name="source" Profile="release"
               Run="bash tests/run.sh" TimeoutSeconds="600" />
  <TestCommand Name="desktop" Profile="gui"
               Run="bash tests/gui.sh" TimeoutSeconds="120" />
</ItemGroup>
```

```bash
apkg test --path ./my-package --profile release
apkg test --path . --recursive --profile release --list
apkg test --path . --recursive --profile release --report test-results.xml
```

The profile is mandatory and matched exactly. Entries run in declaration order,
in their package directory, through `/bin/sh`, with `APKG_TEST_PROFILE` set.
`Name` is unique within a profile. Names and profiles use letters, digits,
periods, underscores and hyphens; they must begin with a letter or digit.
`TimeoutSeconds` defaults to 600 and accepts 1–86400. Build `Condition`
attributes do not apply to tests: use a separate profile for a different
environment.

## Configuration

<a name="configuration-guide"></a>

The defaults run as a standalone application with SQLite, local accounts, local file storage, and no ClickHouse server. Change a setting only after preparing the dependency named in its comment.

The Docker image copies this file to `/data/appsettings.json` on its first start and keeps that copy on later starts. Mount `/data` as a persistent volume. To override a value without editing the file, use an environment variable with double underscores, such as `Storage__Path` or `AppSettings__OIDC__ClientSecret`.

```jsonc
{
  "ConnectionStrings": {
    "AllowCache": "True",

    "DbType": "Sqlite",
    "DefaultConnection": "DataSource=app.db"

    // sudo docker run -d --name db -e MYSQL_RANDOM_ROOT_PASSWORD=true -e MYSQL_DATABASE=template -e MYSQL_USER=template -e MYSQL_PASSWORD=template_password -p 3306:3306 hub.aiursoft.com/mysql
    //"DbType": "MySql",
    //"DefaultConnection": "Server=localhost;Database=template;Uid=template;Pwd=template_password;"
  },
  "Storage": {
    "Path": "/tmp/data",
    "PublicOrigin": "",
    "RequireDedicatedInlineOrigin": false,
    "AllowArbitraryInlineOnDedicatedOrigin": false,
    "SafeInlineMediaExtensions": ["svg"],
    "SafeInlineSvgSubfolders": ["project-logo"],
    "UploadPolicy": {
      "RequireAuthenticatedUser": false,
      "ReplaceSpacesWithHyphens": false
    },
    "ExportPath": "/tmp/export"
  },
  "AppSettings": {
    "AuthProvider": "Local", // OIDC or Local
    "DefaultRole": "",
    "PersistsSignIn": false,
    "OIDC": {
      // https://auth.aiursoft.com/application/o/template
      "Authority": "https://auth.aiursoft.com/application/o/template",
      "ClientId": "",
      "ClientSecret": "",
      "RolePropertyName": "groups",
      "UsernamePropertyName": "preferred_username",
      "UserDisplayNamePropertyName": "name",
      "EmailPropertyName": "email",
      "UserIdentityPropertyName": "sub"
    },
    "Local": {
      "AllowRegister": true,
      "AllowWeakPassword": true
    }
  },
  "GlobalSettings": {
    // You can initialize or override global settings here.
    // "Allow_User_Adjust_Nickname": "True"
    // "Allow_User_Adjust_Nickname": "True",
    // "BrandName": "Aiursoft",
    // "BrandHomeUrl": "https://www.aiursoft.com/",
    // "Icp": "",
    // "ProjectName": "Aiursoft Template"
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning",
      "Microsoft.EntityFrameworkCore.Database.Command": "Warning"
    },
    "Clickhouse": {
      "Enabled": false,
      "ConnectionString": "Host=localhost;Protocol=http;Port=8123;User=default;Password=;Database=AspNetCoreLogs",
      "TableName": "ApkgLogs"
    }
  },
  "AllowedHosts": "*"
}
```

### Shared settings

- `ConnectionStrings:AllowCache` caches EF Core query results in-process. Choose `Sqlite` for a local file or `MySql` for a prepared external database; change `DefaultConnection` with the provider. Migrations are applied at startup.
- `Storage:Path` is writable local file storage for Workspace and Vault. `PublicOrigin` is an optional second hostname routed to this same application's downloads, not an object-storage endpoint. Dedicated inline viewing requires its own DNS, TLS and reverse-proxy route; arbitrary inline content must use a cookie-free dedicated origin. Media/SVG allowlists constrain inline rendering, not upload permission. Upload token policy changes apply to newly issued tokens.
- `AppSettings:AuthProvider` selects `Local` accounts or `OIDC`. OIDC requires a reachable authority, client settings and the HTTPS `/signin-oidc` callback. Configure role, username, display-name, email and immutable `sub` claims; synchronized OIDC roles and `DefaultRole` govern local membership. `PersistsSignIn` controls persistent cookies. Local registration and password requirements follow `AppSettings:Local`.
- Uncommented `GlobalSettings` values override the database-backed administration UI; commented entries leave its values or built-in defaults in use.
- `Logging:LogLevel` controls application/framework verbosity. `Logging:Clickhouse` is optional application-log export and requires a prepared reachable database when enabled.
- `AllowedHosts` is the ASP.NET Core Host-header allowlist, not CORS. Use the intended public hostnames for a deployment.

`Storage:ExportPath` selects the static repository export directory (source default `/tmp/export`). Persist any external export directory separately, or override `Storage__ExportPath` to a path inside the persistent volume.

## Documentation

- [Design document](https://github.com/aiursoftweb/apkg/blob/master/docs/design.md)
- [`.aosproj` format](https://github.com/aiursoftweb/apkg/blob/master/docs/aosproj.md)
- [Development notes](https://github.com/aiursoftweb/apkg/blob/master/docs/development.md)
- [Operations guide](https://github.com/aiursoftweb/apkg/blob/master/docs/operations.md)
- [Build preflight and CI deployment](https://github.com/aiursoftweb/apkg/blob/master/docs/preflight.md)

## How to contribute

There are many ways to contribute to the project: logging bugs, submitting pull requests, reporting issues, and creating suggestions.

Even if you have push rights on the repository, you should create a personal fork and create feature branches there when you need them. This keeps the main repository clean and your workflow cruft out of sight.

We're also interested in your feedback on the future of this project. You can submit a suggestion or feature request through the issue tracker. To make this process more effective, we're asking that these include more information to help define them more clearly.

## License

Licensed under the [MIT License](https://github.com/aiursoftweb/apkg/blob/master/LICENSE).
