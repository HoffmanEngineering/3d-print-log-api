# Deployment

GitHub Actions, and the triggers differ in a way that matters:

- `ci.yml` — every push to `main` and every PR targeting `main`. Checks only, no deploy: formatting
  (`dotnet format --verify-no-changes`), build, EF model against migrations, tests, OpenAPI lint
  and vulnerable packages.
- `deploy.yml` — releases **only on pushing a `v*` tag**. Merging to `main` does not release; tag a
  commit to deploy it. A manual run (`workflow_dispatch`) builds and deploys nothing; it only tests
  the production SQL firewall path.

`deploy.yml` builds, publishes, and produces two artifacts — a `migration-script` for review
and an `efbundle` to apply. Its `test` job waits for CI's run on the same commit
(`.github/scripts/ci-passed.sh`) and runs the suite itself only when that run did not pass, so a
release never ships untested. The deploy job is gated on the `production` GitHub Environment, so it
waits for a required reviewer before running the bundle against the production database and
deploying to App Service. Review the `migration-script` artifact before approving. A release with
migrations needs the rebuild list in `docs/agents/database.md` ("Before asking for production
approval") first.

The bundle runs with `Command Timeout=900` appended to the connection string, because SqlClient's
30s default is what failed v1.12.0 (an index build on `Prints`). That is a per-statement ceiling,
and for a migration that `ALTER`s a hot table it is also how long the live app can block on that
table's schema lock — so a statement that needs more than that belongs in its own migration, not a
higher number.

The script comes from its own job, `migration-script`, which runs beside `build` on the
`migration-preview` environment (no reviewers; `v*` tags and `main` only). When `dotnet-ef
migrations list` cannot reach the database it does not fail: it reports every migration as
`"applied": null`, which the old step read as "no pending migrations" and turned into an empty
script. Any null is now an error.

To generate a migration script manually (e.g. for emergency patching):

```bash
dotnet ef migrations script <LastAppliedMigrationId> --project PrintLogApi --output migrations.sql --idempotent
```

### The app runs from the deployed zip, never from extracted files (#309)

Production is App Service **Linux** (stack `dotnet|11`; see "Changing the .NET version" below) on plan **B1**: one instance and no
deployment slots, so there is no staging slot to swap. `azure/webapps-deploy@v3` with the publish
profile deploys through Kudu's OneDeploy (`/api/publish?type=zip`). By default OneDeploy *extracts*
the zip over `/home/site/wwwroot` while the old process is still running and loading assemblies from
it. Every deploy from Oct 8 to Nov 7, 2026 produced a burst of `System.BadImageFormatException`
("Bad IL range", "Format of the executable (.exe) or library (.dll) is invalid"); on Oct 17 and 20
that was 139 and 72 HTTP 500s across ordinary endpoints.

The fix is the app setting **`WEBSITE_RUN_FROM_PACKAGE=1`**. With it, OneDeploy writes the zip to
`/home/data/SitePackages`, points `packagename.txt` at it and restarts, and the new process mounts
the zip read-only as `wwwroot`. Nothing ever changes a file under a running process, and a process
only ever sees one complete package. ([Run your app from a ZIP package](https://learn.microsoft.com/azure/app-service/deploy-run-package);
Kudu on Linux checks the setting in `PushDeploymentController`.) It needs no new credential, and the
workflow does not set it: it is App Service configuration, which only the owner changes.

- **`wwwroot` is read-only.** The app writes nothing there today (data protection keys live under
  `/home/ASP.NET`, uploads go to Blob Storage). Anything new that writes next to the binaries fails
  in production only.
- **A deploy still restarts the app**, so expect a few seconds of 502/503 on B1. Stopping the app
  around the deploy was considered and rejected: it needs an Azure service principal this repo does
  not have, and it turns those seconds into the whole upload.
- **Rollback** is a redeploy of an older tag. Old packages stay in `SitePackages` (Kudu prunes
  them), but switching `packagename.txt` by hand is not a supported path.
- If the setting is ever removed, deploys silently go back to extracting over the live process.
  Nothing in the workflow can see app settings with a publish profile, so check it with
  `az webapp config appsettings list` when the deploy-time exceptions come back.

After the deploy step, **"Wait for the API to serve"** (`.github/scripts/wait-until-serving.sh`)
polls `https://api.3dprintlog.com/health/ready` every 10 seconds for up to 10 minutes and passes on
three 200s in a row **whose `commit` is the released one**. `publish-release` and
`check-mcp-registry` need the deploy job, so a release is announced only once the new build is
serving and can reach SQL Server. The commit matters because the old process keeps answering while
the new one starts: v1.24.0's checks passed at 01:49 UTC, two minutes before the new process
finished starting. The .NET SDK stamps the commit into the assembly's informational version, so
nothing sets it by hand; a build outside a git checkout reports `null`. If the step times out, its
error names the commit that was answering instead: the migrations and the package are already
deployed, so check the App Service log for a failed start before re-running.

### Changing the .NET version

The app is framework-dependent, so it runs only on an App Service stack with its major version, and
the stack is App Service configuration that no workflow changes. A build for a newer .NET does not
start on the old stack, and an old build does not start on the new one (it does not roll forward
across majors). With no staging slot, the switch and the release go together:

1. Merge, tag, and let `deploy.yml` reach the production approval.
2. Switch the stack, which restarts the app; the old build stops serving here:
   `az webapp config set -g 3d-print-log-production -n 3d-print-log-api-prod --linux-fx-version "dotnet|11"`
   (`az webapp list-runtimes --os linux` lists the exact strings).
3. Approve the deploy at once. "Wait for the API to serve" passes when the new build answers.

To shorten the gap, set `DOTNET_ROLL_FORWARD=Major` as an app setting first: the old build then
starts on the new stack too. Remove it once the new build is serving. Rolling back means both steps
in reverse: the old stack string, and a redeploy of the older tag.

### The workflow opens the SQL firewall for its own runner

Two jobs connect to production Azure SQL (server `3d-print-log`, resource group
`3d-print-log-production`) from a GitHub-hosted runner: `migration-script` reads which migrations
are applied, and `deploy` runs the efbundle. The server's firewall allows `AllowAllWindowsAzureIps`
plus a few personal IPs, and a GitHub runner is not always on an Azure address. v1.23.0's first
deploy got `3.42.157.136` (AWS) and failed in "Run migrations" with error 40615 ("Client with IP
address ... is not allowed to access the server"); a rerun happened to land on Azure and passed.

So each of those jobs signs in to Azure with OIDC (`azure/login`, no stored credential) and runs
`.github/scripts/sql-firewall.sh`:

- **open** finds the runner's public IPv4 (ipify, with two fallbacks), creates a rule for exactly
  that address, and writes its name to the step output. In `deploy` this runs after the production
  approval, so the server is never open while a release waits for a reviewer.
- The connecting step retries for up to 5 minutes, because a new rule can take a few minutes to
  reach the server. "Run migrations" retries only on `Error Number:40615`, a login refusal, so no
  migration has started when it retries; any other failure stops at once.
- **close** deletes the rule in an `if: always()` step, so a failed or canceled step does not leave
  it. In `deploy` it runs right after the migrations, before the App Service deploy, and a failed
  delete warns (`continue-on-error`) rather than holding back a release whose migrations already
  ran.
- **Rule names** are `gha-deploy-<unix time>-<run id>-<attempt>-<job>`: unique per job, run and
  rerun, so concurrent runs never delete each other's rule. Every open first deletes any
  `gha-deploy-` rule older than 6 hours (the GitHub-hosted job limit, so no live job owns it).
  That covers the one case `always()` cannot: a runner that died mid-job.

**The identity** is an app registration, `github-3d-print-log-api-deploy`, with no client secret.
Azure trusts two federated subjects, `repo:HoffmanEngineering/3d-print-log-api:environment:production`
and `...:environment:migration-preview`, so only jobs on those environments can sign in, and both
environments accept only `v*` tags and `main`. Its one role assignment is a custom role scoped to
the SQL server that can read, create and delete firewall rules and nothing else. It grants no data
access (a firewall rule only lets the runner try to log in; the SQL logins are still the
`DB_CONNECTION_STRING*` secrets), and unlike the built-in SQL Server Contributor it cannot delete
databases or change server settings. The client, tenant and subscription ids are environment
secrets on both environments; they are identifiers, not credentials.

Alternatives considered: allowing GitHub's published Actions ranges (thousands of ranges, open
permanently); `sp_set_firewall_rule` in T-SQL (needs a server-admin login, and a connection to the
server in the first place); running migrations on App Service at startup (forbidden in production,
see AGENTS.md); a self-hosted runner in Azure (a VM to patch for a monthly job).

**Testing without a release.** Run the workflow by hand from `main`:
`gh workflow run deploy.yml --ref main`. On `workflow_dispatch` nothing builds or deploys:
`migration-script` opens the firewall, reads the migration state and closes it, and
`firewall-check` (it waits for the production approval) opens a rule with the production
environment's credential, shows it and deletes it. Afterwards
`az sql server firewall-rule list -g 3d-print-log-production -s 3d-print-log -o table` should show
no `gha-deploy-` rule.

#### One-time setup (owner, before the first tag after this change)

Without it, a tag fails at "Azure login" in `migration-script`, before anything is deployed. Run in
Git Bash, signed in with `az login` to the subscription that holds `3d-print-log-production`:

```bash
export MSYS_NO_PATHCONV=1   # keeps Git Bash from rewriting /subscriptions/... ids into Windows paths
REPO=HoffmanEngineering/3d-print-log-api
RG=3d-print-log-production
SUB=$(az account show --query id -o tsv)
TENANT=$(az account show --query tenantId -o tsv)
SQL_ID=$(az sql server show -g "$RG" -n 3d-print-log --query id -o tsv)
echo "$SUB $TENANT $SQL_ID"   # check this is the right subscription before going on

# 1. App registration and service principal (no client secret is ever created)
APP_ID=$(az ad app create --display-name github-3d-print-log-api-deploy --query appId -o tsv)
SP_ID=$(az ad sp create --id "$APP_ID" --query id -o tsv)

# 2. Federated credentials: only jobs on these two GitHub environments can sign in
for ENV in production migration-preview; do
  az ad app federated-credential create --id "$APP_ID" --parameters '{
    "name": "github-'"$ENV"'",
    "issuer": "https://token.actions.githubusercontent.com",
    "subject": "repo:'"$REPO"':environment:'"$ENV"'",
    "audiences": ["api://AzureADTokenExchange"]
  }'
done

# 3. Custom role: firewall rules only. A custom role cannot be made assignable at a single
#    resource, so it is assignable in the resource group and assigned to the server in step 4.
az role definition create --role-definition '{
  "Name": "SQL Firewall Rule Operator (3d-print-log)",
  "IsCustom": true,
  "Description": "Read, create and delete Azure SQL server firewall rules. No data access, no other server settings.",
  "Actions": [
    "Microsoft.Sql/servers/read",
    "Microsoft.Sql/servers/firewallRules/read",
    "Microsoft.Sql/servers/firewallRules/write",
    "Microsoft.Sql/servers/firewallRules/delete"
  ],
  "NotActions": [],
  "DataActions": [],
  "NotDataActions": [],
  "AssignableScopes": ["/subscriptions/'"$SUB"'/resourceGroups/'"$RG"'"]
}'

# 4. Assign it on the SQL server only. A new role can take a minute or two to become
#    assignable: if this says the role does not exist, wait and run it again.
az role assignment create --assignee-object-id "$SP_ID" --assignee-principal-type ServicePrincipal \
  --role "SQL Firewall Rule Operator (3d-print-log)" --scope "$SQL_ID"

# 5. The migration-preview environment: no reviewers, v* tags and main only
gh api -X PUT "repos/$REPO/environments/migration-preview" \
  -F 'deployment_branch_policy[protected_branches]=false' \
  -F 'deployment_branch_policy[custom_branch_policies]=true'
gh api -X POST "repos/$REPO/environments/migration-preview/deployment-branch-policies" -f name='v*' -f type=tag
gh api -X POST "repos/$REPO/environments/migration-preview/deployment-branch-policies" -f name=main -f type=branch

# 6. The three ids, on both environments
for ENV in production migration-preview; do
  gh secret set AZURE_CLIENT_ID --repo "$REPO" --env "$ENV" --body "$APP_ID"
  gh secret set AZURE_TENANT_ID --repo "$REPO" --env "$ENV" --body "$TENANT"
  gh secret set AZURE_SUBSCRIPTION_ID --repo "$REPO" --env "$ENV" --body "$SUB"
done
```

Then run the manual test above. Leave `AllowAllWindowsAzureIps` in place: the App Service itself
connects through it.
