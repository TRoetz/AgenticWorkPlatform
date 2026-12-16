#!/usr/bin/env bash
# Gate e2e: autopilot OFF -> run suspends on a pending approval gate -> toggle autopilot ON -> sweep resolves -> run completes.
set -u
API=http://localhost:5080/api/v1
HB=(-H "Content-Type: application/json" -H "X-Actor-Id: bob" -H "X-Tenant-Id: demo")
HA=(-H "Content-Type: application/json" -H "X-Actor-Id: alice" -H "X-Tenant-Id: demo")
echo "== autopilot off:"
curl -sS "${HB[@]}" -X PUT $API/autopilot -d '{"enabled":false}' | jq -c .; echo

STAMP=$(date +%m%d-%H%M%S)
PROJ=$(curl -sS "${HB[@]}" -X POST $API/projects -d "{
  \"tenantId\":\"demo\",
  \"name\":\"Gate E2E $STAMP\",
  \"description\":\"Single gated package proving pending approval and autopilot sweep.\",
  \"agents\":[{\"profileName\":\"developer\",\"version\":\"1.0.0\"}],
  \"plan\":{\"packages\":[
    {\"id\":\"pkg-doc\",\"objective\":\"One-paragraph scope note for a Windows CLI tool that reports disk space per folder.\",\"agentProfile\":\"developer\"}
  ],\"maxParallelism\":1,\"requiredDeliverables\":[\"pkg-doc.json\"]},
  \"acceptanceCriteria\":[\"pkg-doc deliverable exists.\"]
}" | jq -r .id)
echo "project=$PROJ"

RUN=$(curl -sS "${HB[@]}" -X POST $API/work-items -d "{
  \"tenantId\":\"demo\",
  \"title\":\"Disk-space tool: gated scope note\",
  \"objective\":\"Produce a one-paragraph scope note for a Windows CLI tool that reports disk space per folder.\",
  \"expectedOutcome\":\"pkg-doc deliverable produced after approval.\",
  \"projectId\":\"$PROJ\",
  \"acceptanceCriteria\":[\"pkg-doc deliverable exists.\"]
}" | jq -r .id)
echo "run=$RUN"

VER=$(curl -sS "${HB[@]}" $API/work-items/$RUN | jq -r .version)
curl -sS "${HB[@]}" -H "If-Match: $VER" -X POST $API/work-items/$RUN/submit | jq -r '"submitted state=" + (.state // "?")'

VER=$(curl -sS "${HB[@]}" $API/work-items/$RUN | jq -r .version)
curl -sS "${HA[@]}" -H "If-Match: $VER" -X POST $API/work-items/$RUN/orchestrate -d '{
  "packages":[
    {"id":"pkg-doc","objective":"One-paragraph scope note (max 120 words) for a Windows CLI tool that reports disk space per folder.","agentProfile":"developer","requiresApproval":true}
  ],
  "maxParallelism":1,
  "requiredDeliverables":["pkg-doc.json"]
}' -o /dev/null -w "orchestrate posted code:%{http_code}\n"

# Phase 1: wait for the gate to suspend the run; show it pending.
for i in $(seq 1 60); do
  S=$(curl -sS "${HB[@]}" $API/work-items/$RUN | jq -r .state)
  G=$(curl -sS "${HB[@]}" $API/approvals/orchestration | jq -c "[.[] | select(.instanceId == \"$RUN\") | {t:.approval.targetResource, s:.approval.status}]")
  echo "$i state=$S gates=$G"
  case "$S" in
    Suspended|AwaitingActionApproval) echo "== suspended on gate; pending above"; break;;
    AwaitingAcceptance|Completed|Failed|Canceled) echo "== terminal early: $S"; break;;
  esac
  sleep 5
done

# Phase 2: toggle autopilot on; the sweep should resolve the pending gate.
echo "== autopilot on:"
curl -sS "${HB[@]}" -X PUT $API/autopilot -d '{"enabled":true}' | jq -c .; echo

for i in $(seq 1 90); do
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
echo "== gate decision:"
curl -sS "${HB[@]}" $API/approvals/orchestration | jq -c ".[] | select(.instanceId == \"$RUN\") | {t:.approval.targetResource, s:.approval.status, by:.approval.decision.approverId, c:.approval.decision.comment}"
echo "== done run=$RUN project=$PROJ"
echo "$RUN" > .omp/gate-run-id
echo "$PROJ" > .omp/gate-proj-id
