# ADR-0001: Solution baseline

Status: Accepted

- .NET 10, central package management, warnings as errors, locked restore (spec 3.2, 15.2).
- Domain projects reference only SharedKernel; no framework packages.
- Agent Framework / Durable Task packages are deferred to the Phase 0 compatibility spike (ADR-0002, pending); versions must be pinned then.
- Test packages (xunit, FluentAssertions 7.x) pinned centrally.
