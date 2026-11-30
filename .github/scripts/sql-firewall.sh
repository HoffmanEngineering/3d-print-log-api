#!/usr/bin/env bash
# Opens and closes a temporary Azure SQL server firewall rule for this runner's public IP, so the
# deploy workflow reaches production SQL whatever IP GitHub gives the runner. The server's
# AllowAllWindowsAzureIps rule only covers runners that happen to get an Azure address; v1.23.0's
# deploy got an AWS one and failed with error 40615. See docs/agents/deployment.md.
#
#   sql-firewall.sh open <label>      Creates the rule, writes its name to $GITHUB_OUTPUT as
#                                     rule-name, and first deletes stale rules from earlier runs.
#   sql-firewall.sh close <rule-name> Deletes the rule. A blank name is a no-op.
#
# Needs an `az` session (azure/login) and SQL_RESOURCE_GROUP and SQL_SERVER in the environment.
set -euo pipefail

# Every rule this script creates is named gha-deploy-<unix time>-<run id>-<attempt>-<label>: the run
# id, attempt and label keep concurrent jobs and reruns apart, and the time lets a later run tell a
# rule left behind by a runner that died (no cleanup step ran) from one a running job still needs.
PREFIX="gha-deploy-"
# GitHub-hosted jobs are killed after 6 hours, so an older rule belongs to no live job.
STALE_AFTER_SECONDS=$((6 * 60 * 60))

: "${SQL_RESOURCE_GROUP:?SQL_RESOURCE_GROUP is not set}"
: "${SQL_SERVER:?SQL_SERVER is not set}"

runner_ip() {
  local url ip
  for url in https://api.ipify.org https://checkip.amazonaws.com https://ifconfig.me/ip; do
    ip=$(curl -fsS --max-time 10 "$url" 2>/dev/null | tr -d '[:space:]') || continue
    if [[ "$ip" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}$ ]]; then
      echo "$ip"
      return 0
    fi
  done
  return 1
}

prune_stale_rules() {
  local now name created
  now=$(date +%s)
  az sql server firewall-rule list --resource-group "$SQL_RESOURCE_GROUP" --server "$SQL_SERVER" \
    --query "[?starts_with(name, '$PREFIX')].name" --output tsv |
    while read -r name; do
      created=${name#"$PREFIX"}
      created=${created%%-*}
      [[ "$created" =~ ^[0-9]+$ ]] || continue
      if (( now - created > STALE_AFTER_SECONDS )); then
        echo "Deleting stale firewall rule $name"
        az sql server firewall-rule delete --resource-group "$SQL_RESOURCE_GROUP" \
          --server "$SQL_SERVER" --name "$name" --output none ||
          echo "::warning::Could not delete stale firewall rule $name on $SQL_SERVER."
      fi
    done
}

case "${1:-}" in
  open)
    label=${2:?usage: sql-firewall.sh open <label>}
    if ! ip=$(runner_ip); then
      echo "::error::Could not determine this runner's public IPv4 address."
      exit 1
    fi
    name="${PREFIX}$(date +%s)-${GITHUB_RUN_ID}-${GITHUB_RUN_ATTEMPT}-${label}"
    # Written before the rule exists, so the cleanup step has the name even if creation fails
    # halfway or the job is canceled during it.
    echo "rule-name=$name" >> "$GITHUB_OUTPUT"
    prune_stale_rules || echo "::warning::Could not list firewall rules to prune stale ones."
    az sql server firewall-rule create --resource-group "$SQL_RESOURCE_GROUP" --server "$SQL_SERVER" \
      --name "$name" --start-ip-address "$ip" --end-ip-address "$ip" --output none
    echo "Opened firewall rule $name for $ip on $SQL_SERVER."
    ;;
  close)
    name=${2:-}
    if [ -z "$name" ]; then
      echo "No firewall rule was opened; nothing to close."
      exit 0
    fi
    az sql server firewall-rule delete --resource-group "$SQL_RESOURCE_GROUP" --server "$SQL_SERVER" \
      --name "$name" --output none
    echo "Closed firewall rule $name on $SQL_SERVER."
    ;;
  *)
    echo "usage: sql-firewall.sh open <label> | close <rule-name>" >&2
    exit 2
    ;;
esac
