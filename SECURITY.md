# Security policy

## Supported versions

| Version | Supported |
|---|---|
| 1.0.x | Yes (after release) |
| Earlier builds | No |

Security fixes are released as patch versions of the latest minor version.

## Reporting a vulnerability

**Please do not report security vulnerabilities in public issues, discussions or pull requests.**

Report them privately through the repository's **Security** tab, using GitHub's private vulnerability reporting
("Report a vulnerability"). Include:

- the affected version, .NET runtime and Redis or Valkey version;
- a description of the issue and its impact;
- steps or a minimal program to reproduce it;
- any suggested fix or mitigation.

You can expect an acknowledgement within 7 days, and an assessment with a planned fix or mitigation within 30 days.
Please give us a reasonable time to release a fix before you disclose the issue publicly. Reporters are credited in
the release notes unless they ask not to be.

> Maintainers: enable private vulnerability reporting in the repository settings before the repository is made
> public. If you prefer an e-mail contact, add it here.

## Scope

In scope: the `Ishanova.Redis.RedisCache` library, its Lua scripts, its storage format, and the samples in this
repository.

Out of scope: vulnerabilities in Redis, Valkey, StackExchange.Redis, .NET or other dependencies. Report those to their
maintainers. Issues that require an attacker who already holds the application's Redis credentials are also out of
scope, because such an attacker can read and write the server directly (see below). Report them anyway if the library
makes such an attack worse.

## Security design

What the library does to protect your data, and what it relies on you to do.

**What the library guarantees**

- **No keys, tenants or payloads in telemetry.** Logs, metrics and traces never contain cache keys, tenant
  IDs or values. StackExchange.Redis exception messages can include commands and keys, so the library turns that off
  unless you set `IncludeCommandDetailsInExceptions = true`.
- **Optional key hashing.** With `HashKeys = true`, keys, tags and tenant IDs are stored only as SHA-256 hashes, so
  they never appear in Redis key names, `MONITOR` output or slow logs.
- **Scope isolation.** Every key, channel, stream and index belongs to exactly one cache scope. The library never sends
  `FLUSHALL`, `FLUSHDB` or `KEYS`, and never reads or writes outside its prefix. This is verified by a command audit
  in the test suite.
- **No polymorphic deserialization.** The default `SystemTextJsonCacheSerializer` never enables type-name handling, so
  cached data cannot choose which .NET type is created. Each entry also records a fingerprint of the expected type and
  serializer. A mismatch reads as a miss.
- **Corrupt or foreign data is never trusted.** Malformed entries, and values written under the prefix by other
  clients, are read as misses and never overwritten or deleted by the library.
- **Bounded input.** Key, tag and payload sizes are limited (`MaxTagLength`, `MaxTagsPerEntry`, `MaxPayloadBytes`).
  Oversized keys are hashed, and oversized payloads are not cached.

**What you are responsible for**

- **Isolation is not authorization.** Scopes and tenants separate *data* between applications and tenants that use
  the library correctly. Any code holding the Redis credentials can read and change everything those credentials
  allow. Give each application its own Redis ACL user, restricted to its key prefix and channel. A tested ACL
  example is in [docs/OPERATIONS.md](docs/OPERATIONS.md).
- **Protect the connection.** Use TLS (`ssl=true` in the connection string) and authentication on any network you do
  not fully control. Keep connection strings out of source control.
- **Cached data is not encrypted at rest.** Values are stored as serialized and, for larger values, compressed bytes.
  If you cache sensitive data, protect the Redis server and its persistence files and backups accordingly. You can
  also encrypt payloads with a custom `ICacheSerializer`.
- **Semantic caching shares answers by similarity.** With `AllowSemanticMatch`, a sufficiently similar prompt in the
  same tenant, model and parameter scope receives a cached answer. Do not enable similarity matching for responses
  that must depend on the exact user or prompt. Read [docs/SEMANTIC-CACHING.md](docs/SEMANTIC-CACHING.md).
- **Keep dependencies patched.** If you upgrade StackExchange.Redis to 3.x, also reference a patched System.Text.Json
  (see [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md)).
