# Workspaces

Read before touching ownership, access checks, workspaces or plan limits. The design is
`docs/superpowers/specs/2026-12-05-workspaces-design.md` (local, gitignored); this file is what the
code needs you to know.

## What a workspace is

Printers, spools (`Filament`), projects, device grants, connections, Spoolman connections and
webhook subscriptions belong to a **workspace**, through a `WorkspaceId` column. A **print belongs
to its printer's workspace**: it has no column of its own, and every print query scopes through
`Print.Printer.WorkspaceId`.

Every user has exactly one **personal** workspace (`WorkspaceKind.Personal`), created at sign-up
and deleted only with the user. **Shared** workspaces have members in roles (Owner, Admin, Member,
Viewer). Phase 0 (this code) has no endpoint that creates a shared workspace: everything a user
owns is in their personal workspace, and tests write shared workspaces to the database directly
(`WorkspaceTestKit`).

Phase 0 keeps today's status codes: a resource outside the caller's workspaces answers whatever
"not yours" answered before (404, 400 or 403 depending on the endpoint). The uniform 404 rule
arrives in Phase 1a.

## Getting a `WorkspaceCaller`

Services take a `WorkspaceCaller` (user, personal workspace, active workspace, role in every
workspace) instead of a bare user id.

- **Controllers:** `IWorkspaceContext.GetCallerAsync(ct)`. The active workspace is the credential's
  bound workspace (claim `printlog:workspace_id`), else the `X-Workspace` header, else personal. A
  header naming a workspace the caller is not a member of, or one that differs from the bound
  workspace, throws `WorkspaceNotFoundException`, which `WorkspaceExceptionFilter` answers with 404.
- **MCP tools:** `McpUserContext.RequireCallerAsync` (personal workspace in Phase 0).
- **Device tokens and Spoolman basic auth:** the grant's or connection's workspace travels as the
  `printlog:workspace_id` claim, and `IWorkspaceContext` makes it the active workspace.
  `WorkspaceClaimTypes.BoundWorkspaceId(User)` returns it for write checks. **Only some paths check
  it yet:** print create, claim and edit (`PrintsController.CredentialReaches`), the Moonraker
  `started` event, connections and bridges. Printer edits, slot load/unload, by-id print and
  printer reads, files and slicer settings build a roles-only caller and accept any workspace the
  user belongs to. In Phase 0 every grant is in its user's personal workspace, so nothing leaks;
  before Phase 1b pairs devices into shared workspaces, every `[DeviceAccess]` and Spoolman path
  must refuse other workspaces (put the bound workspace into `WorkspaceCaller`, or check it in one
  helper).
- **Background jobs and anything without a request:** `IWorkspaceCallers.ForUserAsync(userId,
  activeWorkspaceId: null, ct)`, or `PersonalWorkspaces.FindAsync` when only the id is needed (it
  never writes; `GetOrCreateAsync` saves the context).

Memberships are cached per user for ten minutes: call `IWorkspaceCallers.InvalidateAsync` after any
membership change.

## The conversion rules

- **Lists** read the active workspace: `query.InWorkspace(caller.ActiveWorkspaceId)`.
- **One resource by id** is looked up in all the caller's workspaces,
  `query.InWorkspaces(caller.WorkspaceIds)`, then its permission is checked against **its own**
  workspace with `IWorkspaceAccess.Can(caller, resource.WorkspaceId, action)`, or `CanEdit(caller,
  ws, createdById, own, any)` for "edit your own, Admins edit any".
- **Creates** take the target's workspace (a print takes its printer's) and check the create
  action there. Nothing moves between workspaces: a print cannot be pointed at a printer in another
  workspace, and a spool used by a print must be in the print's workspace.
- **Caches** key on the workspace: `ICacheVersionService.InvalidateResourceCaches(userId, ws)` on
  every write, `WorkspaceAndUserVersion(ws, user)` in keys. Versions are random, so the version
  alone separates workspaces; the analytics and printer summary keys also carry the workspace id,
  which keeps a key readable when you debug it.
- **Watch the silent change.** Swapping a `long userId` parameter for `long workspaceId` still
  compiles at every caller. Rename the method or add a parameter so each caller fails to compile and
  gets checked.

