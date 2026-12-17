# Compatibility

This file lists **only configurations proven by test runs** (ARCHITECTURE.md §16). A configuration is added here, with
the exact server image or runtime version and the test-run reference, only after its test suite passes. Anything not
listed is unverified, not unsupported.

## Package targets

The package builds for `netstandard2.0`, `net462` and `net8.0`. Building is not the same as verified runtime support.

## Verified runtimes

Final release candidate, 2026-12-17 (`artifacts/packages-rc-final`, including the H7 `Update` default-tags fix; logs
in `artifacts/rc-verification/` and `artifacts/rc-verification/final/`), against Redis 8.12.2:

| Host runtime | Library asset | Result |
|---|---|---|
| .NET 10 | `net8.0` | 329 tests: 328 passed, X-20 skipped in the suite and passed separately |
| .NET 8 | `net8.0` | First run 1 failed (the group-expiry test below); rerun 328 passed; X-20 passed separately |
| .NET Framework 4.8.1 | `net462` | 323 tests: 322 passed, X-20 skipped in the suite and passed separately |
| .NET 10 | `netstandard2.0` (the packaged DLL) | 1 failed (the group-expiry test below), 327 passed; X-20 passed separately |
| .NET 8 | `netstandard2.0` (the packaged DLL) | 328 passed; X-20 passed separately |
| .NET Framework 4.8.1 | `netstandard2.0` | **Not verified for this release candidate.** The test host did not start (see below); 0 tests ran |

- The intermittent failure was `FixedGroupExpiry_FencesEarlierUngroupedMiss`. Its helper found the entry's Redis key
  by scanning the whole keyspace, which took longer than the entry's 1-second group lifetime on the shared server
  (about 207 000 keys). The helper now builds the key with the library's encoder and the test first asserts that the
  key exists; the library was not changed. Afterwards it passed 50 of 50 runs (10 each on .NET 10, .NET 8 and .NET
  Framework 4.8.1 with the normal assets, and on .NET 10 and .NET 8 with the `netstandard2.0` asset).
