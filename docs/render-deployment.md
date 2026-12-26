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

## 2. Connect the Supabase PostgreSQL project

Updated for your chosen topology: **React -> .NET API on Render -> PostgreSQL on Supabase**. You have already created the Supabase project. You do not need to create a second database in Render.

The API already references `Npgsql.EntityFrameworkCore.PostgreSQL` and reads `ConnectionStrings:DefaultConnection`. Keep the existing ASP.NET Identity cookie/CSRF authentication. Do not install `@supabase/server`/supabase-js, run `npx skills add`, or introduce Supabase Auth/JWT validation merely to host this database. Supabase's JavaScript-server onboarding prompt is a different integration.

In the Supabase project dashboard, open **Connect** and locate the PostgreSQL connection string. Choose **Session pooler** for an IPv4-compatible persistent backend connection. Copy its exact Host, Port, Database and User. Do not derive the pooler host from the region or project URL; it includes a cluster index and must be copied from the dialog.

The API uses Npgsql's semicolon-separated connection-string format, not a raw `postgresql://...` URL. Set Render's `ConnectionStrings__DefaultConnection` to:

```text
Host=SESSION_POOLER_HOST_FROM_CONNECT;Port=5432;Database=postgres;Username=postgres.YOUR_PROJECT_REF;Password=YOUR_DATABASE_PASSWORD;SSL Mode=Require
```

Replace placeholders with the exact dialog values. Use the database password chosen when creating the Supabase project (or reset it in Supabase's database settings). It is not the publishable key, secret/service key or your Supabase account-login password. The `SUPABASE_URL`, `SUPABASE_PUBLISHABLE_KEY`, `SUPABASE_SECRET_KEY` and `SUPABASE_JWKS_URL` variables are not consumed by this Npgsql-based CRM integration. Put the actual connection string in Render's secret environment setting, not GitHub or chat.

Session pooler uses port **5432** and a pooled username such as `postgres.PROJECT_REF`. The transaction pooler on **6543** has different session/prepared-statement limitations and is not the chosen configuration. A direct endpoint is another option when IPv6 or the Supabase IPv4 add-on is available; its username is normally `postgres`. Copy each mode's complete details rather than mixing host/user fields across modes.

For migrations, Supabase recommends a direct connection where reachable. If your operator network cannot reach the direct endpoint, use a session-mode connection that preserves the required session/transaction behavior; do not use the transaction pooler for this migration run. Keep TLS enabled. Prefer `SSL Mode=VerifyFull` when the provider hostname/certificate chain supports it; do not add `Trust Server Certificate=true` as a generic fix for a wrong hostname.

Before creating CRM tables, disable the unused **Supabase Data API** in its Data API settings if this project is used only through your .NET backend. The CRM's per-record permissions live in the .NET services, not in Supabase Auth/RLS policies. Do not expose those tables directly through publishable-key REST/GraphQL access that bypasses the backend. This is a dashboard step for the operator; no Supabase setting is changed automatically here. Supabase's managed `auth`/`storage` schemas are separate from the CRM tables; do not delete them.

## 3. Apply existing EF migrations to the new database

The API does not apply migrations automatically at startup. Apply the existing CRM migrations to the new Supabase project before using CRM endpoints. Here, new/empty means no existing CRM tables/data to convert, not removal of Supabase's managed schemas. Existing populated legacy CRM databases require their own reviewed conversion plan; the finalized ERD migration intentionally rejects unsupported legacy histories.

From the folder containing CRM.sln:

```text
dotnet tool restore
dotnet ef --version
```

The repository-local tool is pinned to EF 8.0.11 to match the project packages; it does not replace your global tool. Then, in PowerShell, enter the **Supabase migration connection string** selected above without putting it in a source file:

```powershell
$renderConnection = Read-Host 'Connection string for the NEW Supabase CRM database' -AsSecureString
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

Confirm the host, pooled/direct username and database identify your intended Supabase project before running the update. This command is a manual deployment step, not something already executed here. Migrations create CRM schema/stages and the existing signup roles; they do not copy local users, passwords, Contacts, Properties or uploaded files, and do not adopt Supabase Auth. Moving existing data requires a separate database-and-file transfer plan.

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
| Region | Prefer a location close to your Supabase database |

The container listens on `0.0.0.0:$PORT`, defaulting to 10000. Local launchSettings.json ports are not used by the container. Render supplies public HTTPS and proxies requests to the container's HTTP listener; the image enables ASP.NET's cloud forwarded-header support for this ingress. Do not expose its HTTP listener directly as an untrusted public server with that proxy setting.

## 5. Add environment variables and storage

In the service's environment settings, configure:

| Key | Value |
| --- | --- |
| `ConnectionStrings__DefaultConnection` | The Supabase Npgsql connection string from section 2 |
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

Choosing Supabase PostgreSQL does not move document binaries into Supabase Storage. The existing private filesystem provider still needs the Render persistent disk described above; adopting an object-storage provider would be a separate change.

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
- [Supabase PostgreSQL connections and pooler modes](https://supabase.com/docs/guides/database/connecting-to-postgres)
- [Supabase Data API access](https://supabase.com/docs/guides/api/securing-your-api)
- [Render persistent disks](https://render.com/docs/disks)
- [ASP.NET forwarded headers](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer?view=aspnetcore-8.0)
- [ASP.NET container key persistence](https://learn.microsoft.com/en-us/aspnet/core/security/data-protection/configuration/default-settings?view=aspnetcore-8.0)
- [ASP.NET default key directory source](https://github.com/dotnet/aspnetcore/blob/v8.0.11/src/DataProtection/DataProtection/src/Repositories/DefaultKeyStorageDirectories.cs)