`WorkspaceScoping` (in `Workspaces/`) holds every `InWorkspace`/`InWorkspaces` filter. There are
**no global query filters**: public pages (the feed, public prints and projects, profiles, social
images) read across owners, so a query that skips `WorkspaceScoping` is unscoped. Review every new
query for it.

The role table is `WorkspacePermissions` (spec section 5); `WorkspaceAction` names each check.

Plan limits follow the workspace the data is in (`IPlanLimits.ForWorkspaceAsync`); what belongs to
the person (billing, supporter lines in email) follows the user (`ForUserAsync`).

Left per user in Phase 0, by design: cost settings (analytics price with the caller's
`UserSettings`), webhook subscription management, Spoolman fair use and tier, bridge management
lists, recaps and goals (the personal workspace). Phase 1 converts them.

## The SaveChanges hook and the catch-up job

`WorkspaceAssignment` runs at the start of every save: an owned row added without a `WorkspaceId`
gets its owner's personal workspace, created in the same save if needed. It keeps the many tests
and seeders that insert rows directly correct. `UserApiKey` is never assigned: a null workspace
there means a user key.

`WorkspaceCatchUpService` repeats the backfill (`BackfillWorkspaces`) after a deploy, because the
previous app version keeps writing rows without a workspace while the migrations run: once before
the app serves requests and once ten minutes later. Each table is filled on its own, so one failure
does not stop the rest. A spool whose number its personal workspace already holds is filled
without the number and renumbered on its first lookup by number. The `WorkspaceCatchUp` event
carries `Unassigned`, the owned rows still without a workspace after the run: above 0, those rows
are missing from lists, sync, webhooks and usage.
Outside Production only the ten-minute run happens, because the app migrates itself after hosted
services start. The ten-minute run is the last one: if it fails too (a timeout on a busy S0, or the 60 s limit on
the first run), or `Unassigned` stays above 0, restart the app. The first run repeats the fill
before the app serves requests.

The migrations are split for the same reason: `AddWorkspaces` is schema only, so its locks on the
live tables are short, and each waits at most 5 s for its lock (`Users` first, since the new tables'
foreign keys lock it too), then the migration rolls back and EF retries it after a pause. If the
retries run out, the deploy fails with nothing applied: rerun it.
`BackfillWorkspaces` builds the `WorkspaceId` indexes online and fills
rows in batches of 2,000, outside any transaction.

Both are temporary. The cleanup migration (`WorkspaceId` NOT NULL, dropping `Printer.UserId` and
`User.LastSpoolNumber`), due once Phase 1 has been live a release, removes the hook and the
catch-up job with them. Until then a personal workspace reserves spool numbers on its owner's
`Users.LastSpoolNumber` first, then raises the workspace's counter
(`FilamentService.ReserveSpoolNumberAsync`): the release before workspaces numbers spools with an
atomic increment of the user's counter, so both releases queue on the same row and cannot take the
same number.

## Account deletion

`UserDeletionService` deletes the user's memberships, their personal workspace and any shared
workspace where they are the only member, after the user's own rows. Rows a former member left in
such a workspace would fail that delete; Phase 1 must delete its contents by `WorkspaceId`. Blocking deletion while the
user is the last Owner of a workspace with other members arrives in Phase 1.

`Memberships.UserId` and `Workspaces.CreatedById` cascade from `Users` (`CascadeWorkspaceUserDeletes`),
so the release before workspaces, which deletes the Users row without knowing these tables, can
still delete accounts during a deploy or after a rollback. Phase 1 must reassign a shared
workspace's creator before the user row goes (spec 9.2), or the cascade tries to delete that
workspace too.

## Tests

- `CrossTenantIsolationTests` calls every routed endpoint as a stranger with a victim's ids in the
  route and fails if the victim's marker comes back. A new route parameter needs an entry in
  `ValueFor`; the sweep fails naming it until it has one.
- `WorkspaceTestKit` seeds users, shared workspaces with members in roles, and sends requests in a
  workspace (`X-Workspace`). Seed memberships before the user's first request (the cache).
- `TestCallers.For(services, userId)` builds a caller synchronously for tests that call services
  directly; pass `.PersonalWorkspaceId` where a service now takes a workspace.
