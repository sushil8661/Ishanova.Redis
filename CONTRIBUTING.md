# Contributing

Thank you for helping improve Ishanova.Redis.RedisCache. This guide explains how to build and test the library, the
standards a change must meet, and how a release is made.

Before changing behaviour, read [ARCHITECTURE.md](ARCHITECTURE.md). It states the invariants (consistency guarantees,
scope isolation, failure contract) that every change must keep. To report a security problem, do not open a public
issue; follow [SECURITY.md](SECURITY.md).

## Reporting issues and proposing changes

- **Bugs:** include the library version, the .NET runtime, the Redis or Valkey version and topology, the
  StackExchange.Redis version, a minimal reproduction, and the actual and expected results. Logs are welcome; the
  library never logs keys, tenants or payloads unless `IncludeCommandDetailsInExceptions` is on, so check before you
  paste.
- **Features:** open an issue first. Describe the problem, not only the solution. New behaviour must fit the design
  principles in ARCHITECTURE.md §1.4 and §2.2. For example, no feature may make a routine request-path operation O(N),
  and none may cross a cache scope.
- **Pull requests:** keep them focused. Include tests that fail without the change. Update the documentation and
  `CHANGELOG.md`, and say in the description which tests you ran and against which servers.

## Building

Requirements: the .NET SDK pinned in `global.json` (10.0.401, roll-forward to later feature bands). The repository
builds the .NET Framework targets through `Microsoft.NETFramework.ReferenceAssemblies`, so no targeting pack is needed.
Running the `net481` tests requires Windows.

```shell
dotnet build Ishanova.Redis.sln -c Release
```

The build must finish with **zero warnings**: warnings are errors (`TreatWarningsAsErrors`), with the
`latest-recommended` analyzer set and code style enforced in the build.

## Running the tests

All tests are in `tests/Ishanova.Redis.RedisCache.Tests` (xUnit v3), targeting `net10.0`, `net8.0` and `net481`.

```shell
dotnet build tests/Ishanova.Redis.RedisCache.Tests -c Debug
# Run the test executable for one framework directly (xUnit v3 test projects are executables):
tests/Ishanova.Redis.RedisCache.Tests/bin/Debug/net10.0/Ishanova.Redis.RedisCache.Tests.exe
# Only some tests, for example the circuit breaker unit tests:
tests/Ishanova.Redis.RedisCache.Tests/bin/Debug/net10.0/Ishanova.Redis.RedisCache.Tests.exe -method "*U08*"
```

**Unit tests** need nothing. **Every other test needs real servers.** There are no mocks of Redis behaviour. Tests find
servers through environment variables or through `tests/infrastructure/test-endpoints.json`. That file is git-ignored,
so create it locally:

```json
{
  "ISHANOVA_TEST_REDIS": "127.0.0.1:6379,abortConnect=false",
  "ISHANOVA_TEST_REDIS_SECOND": "127.0.0.1:6390,abortConnect=false",
  "ISHANOVA_TEST_REDIS_SEARCH": "127.0.0.1:6379,abortConnect=false",
  "ISHANOVA_TEST_REDIS_CLUSTER": "127.0.0.1:7000,127.0.0.1:7001,127.0.0.1:7002,abortConnect=false",
  "ISHANOVA_TEST_REDIS_SENTINEL": "127.0.0.1:26400,127.0.0.1:26401,127.0.0.1:26402,serviceName=ishanova,abortConnect=false",
  "ISHANOVA_TEST_TOXIPROXY": "http://127.0.0.1:8474"
}
```

A test whose server is not configured is **skipped** with the reason `Pending infrastructure: <category> (<variable>)`.
A skipped test is never a passed test. Never weaken, stub or unconditionally skip a test to make a run green.

### Test servers

`tests/infrastructure/wsl/` contains the scripts used for the verification campaign on Windows with WSL2 (Ubuntu):

| Script | What it does |
|---|---|
| `00-verify-environment.sh` | Records the environment (OS, CPU, memory, network) |
| `01-install-redis.sh` | Installs Redis 8 from the official Redis APT repository |
| `02-configure-topologies.sh` | Starts the standalone servers, a Sentinel group, a 6-node Cluster and Toxiproxy on the ports above |
| `10-command-audit.sh` | Z-10: audits every command the suite sends (no `FLUSHALL`, `FLUSHDB` or `KEYS`; no key outside the cache prefix) |
| `lib-processes.sh` | Shared by the scripts above: stops only processes they started, identified by PID file, executable and working directory; never other Redis processes on the machine |
| `test-lib-processes.sh` | Self-test of `lib-processes.sh` against a simulated `/proc` |

