#!/usr/bin/env bash
# How long the pull requests' runs of ci.yml took, from the push to the gate: the median and the 90th percentile of the
# last days, against the budget (PLAN section 6.3, CI-10). Over it, opens an issue, once, unless told to only look.
#
#   GH_REPO=Evariops/Evariops.Kubernetes tools/ci/durations.sh [--open-issue] [days] [seconds]     (defaults: 7, 300)
set -euo pipefail

open_issue=false
if [[ "${1:-}" == --open-issue ]]; then
  open_issue=true
  shift
fi
days=${1:-7}
budget=${2:-300}
: "${GH_REPO:?GH_REPO names the repository}"
title="The CI of a pull request takes more than its budget"

since=$(date --utc --date "$days days ago" +%Y-%m-%d)
# Runs that passed: one that failed may have stopped early.
seconds=$(gh api --paginate "repos/$GH_REPO/actions/workflows/ci.yml/runs?event=pull_request&status=success&created=%3E%3D$since&per_page=100" \
  --jq '.workflow_runs[] | (.updated_at | fromdate) - (.run_started_at | fromdate)' | sort -n)
if [[ -z "$seconds" ]]; then
  echo "No pull request's run passed in the last $days days."
  exit 0
fi

count=$(wc -l <<< "$seconds")
rank() { # percentile
  sed -n "$(( (count * $1 + 99) / 100 ))p" <<< "$seconds"
}
median=$(rank 50)
high=$(rank 90)
report="Over the last $days days, $count runs that passed: median $median s, 90th percentile $high s, longest $(tail -n 1 <<< "$seconds") s, for a budget of $budget s."
echo "$report"

if (( high > budget )) && $open_issue; then
  opened=$(TITLE=$title gh issue list --state open --limit 200 --json title --jq '[.[] | select(.title == env.TITLE)] | length')
  if [[ "$opened" == 0 ]]; then
    gh issue create --title "$title" --body "$report

Measured by \`tools/ci/durations.sh\`, from the push to the gate. The slowest job of a recent run says where to look."
  else
    echo "An issue is already open."
  fi
fi
