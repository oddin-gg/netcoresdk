#!/usr/bin/env bash
# Proves the rules a release relies on and no build or test would miss: a known vulnerability of a package
# stops the build of a tag and only warns elsewhere, and both publish jobs run for a tag only, after the
# tag check and every other job.
set -euo pipefail

cd "$(dirname "$0")/.."

dotnet_command=${DOTNET:-dotnet}
failed=0

# rule <what must hold> <json> <jq filter>: a filter that is not true, or fails, breaks the rule
rule() {
  if ! jq -e "$3" <<< "$2" > /dev/null; then
    echo "FAIL: $1" >&2
    failed=1
  fi
}

list='def codes: ["NU1901", "NU1902", "NU1903", "NU1904"];
  def list($name): .Properties[$name] | ascii_upcase | split(";") | map(gsub("\\s"; ""));'

for ref_type in tag branch; do
  # -p wins over the environment variable of the same name, which CI sets.
  properties=$("$dotnet_command" msbuild src/Oddin.OddsFeedSdk/Oddin.OddsFeedSdk.csproj \
    "-p:GITHUB_REF_TYPE=$ref_type" -getProperty:WarningsNotAsErrors,TreatWarningsAsErrors,NoWarn \
    -getProperty:NuGetAudit,NuGetAuditMode,NuGetAuditLevel) || { echo "$properties" >&2; exit 1; }
  if [[ $ref_type == tag ]]; then
    rule "$ref_type: NU1901 to NU1904 are errors" "$properties" "$list codes - list(\"WarningsNotAsErrors\") == codes"
  else
    rule "$ref_type: NU1901 to NU1904 are only warnings" "$properties" "$list codes - list(\"WarningsNotAsErrors\") == []"
  fi
  rule "$ref_type: NoWarn hides none of NU1901 to NU1904" "$properties" "$list codes - list(\"NoWarn\") == codes"
  rule "$ref_type: TreatWarningsAsErrors is true" "$properties" '.Properties.TreatWarningsAsErrors | ascii_downcase == "true"'
  rule "$ref_type: NuGetAudit is on, for every package and severity" "$properties" \
    '.Properties | map_values(ascii_downcase) | .NuGetAudit == "true" and .NuGetAuditMode == "all" and (.NuGetAuditLevel | IN("", "low"))'
done

workflow=$(yq -o=json . .github/workflows/ci.yml)

# The jobs of today by name, so that a deleted one is missed; the others, so that a new one is not forgotten.
for job in publish_nuget publish_nuget_org; do
  rule "$job needs check_tag and every job that does not publish" "$workflow" \
    "[\"check_tag\", \"build_and_test_library\", \"scenario_tests\", \"timing_tests\"]
      + (.jobs | keys - [\"publish_nuget\", \"publish_nuget_org\"]) - .jobs.$job.needs == []"
done
for job in check_tag publish_nuget publish_nuget_org; do
  rule "$job runs for a tag v* only" "$workflow" ".jobs.$job.if == \"startsWith(github.ref, 'refs/tags/v')\""
done
# Compared whole: a condition on the step would switch the check off.
rule "check_tag checks the tag for the line 2" "$workflow" \
  '.jobs.check_tag.steps | any(del(.name) == {run: "scripts/release-tag-check.sh 2 \"$GITHUB_REF_NAME\" \"$GITHUB_SHA\""})'
rule "no job or step has continue-on-error, a failed one would not stop the publish jobs" "$workflow" \
  '[.. | objects | has("continue-on-error")] | any | not'

[[ $failed == 0 ]] || exit 1
echo "ok: a vulnerable package stops a tag build only, and nothing is published before the tag check and every other job"
