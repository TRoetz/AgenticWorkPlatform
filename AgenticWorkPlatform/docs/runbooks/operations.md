# Operations runbook

## Deployment prerequisites

- .NET 10 container image published to a registry accessible by Azure Container Apps.
- Existing Azure SQL database and least-privilege connection string.
- Entra tenant/app registration configured with the API audience and app roles used by the control plane: `WorkRequester`, `ActionApprover`, `DeliverableAcceptor`, `Auditor`, `ProjectManager`, `AgentOperator`, and `AgentCatalogManager`.
- OTLP collector endpoint reachable from the Container Apps environment. Use authenticated TLS transport in production.
- Durable Task Scheduler task hub and connection string for the orchestration worker. The client adapter is optional until the worker is deployed.

Deploy `infra/main.bicep` with secure parameters for the SQL connection and collector endpoint. The template intentionally does not create identity, SQL, or Durable Task Scheduler resources; provision and review those through the organization’s landing-zone modules.

## Health and startup checks

1. Check Container App revision state and ingress health.
2. Verify `GET /openapi/v1.json` is available only through the intended network/auth boundary.
3. Use the portal at `/` and verify authenticated work-item reads.
4. Confirm traces, metrics, and logs arrive at the configured OTLP collector.
5. Confirm the application uses `Auth:DevHeaders=false` and Entra validation has the expected authority/audience.

## Seeded admin credential

- On first start with no identity store (`identity.json`) and no `AWP_ADMIN_PASSWORD` environment variable, the platform seeds an `admin` account with a generated password and logs it once at startup.
- Rotate the seeded admin password immediately after first login, or set `AWP_ADMIN_PASSWORD` before first start so the seeded credential is operator-chosen and never logged.

## Incident response

### Work-item transition conflict

- Fetch the work item again and compare `ETag` with the submitted `If-Match`.
- Do not retry a write with stale state; reconcile against the audit timeline first.

### External write has uncertain outcome

- Stop automatic retries for the idempotency key.
- Inspect the external system and the side-effect ledger.
- Record reconciliation evidence before retrying or marking the action complete.

### Approval appears stuck

- Check status, expiry, eligible approver, and row version via the approval inbox.
- Do not edit the approved payload. Create a new request if its action or arguments changed.

### Credentials or access token suspected compromised

- Disable the affected Entra app credential/token at its issuer.
- Rotate provider tokens in the secret store.
- Review audit exports and external provider activity for the incident window.
- Keep secrets out of logs and exported evidence.

## Recovery and limitations

- Local/default storage is in-memory and is not suitable for production. Configure SQL Server and a managed Durable Task Scheduler worker before enabling production traffic.
- `Persistence:EnsureCreated` is intended for local/dev setup. Production schema changes must use reviewed EF migrations.
- Evidence uploaded through the starter API is held in memory; configure a durable artifact store before relying on evidence across restarts.
- After restoring SQL, scheduler, and artifact services, verify idempotency records, outbox delivery, approval history, and evidence hashes before reopening writes.
