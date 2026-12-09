# ADR-0004: Identity

Status: Accepted (production auth pending)

- Production: Microsoft Entra ID JWT bearer validation with RBAC roles from spec 11.3; managed identities for services.
- Development/tests: header-based actor resolution (`X-Actor-Id`) only when `Auth:DevHeaders=true`; it is false in `appsettings.json`, and it can only ever produce `Human` actors, so agents cannot authenticate as approvers.
- Segregation of duties is enforced in the domain (`WorkItem` guards, `ApprovalRequest.Resolve`), independent of the auth mechanism.
