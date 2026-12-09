# Security policy

Report suspected vulnerabilities privately to the repository maintainers. Do not include production tokens, customer data, or sensitive evidence in issue reports.

The control plane is fail-closed when no authenticated principal or capability grant is present. Development header authentication is disabled by default and must never be enabled in production. Provider credentials and SQL connection strings belong in a managed secret store, not source control, application settings, logs, or evidence uploads.

Production deployment must use Entra JWT validation, least-privilege app roles, TLS, a managed SQL database, a durable artifact store, and authenticated OTLP transport. Review `docs/runbooks/operations.md` before exposing ingress. The sample Bicep provisions only the container-app runtime and log workspace; identity, SQL, scheduler, and network controls remain deployment prerequisites.

Security checks currently include approval segregation and payload binding, capability scope checks including path traversal, tool-gateway side-effect concurrency, and artifact hash verification. These tests are regression controls, not a substitute for a deployment-specific threat model or penetration test.
