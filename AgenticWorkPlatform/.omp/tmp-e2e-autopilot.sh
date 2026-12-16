#!/usr/bin/env bash
# Full e2e: project + board items + orchestrated run, autopilot on, gates auto-approved.
set -u
API=http://localhost:5080/api/v1
HB=(-H "Content-Type: application/json" -H "X-Actor-Id: bob" -H "X-Tenant-Id: demo")
HA=(-H "Content-Type: application/json" -H "X-Actor-Id: alice" -H "X-Tenant-Id: demo")
echo "== autopilot state:"; curl -sS "${HB[@]}" $API/autopilot; echo
STAMP=$(date +%m%d-%H%M%S)
START_UTC=$(date -u +%FT%TZ)

PROJ=$(curl -sS "${HB[@]}" -X POST $API/projects -d "{
  \"tenantId\":\"demo\",
  \"name\":\"Autopilot E2E $STAMP\",
  \"description\":\"Disk-space tool: design and standards docs produced by an autopilot orchestration run.\",
  \"agents\":[{\"profileName\":\"architect\",\"version\":\"1.0.0\"},{\"profileName\":\"developer\",\"version\":\"1.0.0\"},{\"profileName\":\"standards-consultant\",\"version\":\"1.0.0\"}],
  \"plan\":{\"packages\":[
    {\"id\":\"pkg-hld\",\"objective\":\"High-level design for the disk-space tool: components, data flow, interfaces. Quote mandatory requirements from the playbook volumes verbatim.\",\"agentProfile\":\"architect\"},
    {\"id\":\"pkg-lld\",\"objective\":\"Low-level design for the disk-space tool: modules, types, error handling. Quote mandatory requirements from the playbook volumes verbatim.\",\"agentProfile\":\"developer\",\"dependsOn\":[\"pkg-hld\"]},
    {\"id\":\"pkg-standards-docs\",\"objective\":\"Standards-compliance document mapping every playbook volume requirement onto the design, with verbatim quotes and file paths.\",\"agentProfile\":\"standards-consultant\",\"dependsOn\":[\"pkg-lld\"]}
  ],\"maxParallelism\":1,\"requiredDeliverables\":[\"pkg-hld.json\",\"pkg-lld.json\",\"pkg-standards-docs.json\"]},
  \"acceptanceCriteria\":[\"pkg-hld, pkg-lld and pkg-standards-docs all cite the playbook volumes verbatim with file paths and section numbers.\",\"Run validates with three deliverables.\"]
}" | jq -r .id)
for TITLE in "Disk-space tool: high-level design" "Disk-space tool: low-level design"; do
  curl -sS "${HB[@]}" -X POST $API/work-items -d "{
    \"tenantId\":\"demo\",
    \"title\":\"$TITLE\",
    \"objective\":\"Board placeholder for the disk-space tool design track.\",
    \"expectedOutcome\":\"Design document attached to the project.\",
    \"projectId\":\"$PROJ\",
    \"acceptanceCriteria\":[\"Design document attached to the project.\"]
  }" | jq -r '"item=" + .id'
done

RUN=$(curl -sS "${HB[@]}" -X POST $API/work-items -d "{
  \"tenantId\":\"demo\",
  \"title\":\"Disk-space tool: documented design package\",
  \"objective\":\"Produce high-level design, low-level design, and a standards-compliance document for a Windows CLI tool that reports disk space used per folder and the biggest files. Every mandatory requirement must quote the engineering playbook volumes verbatim with file paths and section numbers.\",
  \"expectedOutcome\":\"Three deliverables (pkg-hld, pkg-lld, pkg-standards-docs) citing playbook volumes, run validated.\",
  \"projectId\":\"$PROJ\",
  \"acceptanceCriteria\":[\"Three deliverables cite the playbook volumes verbatim with file paths and section numbers.\"]
}" | jq -r .id)
echo "run=$RUN"

VER=$(curl -sS "${HB[@]}" $API/work-items/$RUN | jq -r .version)
curl -sS "${HB[@]}" -H "If-Match: $VER" -X POST $API/work-items/$RUN/submit | jq -r '"submitted state=" + (.state // "?")'

VER=$(curl -sS "${HB[@]}" $API/work-items/$RUN | jq -r .version)
curl -sS "${HA[@]}" -H "If-Match: $VER" -X POST $API/work-items/$RUN/orchestrate -d '{
  "packages":[
    {"id":"pkg-hld","objective":"High-level design for the disk-space tool: components, data flow, interfaces. Quote mandatory requirements from the playbook volumes verbatim.","agentProfile":"architect"},
    {"id":"pkg-lld","objective":"Low-level design for the disk-space tool: modules, types, error handling. Quote mandatory requirements from the playbook volumes verbatim.","agentProfile":"developer","dependsOn":["pkg-hld"]},
    {"id":"pkg-standards-docs","objective":"Standards-compliance document mapping every playbook volume requirement onto the design, with verbatim quotes and file paths.","agentProfile":"standards-consultant","dependsOn":["pkg-lld"]}
  ],
  "maxParallelism":1,
  "requiredDeliverables":["pkg-hld.json","pkg-lld.json","pkg-standards-docs.json"]
}' -o /dev/null -w "orchestrate posted code:%{http_code}\n"

for i in $(seq 1 100); do
  S=$(curl -sS "${HB[@]}" $API/work-items/$RUN | jq -r .state)
  G=$(curl -sS "${HB[@]}" $API/approvals/orchestration | jq -c "[.[] | select(.instanceId == \"$RUN\") | {t:.approval.targetResource, s:.approval.status, by:.approval.decision.approverId}]")
  echo "$i state=$S gates=$G"
  case "$S" in
    AwaitingAcceptance|Completed|Failed|Canceled) echo "== terminal: $S"; break;;
  esac
  sleep 10
done

echo "== summary:"
curl -sS "${HB[@]}" $API/work-items/$RUN/orchestration | jq -c '{outcome:.outcome, detail:.detail, deliverables:(.deliverables|length)}'
echo "== gate decisions:"
curl -sS "${HB[@]}" $API/approvals/orchestration | jq -c ".[] | select(.instanceId == \"$RUN\") | {t:.approval.targetResource, s:.approval.status, by:.approval.decision.approverId, c:.approval.decision.comment}"
echo "== deliverable citations:"
for p in pkg-hld pkg-lld pkg-standards-docs; do
  echo "-- $p:"
  curl -sS "${HB[@]}" $API/work-items/$RUN/orchestration/deliverables/$p.json | grep -o -i "[^\"]*Volume [0-9][^\"]*" | head -3
done
echo "== receipts (since $START_UTC):"
CUT=$(date -u -d "$START_UTC" +%FT%T 2>/dev/null || date -u +%FT%T)
curl -sS "${HB[@]}" $API/evidence | jq -r --arg c "$START_UTC" '.[] | select(.type == "ToolReceipt" and .capturedAt > $c) | .sourceRef' | sort | uniq -c | sort -rn | head -6
echo "== done run=$RUN project=$PROJ start=$START_UTC"
echo "$RUN" > .omp/e2e-run-id
echo "$PROJ" > .omp/e2e-proj-id
echo "$START_UTC" > .omp/e2e-start