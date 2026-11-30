# Deploy the .NET backend from GitHub to Render

Prepared 30 November 2026 for the backend-only repository layout you confirmed:

```text
repository/
  CRM.sln
  Dockerfile
  .dockerignore
  .config/dotnet-tools.json
  CRM/
    CRM.csproj
    Program.cs
    appsettings.Example.json
  docs/
```

This prepares a Docker deployment of the existing .NET 8 API. It does not push to GitHub, create a Render service/database, migrate a database or transfer local records/files. Application routes, schema, business rules and cookie/CSRF policy are unchanged.

The image deliberately matches the current `net8.0` project rather than silently upgrading it. Microsoft ended .NET 8 support on 10 November 2026; plan a supported-framework upgrade before treating this as a production deployment. That upgrade and its compatibility testing are separate from these deployment files. See the [official support policy](https://dotnet.microsoft.com/en-us/platform/support/policy).

## 1. Push the deployment files

Review and commit the Dockerfile, .dockerignore, local tool manifest, safe settings example, .gitignore update and this guide in your existing backend GitHub repository. The Dockerfile belongs beside CRM.sln, not inside the inner CRM project folder.

Local appsettings.json/appsettings.Development.json, .env files, private App_Data files and build/test artifacts are excluded from the image. The Git ignore update protects new local settings/uploads from accidental commits. It does not remove files already tracked by Git.

Before pushing, check whether real database credentials are already tracked. If appropriate, remove only the local settings from tracking with `git rm --cached CRM/appsettings.json CRM/appsettings.Development.json`; that command keeps your local copies. Skip any filename that is not tracked. If a real password was already published, replace that credential separately. Never put a hosted database password into the Dockerfile or this example.

On a fresh local checkout, copy CRM/appsettings.Example.json to CRM/appsettings.json and fill in your own local connection and absolute private-storage path. Existing local files are not replaced by this preparation.

## 2. Create the hosted PostgreSQL database

In Render choose **New > Postgres**. Choose the same region for the database and API. Record the database Host, Database, Username and Password from its connection details. Your local `localhost` database is not reachable as the Render container's localhost.

The API uses Npgsql's semicolon-separated connection-string format, not a raw `postgresql://...` URL. For example:

```text
Host=YOUR_HOST;Port=5432;Database=YOUR_DATABASE;Username=YOUR_USER;Password=YOUR_PASSWORD;SSL Mode=Require
```

Use the internal host for the API in the same Render region. Use the external host when running migration tooling from your own computer. Follow the provider's certificate/SSL settings; for public connections, prefer `SSL Mode=VerifyFull` when the provider host/certificate chain supports it. Do not add `Trust Server Certificate=true` as a generic fix for a wrong hostname.

## 3. Apply existing EF migrations to the new database

The API does not apply migrations automatically at startup. Use a new empty hosted database for this first deployment. Existing populated legacy databases require their own reviewed conversion plan; the finalized ERD migration intentionally rejects unsupported legacy histories.

From the folder containing CRM.sln:

```text
dotnet tool restore
dotnet ef --version
```

The repository-local tool is pinned to EF 8.0.11 to match the project packages; it does not replace your global tool. Then, in PowerShell, enter the **external hosted database connection string** without putting it in a source file:

```powershell
$renderConnection = Read-Host 'External connection string for the NEW Render database' -AsSecureString
if ($renderConnection.Length -eq 0) {
    throw 'No connection string supplied. No migration was run.'
}
$previousRenderDbConnection = $env:ConnectionStrings__DefaultConnection
try {
    $env:ConnectionStrings__DefaultConnection = [System.Net.NetworkCredential]::new('', $renderConnection).Password
    dotnet ef database update --project CRM/CRM.csproj
} finally {
    $env:ConnectionStrings__DefaultConnection = $previousRenderDbConnection
    $renderConnection.Dispose()
    Remove-Variable renderConnection -ErrorAction SilentlyContinue
    Remove-Variable previousRenderDbConnection -ErrorAction SilentlyContinue
}
```

Confirm the host and database identify your intended new Render database before running the update. This command is a manual deployment step, not something already executed here. Migrations create schema/stages and the existing signup roles; they do not copy local users, passwords, Contacts, Properties or uploaded files. Moving existing data requires a separate database-and-file transfer plan.

## 4. Create the Render Web Service

Choose **New > Web Service > Git Provider**, connect GitHub and select your backend repository and deployment branch.

| Setting | Value |
| --- | --- |
| Language/runtime | Docker |
| Root Directory | Leave blank |
| Dockerfile Path | `./Dockerfile` |
| Docker Build Context | `.` |
| Docker Command | Leave blank; use the Dockerfile command |
| Health Check Path | `/swagger/index.html` |
| Region | Same as PostgreSQL |

The container listens on `0.0.0.0:$PORT`, defaulting to 10000. Local launchSettings.json ports are not used by the container. Render supplies public HTTPS and proxies requests to the container's HTTP listener; the image enables ASP.NET's cloud forwarded-header support for this ingress. Do not expose its HTTP listener directly as an untrusted public server with that proxy setting.

## 5. Add environment variables and storage

In the service's environment settings, configure:

| Key | Value |
| --- | --- |
| `ConnectionStrings__DefaultConnection` | The hosted Npgsql connection string, using the internal host when available |
| `DefaultCommissionRate` | `0.03` (also the image default) |
| `ASPNETCORE_ENVIRONMENT` | `Production` (image default) |

For document uploads and retained files, attach a **persistent disk** at `/var/data` on a plan supporting disks, then set:

| Key | Value |
| --- | --- |
| `DocumentStorage__RootPath` | `/var/data/documents` |

Render's default filesystem is ephemeral. Do not enable real retained uploads by pointing this setting at an ephemeral folder. Without a configured storage root, file operations safely report unavailable rather than use your local Windows path. A free service without a persistent disk can be used for limited API checks but does not provide the required retained-upload storage.

The image sets `LOCALAPPDATA=/var/data`, which ASP.NET's default key repository uses ahead of its Unix home-directory fallback. Data Protection keys therefore use `/var/data/ASP.NET/DataProtection-Keys`. Mounting the same persistent disk retains cookie/CSRF keys as well as document files. The container's home directory is unchanged; the disk is not mounted at `$HOME`. Keep keys and files private; neither is publicly served. This uses a single disk-backed instance, not a shared-key/shared-file multi-instance architecture. SSH/dashboard-shell configuration is separate and is not claimed tested here.

## 6. Deploy and verify

Click **Deploy Web Service**. Follow the build/deploy logs. Check:

1. `https://YOUR-SERVICE.onrender.com/swagger/index.html` loads.
2. `GET https://YOUR-SERVICE.onrender.com/api/auth/csrf` returns a token over HTTPS.
3. Registration/login and an authenticated read succeed against the migrated hosted database using the existing CSRF/cookie flow.
4. If a disk is attached, upload and download a synthetic document. Verify it survives a redeploy; also verify retained deleted files and Won protection through the normal workflow.

The Swagger health path proves the process is serving; it does not prove database connectivity or migrations. A 500 on a database action can mean missing migrations or a wrong connection. A 503 on uploads can mean missing storage configuration or an unwritable path. Redirect loops/secure-cookie failures require checking the forwarded HTTPS scheme.

The current React client uses relative `/api` calls through Vite in development and SameSite=Strict production cookies. Deploying only this backend does not deploy or automatically connect the React app. Production frontend hosting/proxy/origin configuration must be planned before claiming browser login works from a separate site; no wildcard CORS or cookie-policy weakening is introduced here.

## Local Docker check when Docker is installed

From the backend repository root:

```text
docker build -t realestate-crm-api .
```

Use environment variables/secret management for a test container connection; do not bake credentials into an image. Docker is not available in this workspace, so an image build/run and a real Render deployment must still be verified. The separately recorded portable Release publish check does not prove Linux/container/Render behavior.

Local preparation checks passed on 30 November 2026: the repository-local EF tool restored and reported 8.0.11, a clean portable Release publish succeeded with local settings excluded, and independent configuration review found no blocking issue. Existing application code/local settings were preserved. No database migration, GitHub push or Render deployment was executed. Linux startup, disk permissions and key/file persistence across actual Render redeploys remain verification steps for the first deployment.

## References

- [Render Docker deployment](https://render.com/docs/docker)
- [Render monorepo/root directory rules](https://render.com/docs/monorepo-support)
- [Render web service ports](https://render.com/docs/web-services)
- [Render PostgreSQL connections](https://render.com/docs/postgresql-creating-connecting)
- [Render persistent disks](https://render.com/docs/disks)
- [ASP.NET forwarded headers](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer?view=aspnetcore-8.0)
- [ASP.NET container key persistence](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/default-settings?view=aspnetcore-8.0)
- [ASP.NET default key directory source](https://github.com/dotnet/aspnetcore/blob/v8.0.11/src/DataProtection/DataProtection/src/Repositories/DefaultKeyStorageDirectories.cs)
