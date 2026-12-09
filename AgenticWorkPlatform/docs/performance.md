# Performance harness

The lightweight harness measures the in-memory work-item create path without a remote database or test-runner timing overhead:

```powershell
dotnet run -c Release --project tests/PerformanceTests -- 10000
```

It defaults to 10,000 records and accepts a positive record count, capped at 1,000,000. It reports elapsed time and operations per second; it intentionally has no machine-dependent pass/fail threshold. A local validation run created 10,000 records in about 255 ms (roughly 39k ops/s), which is an indicative baseline only. SQL, connector, and scheduler load/latency tests require configured service instances and are not represented by this harness.
