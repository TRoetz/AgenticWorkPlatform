# ADR-0003: Persistence, hosting and API conventions

Status: Accepted (partially implemented)

- Control-plane persistence is behind `IWorkItemRepository`. The in-memory implementation is for tests and local runs; the Azure SQL/EF Core implementation must commit the item, audit entry and outbox event in one transaction and use `RowVersion` as the concurrency token.
- API: ASP.NET Core minimal APIs with generated OpenAPI (`/openapi/v1.json`), RFC 7807 Problem Details, `Idempotency-Key` on create, `ETag`/`If-Match` on state-changing calls (428 when missing, 412 on stale).
- Hosting: Azure Container Apps for API and worker (see section 3.3 of the specification).