- **.NET Framework 4.8.1 with the `netstandard2.0` asset:** the test project's build for this combination generates
  a binding redirect to `netstandard` 2.1.0.0, which .NET Framework does not have, and the test program stops before
  any test runs. With that redirect removed it stops on a `System.Memory` 4.0.1.2 version mismatch. This is a problem
  of the test harness's assembly binding, not of the package: a .NET Framework application always receives the
  package's `net462` asset. The `net462` asset passed the full suite above and the package tests (clean console, Generic
  Host, SDK-style 4.7.2 and `packages.config` consumers; [Package installation](#package-installation)). The same
  combination passed earlier, on the code before the H7 fix (2026-12-17 write-notification round: 320 tests, 0
  failed).
- The packaged `net8.0` and `net462` DLLs are byte-identical to a fresh Release build of the final source. The packaged
  `netstandard2.0` DLL has the same disassembly as a fresh build; only the order of compiler-generated polyfill types
  differs between builds. Five feature samples (04, 05, 09, 11, 13) passed against the package through a
  `PackageReference`.

Release-audit build, 2026-12-17 (logs in `tests/results/2026-12-17-release-audit/`), against Redis 8.12.2, Debug and
Release builds:

| Host runtime | Library asset | Result |
|---|---|---|
| .NET 10 | `net8.0` | 314 passed and 1 failed in the first run, 315 passed in the rerun; X-20 skipped in the suite and passed separately |
| .NET 8 | `net8.0` | 315 passed, X-20 skipped in the suite and passed separately |
| .NET Framework 4.8.1 | `net462` | 309 passed, X-20 skipped in the suite and passed separately |
| .NET 10, .NET 8, .NET Framework 4.8.1 | `netstandard2.0` (byte-identical to the packaged DLL) | 315, 315 and 309 passed, X-20 skipped |

The one failure was F-01 (fault injection: recovery after latency is removed), which waited more than 10 s for
recovery during the parallel suite. It passed in the 5 runs on its own, in the .NET 10 rerun and on every other
host; it is recorded as intermittent under load.

Earlier result, final campaign code, 2026-12-15 (logs in `tests/results/2026-12-15-final-campaign/`, files 80 to 82): the full suite (unit,
integration, initial load, events, scope isolation, semantic, fault injection, timeout bound, failure classification,
multi-process, eviction checker, Cluster, Sentinel, ACL) against Redis 8.12.2. 255 tests on .NET 10 and .NET 8, 249 on
.NET Framework 4.8.1 (the multi-process tests start .NET 10 workers and run from the .NET 10 and .NET 8 suites); 0
failures. X-20 (wrong password) needs a server that rejects unauthenticated connections; it ran separately against one
(files 81) and passed.

| Runtime | Package asset used | Result |
|---|---|---|
| .NET 10.0.12 (Windows x64) | `net8.0` | 254 passed, X-20 skipped in the suite and passed separately |
| .NET 8.0 (Windows x64) | `net8.0` | 254 passed, X-20 skipped in the suite and passed separately |
| .NET Framework 4.8.1 (Windows x64, CLR 4.8.10011) | `net462` | 248 passed, X-20 skipped in the suite and passed separately |

Built but **not run** (runtime not installed): .NET Core 3.1 and .NET 5 consumers of the `netstandard2.0` asset
(X-06, see Known limitations).

Not yet verified by the full suite: .NET Framework 4.6.2, 4.7.2 and 4.8; .NET Core 3.1; .NET 5, 6, 7 and 9. The
`netstandard2.0` asset ran the full suite on .NET 10, .NET 8 and .NET Framework 4.8.1 hosts (table above), but not on
a .NET Core 3.1 or .NET 5–7 runtime.

## Package installation

Package tests, 2026-12-17, on the release-audit package
(`tests/results/2026-12-17-release-audit/package-tests/`; earlier rounds are in `tests/results/2026-12-16-release/`):
`Ishanova.Redis.RedisCache` 1.0.0 installed from a local feed into clean projects that reference nothing else of this
repository, against Redis 8.12.2. The ASP.NET Core 8 app runs with the Microsoft.Extensions 10.0.16 packages app-locally.

The whole suite also ran against the `netstandard2.0` asset itself (byte-identical to the packaged DLL), with
`-p:LibraryTargetFramework=netstandard2.0`; results are in the table above.

Repeated on 2026-12-17 for the write-notification package (`artifacts/packages-write-notifications`, logs in
`tests/results/2026-12-17-write-notifications/package-tests/`): every row below passed again, with the same output.

| Test | Consumer | Package asset | Result |
|---|---|---|---|
| P-01, P-04 | `dotnet pack` with package validation; contents | all | 0 warnings; only `lib/{netstandard2.0,net462,net8.0}` (DLL + XML), README, nuspec |
| P-02, P-03 | Console sample, exact and semantic caching | `net8.0` on .NET 10 and .NET 8; `net462` on .NET Framework 4.8.1; `netstandard2.0` on a `net6.0` app run on .NET 10 | passed, identical output on all four |
| P-05 | Generic Host app (`Host.CreateApplicationBuilder`) | `net8.0` on .NET 10; `net462` on .NET Framework 4.8.1 | passed: hosted service starts and stops with the host (stop in under 10 ms) |
| P-02 | ASP.NET Core Web API sample (.NET 8) | `net8.0` | passed: warm-up, hits, tenant isolation, update propagated to tenants, health |
| X-07 | Classic .NET Framework 4.7.2 project with `packages.config` (35 packages) | `net462` | passed with `AutoGenerateBindingRedirects`, C# 9 and the `System.ValueTuple` redirect (see Known limitations) |
| X-07b | SDK-style .NET Framework 4.7.2 project with `PackageReference`, exact and semantic caching | `net462` | passed, no workaround needed |

The first `netstandard2.0` run found a packaging defect (fixed, CHANGELOG): a `net6.0` app failed to start with
`FileNotFoundException` for `Microsoft.Bcl.AsyncInterfaces`.

## Cross-process and cross-runtime

Verified in the final campaign on 2026-12-15 (logs in `tests/results/2026-12-15-final-campaign/`), with separate
worker processes against Redis 8.12.2:

| Test | What it shows | Result |
|---|---|---|
| M-01 | 4 processes × 25 concurrent callers on one missing key: the data source is called once | passed |
| M-02 | Linearizability checker: 4–8 processes reading, writing, removing and invalidating; no read returns a value older than a completed write or invalidation | passed after the fix of the late-joiner defect (CHANGELOG) |
| M-03 | 3 reclaim workers over 3 000 invalidated entries, one killed mid-run: the survivors reclaim every entry | passed |
| N-20 | Initial load (20 000 records) started in 4 processes at once: one completes, three report `Skipped`, the source is read once | passed |
| X-04 | Entries written on .NET Framework 4.8.1 read on .NET 10 and the reverse, including invalidation | passed (both directions) |

## Verified servers

| Server | Topology | Suites passed |
|---|---|---|
| Redis Open Source 8.12.2 (packages.redis.io, Ubuntu 26.04, WSL2) | standalone | all integration, scope, fault-injection, ACL (Z-11) |
| Redis 8.12.2 with the bundled query engine | standalone | semantic (S-01 to S-09, S-20 to S-26, S-30 to S-37), including every Shared/Isolated × semantic ON/OFF combination |
| Redis 8.12.2 without the query engine (second server) | standalone | I-22: exact-only semantic caching (`AllowSemanticSearch = false`) works; with similarity permitted, health reports `ServerUnsupported` |
| Redis 8.12.2 | Cluster, 3 primaries + 3 replicas | I-20, Z-09 |
| Redis 8.12.2 | Sentinel, 1 primary + 1 replica + 3 sentinels | I-21 (forced failover) |

Not yet verified: Redis 7.2, Valkey 7.2 and 8, Redis Stack 7.2, semantic caching on Cluster.

Target matrix awaiting verification: Redis 7.2 and 8, Valkey 7.2 and 8, each standalone, Sentinel and Cluster;
Redis Stack 7.2 and Redis 8 for semantic caching.

## StackExchange.Redis versions

The package depends on StackExchange.Redis 2.13.23 or later, with no upper bound.

| Version | Protocol | Result (full suite, .NET 10, .NET 8, .NET Framework 4.8.1, Redis 8.12.2) |
|---|---|---|
| 2.13.23 | RESP2 (2.x default) | all passed |
| 2.13.23 | RESP3 (`protocol=resp3`) | all passed (.NET 10 run) |
| 3.5.0 (X-05) | RESP3 (3.x default) | 2026-12-15 campaign, before the release-audit and write-notification changes. 254 passed on each of .NET 10 and .NET 8, 248 on .NET Framework 4.8.1. X-20 skipped on each host, 0 failures (`tests/results/2026-12-15-final-campaign/82-*.log`). This evidence covers that revision only. |

Upgrading to 3.x: StackExchange.Redis 3.5.0 depends on System.Text.Json 10.0.13, which has two known high-severity
vulnerabilities (GHSA-jhxf-6qff-p2jg, GHSA-mr7c-36pq-2g89; fixed in 10.0.16). An application that upgrades must also
reference System.Text.Json 10.0.16 or later. This is a property of StackExchange.Redis 3.5.0, not of this package.

## Known limitations

- Apps on .NET Core 3.1 or .NET 5 see build warnings from Microsoft.Extensions and System.* packages about unsupported
  target frameworks. **Confirmed by X-06 (2026-12-15):** a consumer project targeting `netcoreapp3.1` and `net5.0`
  builds successfully with 20 such warnings per target (one per dependency package, for example
  `Microsoft.Extensions.Options 8.0.2 doesn't support net5.0`) and no other warnings. They can be suppressed with
  `SuppressTfmSupportBuildWarnings`. Running on those runtimes has not been verified (runtimes not installed).
- .NET Framework projects using `packages.config` need assembly binding redirects. **Verified by X-07 (2026-12-16):**
  `AutoGenerateBindingRedirects` is required, plus one manual `System.ValueTuple` redirect to 4.0.0.0 in `App.config`
  (the generated one points to 4.0.5.0, which .NET Framework 4.7+ does not have). See KNOWN-LIMITATIONS.md, L-4.
  SDK-style projects with `PackageReference` need neither (verified on `net472` and `net481`).
- **C# 9 is the minimum consumer language version** (init-only setters on the option types). Classic .NET Framework
  projects default to C# 7.3 and must set `<LangVersion>9.0</LangVersion>` or later.
- Semantic caching on Redis Cluster is not claimed until it is verified.
- Everything else that is known not to work, or not verified yet: [KNOWN-LIMITATIONS.md](KNOWN-LIMITATIONS.md).
