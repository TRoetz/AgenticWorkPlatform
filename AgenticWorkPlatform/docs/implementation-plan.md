# Implementation plan and traceability

Status legend: **Done** = implemented and locally verified; **Partial** = a usable adapter/endpoint exists but the full production integration or persistence is not complete; **Todo** = not implemented.

| Phase | Feature | Status | Implementation / limitation |
|---|---|---|---|
| 0 | Build scaffold, central packages, locked restore | Done | Solution root; lock files maintained by `dotnet restore` |
| 0 | MAF runtime adapter | Done | `src/AgentRuntime/AgentPlatform.AgentRuntime.Maf` |
| 0 | Durable Task Scheduler client adapter | Partial | `IDurableTaskSchedulerAdapter` schedules instances and raises events; requires a deployed task hub and a registered worker/orchestrator |
| 0 | MCP tool adapter | Partial | Official MCP SDK client, stdio transport, and `IToolAdapter`; external server configuration and live-server tests remain deployment-specific |
| 0 | OpenTelemetry exporters | Done (code) | API exports traces, metrics, and logs to optional OTLP and Azure Monitor exporters; a live collector/exporter is not part of local tests |
| 1 | Work-item domain and state machine | Done | Domain project plus unit tests |
| 1 | Control-plane API and optimistic concurrency | Done | Create/list/get/submit/cancel/accept endpoints; idempotency key and ETag/If-Match |
| 1 | Entra JWT authentication and roles | Partial | Configurable JWT issuer/audience validation and app-role checks; production tokens require the `platform_tenant` or `platform_tenant_id` claim |
| 1 | SQL/EF persistence | Partial | SQLite/SQL Server repository and configurable API DI; SQLite integration-tested; deployment migrations are not authored |
| 1 | Portal | Partial | Static portal for work items, approval inbox, catalog, and evidence; interactive Entra sign-in is not bundled (paste a bearer token) |
| 2 | MCP registry and governed tool gateway | Done (local) | Tool review, policy decision, approval, side-effect ledger and evidence receipts |
| 2 | GitHub, Azure DevOps, Microsoft Graph read adapters | Partial | Fixed-base-address read clients and `ExternalReadToolAdapter`; write operations are intentionally not implemented |
| 2 | Approval inbox | Partial | Create/list/resolve API and portal; in-memory store only, does not survive restart |
| 3 | Agent catalog lifecycle | Partial | Draft → Testing → Approved/Deprecated/Retired API and portal; in-memory and not connected to deployment/runtime selection |
| 3 | Project dashboard | Partial | Tenant-scoped work-item status aggregation API; portal visualization remains basic |
| 4 | Human acceptance | Partial | Accept endpoint with ETag, role and domain segregation-of-duties checks; portal button included |
| 4 | Evidence explorer and audit export | Partial | Hash-verified local evidence upload/download and tenant-scoped CSV timeline export; API storage is in-memory |
| 5 | Evaluation/red-team | Partial | Automated regression tests cover approval binding, privilege scope traversal, duplicate writes and external path injection; no model-based evaluation corpus or chaos environment |
| 5 | Performance tests | Partial | Executable in-memory work-item throughput harness at `tests/PerformanceTests`; no SQL/remote-system load results |
| 5 | Infrastructure-as-code and operations | Partial | Container Apps Bicep, Dockerfile, CI validation, SECURITY and runbook; SQL, identity, network, scheduler, and artifact-store resources are pre-provisioned |
| 6 | Expansion | Partial | Extensible MCP and provider adapter seams are in place; broader expansion still needs a target workflow and tenant-specific acceptance criteria |

Run `dotnet restore AgenticWorkPlatform.slnx`, `dotnet build AgenticWorkPlatform.slnx`, and `dotnet test AgenticWorkPlatform.slnx`. Run the optional throughput harness with `dotnet run -c Release --project tests/PerformanceTests -- 10000`.

The local API defaults to in-memory work items, approvals, and artifacts. Do not treat the starter deployment as production-ready until durable storage, schema migrations, tenant/role provisioning, scheduler workers, external connector credentials, and network protections have been configured and exercised.