The scripts write a PID file for every server they start. A server started before this rule (without a PID file) is
not stopped by them; stop it yourself.

Run scripts that contain Redis ACL rules or other shell metacharacters as files (`wsl -- bash script.sh`). Do not
pass those characters as command-line arguments through `wsl`: a shell inside WSL interprets `>`, `&` and `~`.

### Other StackExchange.Redis versions

The test project can run against another StackExchange.Redis version without editing files:

```shell
dotnet build tests/Ishanova.Redis.RedisCache.Tests -p:StackExchangeRedisTestVersion=3.5.0 -p:SystemTextJsonTestVersion=10.0.16
```

### Benchmarks

```shell
dotnet run -c Release --project benchmarks/Ishanova.Redis.RedisCache.Benchmarks       # micro-benchmarks, no Redis
bash benchmarks/run-load-matrix.sh <redis-connection> <output-dir>   # end-to-end matrix; FLUSHES the server: use a dedicated one
```

Commit raw outputs under `benchmarks/results/<date>-<environment>/` together with the environment description. Only
measured numbers go into `docs/BENCHMARKS.md`; never estimated or extrapolated ones.

## Coding standards

Readability, maintainability, correctness and performance carry equal weight. Reviews enforce the following:

### Style and design

- Natural, professional C# following the standard .NET naming and layout conventions (`.editorconfig`).
- Meaningful, descriptive names for types, members, variables and interfaces. No unexplained abbreviations.
- Pragmatic SOLID, DRY and KISS. Interfaces only where they serve dependency inversion, testability, architectural
  boundaries or extensibility. No patterns for their own sake.
- Focused, reasonably sized methods. Early returns over deep nesting. No convoluted LINQ, and no allocating LINQ on hot
  paths.
- Comments explain **why**, never restate **what**. Every non-obvious concurrency or consistency decision cites the
  guarantee it protects, for example `// G-E4: ...` (ARCHITECTURE.md §11).
- XML documentation on every public type and member: behaviour, thread safety, exceptions, cancellation and
  consistency semantics.
- No duplicate code, dead code, magic numbers (use the named defaults in `RedisCacheDefaults`), placeholder
  implementations, `NotImplementedException`, or `TODO`/`FIXME`/`HACK` in `src`.
- Modern C# only where it improves readability, reliability or performance: records for options and results,
  `ValueTask` on hot paths, `Span`/`IBufferWriter` for envelope I/O. Performance-driven complexity carries a comment
  explaining the reason.
- `internal sealed` by default. Only the documented API surface is public.
- Lua scripts are as readable as the C#: a header comment, named locals, one responsibility each.
- No sync-over-async (`.Result`, `.Wait()`, `GetAwaiter().GetResult()`) anywhere in `src`.

### Multi-targeting rules

- One source tree compiles for `netstandard2.0`, `net462` and `net8.0`. `#if` is allowed **only** in
  `src/Ishanova.Redis.RedisCache/Internal/Compatibility/` and in project files.
- Do not use language features that need runtime support missing on .NET Framework (default interface members,
  static abstract members). `init`, records, nullable annotations and `required` are available through PolySharp.
- The storage format (envelope, scripts, compression) must stay identical across targets, so that .NET Framework and
  .NET applications can share a cache scope.

### Build settings (`Directory.Build.props`)

C# `LangVersion` 14.0, `Nullable` enabled, `ImplicitUsings` disabled (each project has an explicit
`GlobalUsings.cs`), `TreatWarningsAsErrors`, `AnalysisLevel=latest-recommended`, `EnforceCodeStyleInBuild`,
`Deterministic`, `CheckEolTargetFramework=false` (supporting end-of-life runtimes is a product requirement), central
package management with `NuGetAudit` in `all` mode, and `IsPackable=false` except for the library.

### Public API

The public surface is tracked in `src/Ishanova.Redis.RedisCache/PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt`
(`PublicAPI/net462/` for the .NET Framework asset). The public API analyzer fails the build when they disagree with the
code. Any change to these files is a public API change and must be called out in the pull request. Prefer additive
changes: new members with defaults rather than changed signatures.

### Dependencies

