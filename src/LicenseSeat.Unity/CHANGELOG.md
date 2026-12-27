# Changelog

All notable changes to the LicenseSeat Unity SDK will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.7.1] - Source only

- Synchronize the shared SDK version for the .NET patch. Update installation, permissions and validation examples. The published Unity package remains `v0.6.0` pending separate Editor, player and IL2CPP checks.

## [0.7.0] - Source only

### Security

- Update `System.Text.Json` and its bundled dependencies to 10.0.16 to address [GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) and [GHSA-mr7c-36pq-2g89](https://github.com/advisories/GHSA-mr7c-36pq-2g89).

### Added

- Mirror the .NET 0.7.0 core. Set `SoftwareVersion` independently of telemetry and read the minimum and upper version bounds on online entitlements.

### Fixed

- Recheck license and feature expiry while running. Keep server refusals effective across outages, restarts and concurrent clients.
- Restore enabled background validation after a network outage. Ignore late responses and cancel pending seat operations when the session is reset or replaced.
- Keep active entitlements current. Deactivation recognizes HTTP 404 with `activation_not_found` or the exact legacy `not_found` and `Activation not found.` pair. Other 404s preserve the session.

## [0.6.0] - 2026-11-06

### Security

- Offline tokens with a zero-width validity window (`nbf == exp`) are
  rejected; the clock-skew tolerance on `nbf` made such a never-valid grant
  usable for up to five minutes (#39).

### Added

- Persistent offline licensing (#25). `LicenseSeatClientOptions.LicenseStore`
  takes an `ILicenseStore`; the core package's `FileLicenseStore` (not shipped in the Unity
  package; implement `ILicenseStore` over `Application.persistentDataPath`) stores
  the activation, device fingerprint, signed offline token and clock-rollback
  floor under the user's local (non-roaming) application data folder with
  atomic writes. A restarted app now resumes its session (`LicenseLoaded`) and,
  offline, validates against the persisted token for up to `MaxOfflineDays`,
  never beyond the token's `exp` or the license's expiry.
- `SigningPublicKey` / `SigningKeyId` options pin the organization's Ed25519
  key in the application. Signing keys are never persisted, so offline
  verification after a restart requires the pin; the pinned key is also used
  instead of fetching one.
- A restored session refreshes its offline token after its first successful
  online validation.

### Fixed

- Clock-rollback detection now works across restarts when a store is
  configured (the last-seen floor is persisted and only moves forward).
- Device fingerprint drift on Windows updates: the fingerprint an install
  activated with is persisted with the OS version it was derived from and
  reused for re-activation, validation and heartbeats, so an OS build change
  no longer orphans the activation or consumes a seat. On load it must
  re-derive from this machine's name and user name, so a copied or edited
  store cannot adopt another machine's fingerprint. The default derivation is
  unchanged (pinned by a golden test), so upgrading from 0.5.x presents the
  same fingerprint. An unreadable device record blocks activation
  (`device_identity_unavailable`) instead of silently creating a new device.
- An authoritative online rejection (`valid: false`) of the cached license now
  discards its offline token, so it cannot authorize offline use after a
  revocation. Rejecting an unrelated key leaves the cached license alone.
- Offline fallback is bound to the requested license key and device, not
  whatever the cache holds.
- An authoritative denial (`version_not_entitled`, `not_entitled`,
  `product_mismatch`, `floating_not_implemented`, `named_user_not_implemented`,
  case-insensitive; as `valid: false` or a thrown API error) is recorded as the
  current decision and persisted with the store. A later outage or relaunch no
  longer lets the offline grant override it; the grant itself is kept, and the
  next successful online validation or activation clears the denial. In 0.5.0
  a `valid: false` denial followed by a network failure returned a valid
  offline result.
  Denials from `ActivateAsync` count too; a `valid: false` denial without a
  license payload is accepted and recorded; a denial is never retried into a
  later network failure; an offline verification already in flight cannot
  publish over a denial that lands meanwhile; and a denial for a license other
  than the cached one leaves the cached license's offline authority alone.
  Heartbeat and offline-token errors carrying a denial code are recorded the
  same way, and a `valid: false` denial is recorded even when the rest of its
  payload (e.g. the license's actual, different product) fails validation.
- `GetStatus()` / `HasEntitlement()` stop reporting offline access once the
  verified token's window (exp, license expiry, `MaxOfflineDays`) closes.
- Successful online validation refreshes a stale offline token (older than
  `OfflineLicenseRefreshInterval`, missing its signing key, or carrying a
  different license expiry), and a shorter server-reported license expiry
  bounds offline use of an older token.
- A background offline-token sync that started before a reset, deactivation,
  rejection or new activation can no longer write its token back.
- A malformed offline token (e.g. a null entitlement) fails closed instead of
  throwing.
- A token retired by an online rejection stays retired: a copy restored into
  the store is not loaded again (the rollback-floor record carries a
  retired-token watermark).
- The clock-rollback floor is merged atomically between cache instances in a
  process and re-read before each offline verification.
- Refresh also triggers when the token is past `exp` or close to the
  `MaxOfflineDays` grace limit; the server-reported license expiry is persisted
  with the license, and only the cached license's own validation updates it.
- A replacement activation's offline sync is no longer lost when an older
  in-flight sync is discarded.
- `FileLicenseStore` no longer treats an inaccessible file or directory as
  absent (which could activate a new device); it reports a read fault.

### Changed

- `Reset()` / `PurgeCachedLicense()` clear the license, offline token and
  signing keys but keep the device fingerprint and clock-rollback floor; they
  are not authority, and discarding them would let a later activation on the
  same machine consume a new seat.
- The memory-only statement from 0.5.0 now applies only when no
  `LicenseStore` is configured (the default).

## [0.5.0] - 2026-08-10

### Security

- Moved license keys out of request URLs and into bounded JSON request bodies.
- Restricted credentials to the configured HTTPS origin and API base path;
  redirects, cookies, and oversized or malformed responses are rejected.
- Removed the public caller-supplied `HttpClient` constructor because an opaque
  auto-redirect handler can forward a bearer credential before post-response
  redirect checks run; custom transports remain an explicit adapter trust boundary.
- Made authoritative HTTP responses ineligible for offline fallback, including
  HTTP 408 and all 4xx/5xx responses.
- Made signed offline validation fail closed and bound signed claims to the
  license key, product slug, device fingerprint, key identifier, and timestamps.
- Added strict JSON, UTF-8, identifier, URL, and response-schema validation.
- Added lifecycle cancellation, non-overlapping background work, defensive cache
  copies, bounded telemetry, and secret-safe diagnostic logging.
- Replaced the Unity transport with a bounded UnityWebRequest implementation that
  applies the same origin, path, credential, redirect, content, and size policy.
- Bundled pinned managed dependencies from signature-verified NuGet packages with
  explicit assembly references, SHA-256 hashes, and redistribution notices.

### Changed

- Product scope is now configured once through
  `LicenseSeatClientOptions.ProductSlug`; the serialized `ProductId` field remains
  only as an obsolete compatibility alias.
- The built-in license and offline-token cache is explicitly memory-only.
- Unity device binding now hashes `SystemInfo.deviceUniqueIdentifier` when the
  platform exposes a usable value, with the core process fingerprint as fallback.
- The legacy serialized `ValidateOnStart` flag is retained for asset compatibility
  but hidden because there is no persisted license to validate after a restart.
- Updated the package and documentation to require Unity's .NET Standard 2.1
  profile and to distinguish target compatibility from tested build coverage.
- Updated System.Text.Json to 10.0.10 and BouncyCastle.Cryptography to 2.6.2.

### Testing

- Added adversarial tests for URL confusion, redirects, response limits,
  malformed payloads, identity mismatches, cancellation, disposal, time bounds,
  offline signature verification, and secret redaction.

## [0.3.0] - 2026-01-22

### Breaking Changes

- **API v1 Compatibility**: Updated SDK to use new LicenseSeat API v1 endpoint structure
- **ProductSlug Required**: `ProductSlug` is now a required configuration option
- **Field Renames**:
  - `device_identifier` → `device_id`
  - `license_key` → `key`
  - `ends_at` → `expires_at`
  - `active_activations_count` → `active_seats`
  - `reason_code` → `code`
  - `reason` → `message`
- **URL Structure**: Product-scoped endpoints were introduced. License keys are
  sent in request bodies as of 0.5.0.
- **Underscore URLs**: API endpoints use underscores (`/offline_token`, `/signing_keys/`) instead of hyphens

### Added

- `Activation` class in `ValidationResult` for device-specific validation info
- `ValidationWarning` model for API warnings
- Public `Ed25519Verifier` for external offline token verification
- Comprehensive integration test suite with 48 tests

### Fixed

- Unix timestamp units mismatch in clock tamper detection (was milliseconds, now seconds)
- Offline token response model alignment with new API structure

## [0.2.0] - 2026-01-20

### Added

- Initial release of LicenseSeat Unity SDK
- Managed C# implementation with no native libraries
- Target support for Windows, macOS, Linux, Android, iOS, and WebGL
- IL2CPP preservation metadata in `link.xml`
- `LicenseSeatLinkerProcessor` - automatic link.xml injection for UPM packages via `IUnityLinkerProcessor`
- `UnityWebRequestAdapter` for WebGL and cross-platform HTTP
- `LicenseSeatManager` MonoBehaviour for easy integration
- `LicenseSeatSettings` ScriptableObject for configuration
- `CreateValidationOptions()` method for API-compliant product slug handling
- Coroutine extensions for Unity-friendly async operations
- Editor window for testing and configuration
- Synchronous method wrappers for Editor scripts
- Offline license validation support
- Event system for reactive UI updates
- Sample scenes for basic usage and offline validation
- Comprehensive `UnityCompatibilityTests` for PRD compliance

### Fixed

- Corrected API base URL from `api.licenseseat.com` to `licenseseat.com/api`
- Fixed `IsValid` property access (was incorrectly called as method)
- Fixed `OfflineFallbackMode` enum usage in tests
- Added missing namespace imports across editor and runtime files
- Added `#if UNITY_5_3_OR_NEWER` guard to `TaskExtensions.cs`

### Changed

- Began migration away from the legacy `ProductId` naming
- Enhanced `link.xml` with all model types for IL2CPP compatibility
