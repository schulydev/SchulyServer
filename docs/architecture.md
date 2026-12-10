# Architecture

Use this page to find where code belongs in SchulyServer and how to add to it. The server is a
clean-architecture solution with CQRS. Thin controllers send commands and queries through
[Mediator](https://github.com/martinothamar/Mediator) to handlers in the application layer.
Persistence and external integrations live in infrastructure.

## Projects

The solution file is `Schuly.API.slnx`.

| Project | Role |
|---|---|
| `Schuly.API` | Entry point. Controllers, sign-in wiring and `/auth` endpoints, OpenAPI and Scalar, startup migrations, plugin host, MCP server, Helply. Owns the API `Dockerfile`. |
| `Schuly.Application` | CQRS commands and queries, Mediator handlers, DTOs, mappers, authorization and pipeline behaviors. Must not reference Infrastructure. |
| `Schuly.Domain` | Pure entities (`School`, `Class`, `Exam`, `Grade`, `Absence`, `AgendaEntry`, `ApplicationUser`, `SchoolUser`, `Teacher`, `SchoolSystem`, `SemesterReport`, `StudentDocument`, and more). Each inherits `Base` (`Id`, `CreatedAt`, `UpdatedAt`). |
| `Schuly.Infrastructure` | `SchulyDbContext` (including the sign-in tables), user services, storage, the plugin secrets vault, the plugin contract services (`Plugins/`), repositories. |
| `Schuly.Sandbox` | Helply's sandbox sidecar, with its own image `ghcr.io/schulydev/schuly-sandbox`. |
| `Schuly.Frontend` | The Angular 22 web app, built with Bun. It isn't part of the solution file. The API image serves it from `wwwroot`. |
| `Schuly.Tests`, `Schuly.Tests.Plugin` | Test projects (TUnit). |

`Schuly.Plugin.Abstractions` is a NuGet `PackageReference`, not a project reference. The abstractions
and the plugins live in separate repositories.

## Layering rules

- Dependencies point inward: `API → Application → Domain`, and `Infrastructure → Application/Domain`.
- `Schuly.Application` must not reference `Schuly.Infrastructure`. Handlers depend on abstractions,
  and the API project registers the concrete services in `Program.cs`.
- `Schuly.Domain` has no project dependencies.

## Request pipeline

`Program.cs` registers three pipeline behaviors, which run in this order:

1. `AuthorizationBehavior`: throws if a request type has no `[AllowAuthenticated]` attribute.
2. `NotificationOriginBehavior`: marks the request as user-initiated, so the user's own actions never
   produce a push notification.
3. `PluginEventBehavior`: sends backend commands to plugin event handlers.

Mediator source generation registers handlers, so adding the classes is enough.

## Add an entity and endpoint

1. **Entity:** add it to `Schuly.Domain`, inheriting `Base`.
2. **DbSet and configuration:** add them to `Schuly.Infrastructure/SchulyDbContext.cs`.
3. **Migration:** see [Migrations](migrations.md).
4. **Command or query:** add it to `Schuly.Application/Commands/<Entity>/` or `Queries/<Entity>/`.
5. **Handler:** add it next to the command or query.
6. **Controller:** add a thin one to `Schuly.API/Controllers/` that delegates to Mediator.

## Document storage

Student documents and avatars live in an S3-compatible bucket. The bundled dev and self-hosting stacks
use SeaweedFS, and any S3 implementation works without a code change. See
[Configuration](setup/configuration.md#document-storage-s3) for the settings.

The backend proxies every byte. Clients never receive S3 URLs or connect to storage directly:

- Upload with `POST /api/students/{id}/documents` (multipart).
- Download from `GET /api/documents/{id}`, which returns a file response.

Pictures work the same way. You upload your own with `PUT /api/me/avatar`; plugins store a linked
account's picture through `ILinkedAccounts.SetPictureAsync` and a school account's own picture through
`ILinkedAccounts.SetSchoolUserPictureAsync`. The database holds only a bare blob key, and
the DTOs carry an API path under `/api/avatars/...`. Every avatar route needs the normal sign-in and
answers only the picture's owner, so clients load pictures with their bearer token. See
[Pictures](setup/configuration.md#pictures).

## MCP server and Helply

`/mcp` is a stateless Streamable HTTP server. Its tools live in `Schuly.API/Mcp/Tools`, and its auth
lives in `Schuly.Infrastructure/Mcp`. MCP tokens and `/api` JWTs don't work on each other's endpoints.

Apps sign in through Schuly's own OAuth 2.1 server (code + PKCE S256, rotating refresh tokens). There is
no dynamic client registration: an app's `client_id` is an https URL that serves its client metadata
document ([OAuth Client ID Metadata Documents](https://datatracker.ietf.org/doc/draft-ietf-oauth-client-id-metadata-document/)),
and the server advertises `client_id_metadata_document_supported`. `McpClientMetadataFetcher` fetches it
through `SsrfGuard` (public addresses only, checked when the socket connects; no redirects, 5 s, 64 KB,
JSON only), validates it and caches it by its `Cache-Control` (5 minutes to 24 hours). The consent page
shows the app's name next to its website and redirect hosts, because the name is the app's own claim, and
shows the logo through a copy the server fetched. Apps without support use an API key.

Every tool needs `[McpAccess(area, level)]`, and deletes also need `[McpDestructive]`. A new tool
without `[McpAccess]` is visible to every connection.

## API keys on the REST API

A user API key (`schuly_pat_...`, shown once, stored as a SHA-256 hash) authenticates `/mcp` and an
allow-listed part of `/api`. Keys made before the REST API accepted them (`schuly_mcp_...`) keep working.

- **Scheme.** `/api` has a policy scheme (`SchulyApi`): a bearer token with an API key prefix goes to
  `ApiKeyAuthenticationHandler`, anything else to the sign-in JWT. The key principal has `sub` (the
  owner), `schuly_auth=api_key`, the key id, the scopes the key's permissions currently amount to
  (read from the key on every request) and no roles.
- **Default deny.** An endpoint opts in with `[ApiKeyAccess(area, level)]` (the same `McpArea` and
  `McpAccessLevel` as MCP tools; several attributes must all be satisfied). An action must list every
  area its response contains, including nested DTO data (`SchoolUsers` also needs Grades and
  Absences, `Class` also Calendar, Exams, Grades and Absences, `SemesterReports` also Absences); a test walks each response DTO graph
  and fails on an uncovered or unmapped DTO. `ApiKeyAccessMiddleware`
  answers 403 to a key on any endpoint without it, or whose scope the key lacks. Account, sign-in,
  linking, plugins, export, notifications, Helply and the key and connection endpoints are never
  attributed. `api/mcp/*` is additionally JWT-only (`[Authorize(AuthenticationSchemes = "Bearer")]`),
  so a key can't mint keys. Writes are open only for absences.
- **Limits and audit.** Key requests are rate limited per key (120 per minute) and don't count towards
  the user's own limit. Each call adds a `McpActivity` row with `Surface=Rest`, the method, the route
  template and the status code. It never stores bodies, query strings, IPs or user agents. Creating a
  key mails the owner (name and expiry only, never the key) when SMTP is configured.
- **OpenAPI.** `/openapi/public.json` (served in every environment) lists exactly the actions that
  carry `[ApiKeyAccess]`, with the API key as the only security scheme and `x-schuly-scope` on each
  operation. It's generated from the attribute, so it can't drift from what keys may call. The full
  `/openapi/v1.json` and Scalar stay development-only, and `v1` also declares the `ApiKey` scheme.

Helply is in `Schuly.API/Helply`. See [Configuration](setup/configuration.md#helply) for Helply and
[MCP server](setup/configuration.md#mcp-server) for the MCP settings.

## Plugin host

The web app keeps recent Microsoft mail and chats in the browser and draws them before asking the server.
[Browser cache](#browser-cache) explains what it holds.

The backend hosts plugins that implement `ISchulyPlugin` from `Schuly.Plugin.Abstractions`. The runtime
is in `Schuly.API/Plugins`:

- It downloads plugins from a registry into `/app/plugins` at runtime.
- It loads each plugin into its own collectible `AssemblyLoadContext`, with a child DI container.
- Plugins can register controllers, minimal-API endpoints, and recurring background tasks. The host's
  scheduler runs each task by name in the owning plugin's DI scope.
- `PluginScopeMiddleware` runs plugin requests in the owning plugin's DI scope.

See [Plugin management](plugin-management.md) for the registry, hot-swap, and background tasks.

### What a plugin can reach

Plugins never get `SchulyDbContext` or the backend's entities. The host registers these contract
services in each plugin's container:

| Service | Backed by |
|---|---|
| `ISchoolData` | `PluginSchoolData` over `SchulyDbContext`, stamped with the plugin's assembly name as `Source` |
| `IPluginVault` | The persistent vault, namespace `plugin:<Name>` |
| `IPluginFileStore` | `IDocumentStorage` (encrypted S3) |
| `IPluginUserContext` | The current request's user |

Synced rows (`AgendaEntry`, `Absence`, `Grade`, `StudentDocument`) carry `Source` and `ExternalId`,
unique per student. A null `Source` means someone entered the row by hand, and no plugin touches it.

A plugin may write only to students whose `SchoolUser.Source` is its own. The first plugin that
provisions or syncs a student with no source adopts that student.

### Hand-entered data

Schuly works without any plugin. Under `api/me`, a signed-in user can:

- Create their own school with `POST api/me/schools`, which makes them its student.
- Add, change, and remove their own grades with `api/me/grades`. The subject and exam are created as
  needed.

Absences and agenda entries use the regular endpoints. Hand-entered rows have a null `Source`, so no
sync touches them. The API refuses a manual change or delete of a synced row and names the plugin.

Times on manual writes must carry a UTC offset (`...Z` or `+02:00`). The API rejects times without one.

### Contract compatibility

Before it creates a plugin, `PluginContract` checks which `Schuly.Plugin.Abstractions` version the
plugin was built against:

- **Before 1.0:** the MAJOR.MINOR must match.
- **From 1.0:** the MAJOR must match, and the plugin's MINOR can't be newer than the host's.

`PluginContract` also refuses a plugin that references `Schuly.Domain`, `Schuly.Infrastructure`,
`Schuly.Application`, or `Schuly.API`. Refusal errors name both versions.

## Browser cache

The web app follows OutNote's
[frontend and API guide](https://github.com/PianoNic/OutNote/blob/main/docs/frontend-and-api.md). It draws saved
answers from IndexedDB at once, then asks the plugin with `If-None-Match`. A 304 redraws nothing. The plugin's side
is described in [Microsoft response cache](https://github.com/schulydev/SchulyPlugins/blob/main/docs/microsoft-response-cache.md).
Lists refresh every 30 seconds and an open chat every 15, only while the tab is visible.

It holds mail lists, opened and prefetched mail with its body, the chat list, and the messages of opened chats, for one
database per signed-in user. **IndexedDB isn't encrypted.** Anyone with access to that browser profile can read it.

| Event | What happens |
|---|---|
| Sign-out, account deletion, a session that can't be renewed | Every Schuly database in this browser is deleted, for every user |
| Unlinking an account | That account's saved answers are deleted |
| Opening the app | Saved answers older than 30 days, and those past the newest 300, are deleted |

A browser that is closed while signed in and never opened again keeps its data, because no code runs to delete it.

Mail bodies are sanitized when they are drawn, as before, wherever they came from.

There's no service worker. The guide's version serves the app's files from a fixed list that changes on every release, and
Angular's file names change on every build, so it needs a release step this project doesn't have. A stale `index.html`
would keep users on an old version.