| Kind | Packages |
|---|---|
| Runtime, all targets | StackExchange.Redis; Microsoft.Extensions.DependencyInjection(.Abstractions); Microsoft.Extensions.Options(.ConfigurationExtensions); Microsoft.Extensions.Logging.Abstractions; Microsoft.Extensions.Hosting.Abstractions; Microsoft.Extensions.Caching.Memory; Microsoft.Extensions.AI.Abstractions; Microsoft.Extensions.Diagnostics.HealthChecks |
| Runtime, `netstandard2.0` and `net462` only | System.Text.Json; Microsoft.Bcl.TimeProvider; System.Diagnostics.DiagnosticSource (inbox on `net8.0`) |
| Development only (`PrivateAssets=all`) | Microsoft.CodeAnalysis.PublicApiAnalyzers; PolySharp; Microsoft.NETFramework.ReferenceAssemblies |

Dependencies use the lowest versions that have assets for every target and no known vulnerabilities, so legacy
applications are not forced onto new major versions (ARCHITECTURE.md §1.7.3). Adding a runtime dependency needs
maintainer approval.

### Documentation rules

- `docs/COMPATIBILITY.md` lists only configurations that passed the test suite, with exact versions and the date.
- `docs/BENCHMARKS.md` contains only measured results produced by the harness.
- Documentation describes the code as it is. When behaviour changes, update ARCHITECTURE.md, the affected guide and
  `CHANGELOG.md` in the same pull request.
- Known defects and limitations go into `docs/KNOWN-LIMITATIONS.md` until they are fixed.

## Acceptance criteria for a release

1. Every public API is implemented as documented, with XML documentation; the PublicAPI files match.
2. Every guarantee in ARCHITECTURE.md §11 has at least one test that fails if the guarantee is broken.
3. Every failure scenario in ARCHITECTURE.md §12.5 has a passing test.
4. Every operation meets the complexity and round-trip counts in ARCHITECTURE.md §13.
5. Every key the library writes has a TTL (no key with `PTTL` −1 after a full suite run).
6. Zero warnings, no placeholders, no runtime dependencies outside the list above.
7. Documentation is complete; `COMPATIBILITY.md` lists only tested configurations.
8. The README quick start and the implementation guide work verbatim (the samples are built and run).
9. Isolation: all scope tests (Z) pass, including the command audit.

## Release gates

Version 1.0.0 is published **only when every gate passes**. Blockers are reported, never bypassed.

| Gate | Requirement | Status (2026-12-15) |
|---|---|---|
| G1 | Build: zero warnings, XML docs complete, PublicAPI files complete | Passed (Release build, 0 warnings) |
| G2 | No `NotImplementedException`, `TODO`, `FIXME`, `HACK` in `src`; no `FLUSHALL`, `FLUSHDB`, `KEYS` in `src` or the Lua scripts; no placeholder tests | Command audit (Z-10) passed at runtime. The scripted source scan is not automated yet; run it manually before release. |
| G3 | All unit tests pass; line coverage reported (target ≥ 85 %) | Unit tests pass; coverage not yet measured |
| G4 | All integration (I) and scope (Z) tests pass on every server row claimed in `COMPATIBILITY.md` | Passed on Redis 8.12.2 (standalone, Sentinel, Cluster). Some planned tests are not implemented yet (ARCHITECTURE.md §16.0). |
| G4a | Framework suite (X) passes on every claimed runtime | Passed on .NET 10, .NET 8 and .NET Framework 4.8.1. Other runtimes are not claimed. |
| G5 | Fault-injection and multi-process suites pass | Fault injection passed (F-05 not implemented); multi-process M-01 to M-03, N-20 and X-04 passed (final campaign) |
| G6 | Semantic suite passes on at least one search-enabled server | Passed on Redis 8.12.2 |
| G7 | End-to-end benchmark harness executed; raw results published | Done (B0–B4, rerun after the final campaign; initial load at 10k, 200k, 1M); B5–B8 and R1 not run |
| G8 | Package validation, contents and developer-experience tests (P-01…P-05) | **Blocked:** packing needs the author name |
| G9 | Package ID `Ishanova.Redis.RedisCache` still available immediately before publishing | Check at release time |
| G10 | Independent implementation review with no open critical or high findings | Awaiting the independent (Codex) final review. Earlier findings resolved (KNOWN-LIMITATIONS.md). |
| G11 | Explicit owner approval to publish | Not given |

### Packing

The package metadata (author, company, copyright, MIT licence) is set in the project files:

```shell
dotnet pack src/Ishanova.Redis.RedisCache -c Release -o artifacts
```

Only the owner publishes to NuGet.

## License

By contributing, you agree that your contributions are licensed under the MIT License (see [LICENSE](LICENSE)).
