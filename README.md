# LicenseSeat C# SDK

[![CI](https://github.com/licenseseat/licenseseat-csharp/actions/workflows/ci.yml/badge.svg)](https://github.com/licenseseat/licenseseat-csharp/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/LicenseSeat.svg)](https://www.nuget.org/packages/LicenseSeat/)
[![OpenUPM](https://img.shields.io/npm/v/com.licenseseat.sdk?label=openupm&registry_uri=https://package.openupm.com)](https://openupm.com/packages/com.licenseseat.sdk/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://opensource.org/licenses/MIT)

Official C# SDK for the [LicenseSeat](https://licenseseat.com) licensing platform. Add license validation to your app in minutes.

> [!TIP]
> **Building a Unity game?** Use the dedicated [Unity package](#unity). It bundles its pinned managed dependencies for UPM and includes static C# 9/linker compatibility checks. Run real Editor, player, and IL2CPP builds on every Unity/platform combination you ship.

## Quick Start

**Install:**
```bash
dotnet add package LicenseSeat
```

**Use:**
```csharp
using LicenseSeat;

var client = new LicenseSeatClient(new LicenseSeatClientOptions
{
    ApiKey = "your-api-key",
    ProductSlug = "your-product"
});

// Activate a license
var license = await client.ActivateAsync("XXXX-XXXX-XXXX-XXXX");

// Check entitlements
if (client.HasEntitlement("pro-features"))
{
    // Enable pro features
}
```

That's it. You're licensed.

> [!IMPORTANT]
> Use only a restricted client key scoped to `licenses:validate`. Any credential embedded in a desktop, mobile, game, or WebGL build can be extracted; never ship an administrator or server-write key. Treat end-user license keys as secrets as well: keep them out of URLs, logs, crash reports, analytics, and API responses.

## Features

| Feature                | Description                                     |
| ---------------------- | ----------------------------------------------- |
| **License Activation** | Activate, validate, and deactivate licenses     |
| **Entitlements**       | Feature gating with usage limits and expiration |
| **Offline Mode**       | Ed25519 signature verification when offline     |
| **Auto-Validation**    | Background validation at configurable intervals |
| **Heartbeat**          | Periodic liveness pings with auto-heartbeat     |
| **Telemetry**          | Device and environment data sent with requests  |
| **Events**             | React to license changes in real-time           |
| **DI Support**         | First-class ASP.NET Core integration            |

## Platform Support

| Platform                               | Package | Install                          |
| -------------------------------------- | ------- | -------------------------------- |
| **.NET** (Console, ASP.NET, WPF, MAUI) | NuGet   | `dotnet add package LicenseSeat` |
| **Godot 4**                            | NuGet   | `dotnet add package LicenseSeat` |
| **Unity**                              | UPM     | [See Unity section](#unity)      |

## Installation

### NuGet (.NET, Godot)

```bash
dotnet add package LicenseSeat
```

**Requirements:** a runtime implementing .NET Standard 2.0. CI runs the full test suite on .NET 9 (Linux, macOS, Windows) and on **.NET Framework 4.8** (Windows). On .NET Framework, enable `AutoGenerateBindingRedirects` in your executable (the SDK default for SDK-style projects) because System.Text.Json brings newer System.Memory/Unsafe assemblies.

### Unity

> [!NOTE]
> Unity has a dedicated SDK with WebGL, iOS, and Android support. Don't use NuGet for Unity - use the Package Manager instead.

**Option 1: Git URL (Recommended)**

1. Open **Window → Package Manager**
2. Click **+** → **Add package from git URL...**
3. Paste:
   ```
   https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity
   ```

**Option 2: manifest.json**

Add to `Packages/manifest.json`:
```json
{
  "dependencies": {
    "com.licenseseat.sdk": "https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity"
  }
}
```

**Option 3: OpenUPM**
```bash
openupm add com.licenseseat.sdk
```

**Pin to a version:**
```
https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity#v0.6.0
```

## Usage Examples

### Basic Client

```csharp
using LicenseSeat;

var client = new LicenseSeatClient(new LicenseSeatClientOptions
{
    ApiKey = "your-api-key",
    ProductSlug = "your-product"
});

// Activate a license (binds to this device)
var license = await client.ActivateAsync("LICENSE-KEY");
Console.WriteLine("License activated"); // Never log or return the license key.
Console.WriteLine($"Status: {license.Status}");
Console.WriteLine($"Plan: {license.PlanKey}");

// Validate a license (check if it's valid without activating)
var result = await client.ValidateAsync("LICENSE-KEY");
if (result.Valid)
{
    Console.WriteLine("License is valid!");
    Console.WriteLine($"Active Seats: {result.License?.ActiveSeats}/{result.License?.SeatLimit}");
}
else
{
    Console.WriteLine($"Invalid: {result.Code} - {result.Message}");
}

// Check entitlements
if (client.HasEntitlement("premium"))
{
    // Unlock premium features
}

// Get current status
var status = client.GetStatus();
Console.WriteLine($"Status: {status.StatusType}");

// Deactivate when done (frees up a seat)
await client.DeactivateAsync();
```

### Static API (Singleton)

Perfect for desktop apps where you want global access:

```csharp
using LicenseSeat;

// Configure once at startup
LicenseSeat.LicenseSeat.Configure("your-api-key", "your-product", options =>
{
    options.AutoValidateInterval = TimeSpan.FromHours(1);
});

// Use anywhere in your app
await LicenseSeat.LicenseSeat.Activate("LICENSE-KEY");

if (LicenseSeat.LicenseSeat.HasEntitlement("premium"))
{
    // Premium features
}

var status = LicenseSeat.LicenseSeat.GetStatus();
var license = LicenseSeat.LicenseSeat.GetCurrentLicense();

// Cleanup on exit
LicenseSeat.LicenseSeat.Shutdown();
```

### ASP.NET Core Dependency Injection

```csharp
// Program.cs
builder.Services.AddLicenseSeatClient("your-api-key", "your-product");

// Or with full options:
builder.Services.AddLicenseSeatClient(options =>
{
    options.ApiKey = "your-api-key";
    options.ProductSlug = "your-product";
    options.AutoValidateInterval = TimeSpan.FromMinutes(30);
});
```

```csharp
// Your controller or service
public class LicenseController : ControllerBase
{
    private readonly ILicenseSeatClient _client;

    public LicenseController(ILicenseSeatClient client) => _client = client;

    [HttpPost("activate")]
    public async Task<IActionResult> Activate([FromBody] string licenseKey)
    {
        var license = await _client.ActivateAsync(licenseKey);
        return Ok(new { license.Status });
    }

    [HttpGet("status")]
    public IActionResult GetStatus()
    {
        var status = _client.GetStatus();
        return Ok(new { status.StatusType, status.Message });
    }
}
```

### Event Handling

```csharp
// Subscribe to license events
client.Events.On(LicenseSeatEvents.LicenseValidated, _ =>
    Console.WriteLine("License validated!"));

client.Events.On(LicenseSeatEvents.ValidationFailed, _ =>
    Console.WriteLine("Validation failed!"));

client.Events.On(LicenseSeatEvents.EntitlementChanged, _ =>
    Console.WriteLine("Entitlements updated!"));

client.Events.On(LicenseSeatEvents.LicenseActivated, _ =>
    Console.WriteLine("License activated"));

client.Events.On(LicenseSeatEvents.LicenseDeactivated, _ =>
    Console.WriteLine("License deactivated"));

// Heartbeat events
client.Events.On(LicenseSeatEvents.HeartbeatSuccess, _ =>
    Console.WriteLine("Heartbeat sent"));

client.Events.On(LicenseSeatEvents.HeartbeatError, data =>
    Console.WriteLine("Heartbeat failed"));
```

### Offline Validation

```csharp
var client = new LicenseSeatClient(new LicenseSeatClientOptions
{
    ApiKey = "your-api-key",
    ProductSlug = "your-product",
    OfflineFallbackMode = OfflineFallbackMode.NetworkOnly,
    MaxOfflineDays = 14,  // Allow 14 days without a successful online validation

    // Survive app and OS restarts (0.6.0+). Without a store, state is memory-only.
    LicenseStore = FileLicenseStore.ForApplication("YourApp"),

    // Required to verify offline after a restart: GET /api/v1/signing_keys/{kid}
    SigningKeyId = "your-signing-key-id",
    SigningPublicKey = "BASE64_RAW_32_BYTE_ED25519_PUBLIC_KEY"
});

// Validate - falls back to the persisted offline token if the network fails
var result = await client.ValidateAsync("LICENSE-KEY");
if (result.Offline)
{
    Console.WriteLine("Validated offline with the signed offline token");
}
```

After activation the SDK fetches an Ed25519-signed offline token and refreshes it
after each successful online validation of a restored session and every
`OfflineLicenseRefreshInterval`. Offline fallback (network failures only, never an
authoritative server rejection):
- Verifies the token signature, canonical payload, license, product and device claims
- Checks token expiry (`exp`), not-before (`nbf`) and the license's own expiry
- Enforces `MaxOfflineDays` from the token's issue time
- Detects clock rollback, including across restarts when a store is configured
- Returns the entitlements signed into the token

**Persistence (`LicenseStore`).** `FileLicenseStore` writes small JSON files to
`%LOCALAPPDATA%\YourApp\LicenseSeat` (or the platform equivalent), atomically. It
stores the activation (license key, device and activation time only), the device
fingerprint, the signed offline token and the clock-rollback floor. Nothing read back
grants access on its own: the token is re-verified on every use; status, expiry,
entitlements and validation results are never restored (a restored license is
`Pending` until validated); and **signing keys are never persisted** (local files are
writable by whoever the signature protects against), which is why an offline restart
needs the pinned `SigningPublicKey`. Without the pin, a restarted app validates online
and re-establishes the key in memory; only a cold start with no network fails closed
with `no_public_key`. An online `valid: false`, `Reset()`, `PurgeCachedLicense()` and
deactivation delete the token. Implement `ILicenseStore` yourself for encrypted (e.g.
DPAPI) or Unity `persistentDataPath` storage.

**Device fingerprint.** The default fingerprint is unchanged from 0.5.x
(`sha256(machine:user:osVersion)`), so upgrading keeps every existing activation. With
a store, the fingerprint an install activated with is persisted together with the OS
version it was derived from; on load it must re-derive from *this* machine's name and
user name, so it survives Windows updates (no new device, no extra seat) but cannot be
copied to, or rewritten for, a machine or account with a different name. Custom
fingerprints are not persisted as identity: if you supply your own, set the `DeviceId`
option, which always wins. If the stored device record exists but cannot be read
(e.g. locked by antivirus), `ActivateAsync` throws `device_identity_unavailable` rather
than activating a new device; retry.

**Limits of offline enforcement.** The offline window is bounded by signed values:
the token's `exp`, the license expiry (and any shorter expiry the server reported in
this process), and `MaxOfflineDays` from the token's issue time. Clock-rollback
detection persists a last-seen floor, and a token is not restored without it, but a
user who both edits the store and turns the system clock back can replay an old token
within its signed window, and restoring a complete earlier snapshot of the store
directory restores its state; that is inherent to offline licensing without a trusted
clock or tamper-proof storage. Concurrent writers in *different processes* can race
on the rollback floor in a narrow window (instances within one process are
serialized). `GetStatus()` and `HasEntitlement()` stop granting offline access when that
window closes, even without another `ValidateAsync` call.

### Godot 4

```csharp
using System.Threading.Tasks;
using Godot;
using LicenseSeat;

public partial class LicenseManager : Node
{
    private LicenseSeatClient _client;

    public override void _Ready()
    {
        _client = new LicenseSeatClient(new LicenseSeatClientOptions
        {
            ApiKey = "your-api-key",
            ProductSlug = "your-product"
        });
    }

    public async Task ValidateLicenseAsync(string licenseKey)
    {
        var result = await _client.ValidateAsync(licenseKey);
        if (result.Valid)
            GD.Print("License is valid!");
        else
            GD.Print($"Invalid: {result.Code}");
    }

    public override void _ExitTree() => _client?.Dispose();
}
```

### Unity

Use the maintained examples installed with the UPM package. They avoid logging license keys or raw server errors and bind cancellation to the Unity component lifecycle.

**Unity SDK Features:**
- **Managed implementation** - No native plugin; pinned managed dependencies are bundled
- **IL2CPP metadata** - A package `link.xml` preserves reflection-sensitive types
- **WebGL transport** - Uses a bounded, same-origin `UnityWebRequest` adapter
- **Editor Tools** - Settings window, inspectors
- **Samples** - Import from Package Manager

The repository's compatibility harness is static validation, not proof of a real Unity/IL2CPP build. Test every Unity LTS and player backend you support before release.

Full Unity docs: [src/LicenseSeat.Unity/README.md](src/LicenseSeat.Unity/README.md)

## Configuration

| Option                 | Default                            | Description                                   |
| ---------------------- | ---------------------------------- | --------------------------------------------- |
| `ApiKey`               | --                                 | Your LicenseSeat API key **(required)**       |
| `ProductSlug`          | --                                 | Your product identifier **(required)**        |
| `ApiBaseUrl`           | `https://licenseseat.com/api/v1`   | API endpoint                                  |
| `AutoValidateInterval` | 1 hour                             | Background validation interval (0 = disabled) |
| `HeartbeatInterval`    | 5 minutes                          | Background heartbeat interval (0 = disabled)  |
| `TelemetryEnabled`     | `true`                             | Send device telemetry with API requests       |
| `AppVersion`           | auto-detected                      | Your app version for telemetry                |
| `AppBuild`             | auto-detected                      | Your app build identifier for telemetry       |
| `MaxRetries`           | 3                                  | Retry attempts for failed requests            |
| `RetryDelay`           | 1 second                           | Base delay between retries                    |
| `OfflineFallbackMode`  | `Disabled`                         | Offline validation mode                       |
| `MaxOfflineDays`       | 0                                  | Offline grace period (0 = disabled)           |
| `LicenseStore`         | `null` (memory only)               | Durable storage, e.g. `FileLicenseStore`      |
| `SigningKeyId`         | `null`                             | Pinned signing key ID (with `SigningPublicKey`) |
| `SigningPublicKey`     | `null`                             | Pinned Ed25519 key for offline after restart  |
| `MaxClockSkew`         | 5 minutes                          | Clock tamper tolerance                        |
| `HttpTimeout`          | 30 seconds                         | Request timeout                               |
| `Debug`                | `false`                            | Enable debug logging                          |

## API Reference

### LicenseSeatClient Methods

| Method | Description |
|--------|-------------|
| `ActivateAsync(licenseKey)` | Activate a license on this device |
| `ValidateAsync(licenseKey)` | Validate a license (check if valid) |
| `DeactivateAsync()` | Deactivate the current license |
| `HeartbeatAsync()` | Send a heartbeat for the active license |
| `HasEntitlement(key)` | Check if an entitlement is active |
| `CheckEntitlement(key)` | Get detailed entitlement status |
| `GetStatus()` | Get current license status |
| `GetCurrentLicense()` | Get the cached license |
| `TestAuthAsync()` | Test API connectivity |

All async methods also have synchronous wrappers (`Activate`, `Validate`, `Deactivate`, `Heartbeat`, `TestAuth`) for environments that don't support async.

### ValidationResult Properties

| Property | Type | Description |
|----------|------|-------------|
| `Valid` | `bool` | Whether the license is valid |
| `Code` | `string?` | Error code if invalid |
| `Message` | `string?` | Error message if invalid |
| `Offline` | `bool` | True if validated offline |
| `License` | `License?` | License data |
| `ActiveEntitlements` | `List<Entitlement>?` | Active entitlements |
| `Warnings` | `List<ValidationWarning>?` | Any warnings |

### License Properties

| Property | Type | Description |
|----------|------|-------------|
| `Key` | `string` | The license key |
| `Status` | `string?` | License status (active, expired, etc.) |
| `ExpiresAt` | `DateTimeOffset?` | When the license expires |
| `PlanKey` | `string?` | Associated plan |
| `SeatLimit` | `int?` | Maximum allowed seats |
| `ActiveSeats` | `int` | Currently used seats |
| `ActiveEntitlements` | `List<Entitlement>?` | Active entitlements |

## Error Handling

```csharp
try
{
    var license = await client.ActivateAsync("INVALID-KEY");
}
catch (ApiException ex) when (ex.Code == "license_not_found")
{
    Console.WriteLine("License key not found");
}
catch (ApiException ex) when (ex.Code == "seat_limit_exceeded")
{
    Console.WriteLine($"All {ex.Details?["seat_limit"]} seats are in use");
}
catch (ApiException ex)
{
    // Log bounded classifications, not license keys or raw remote messages.
    Console.WriteLine($"API Error: {ex.Code ?? "unknown"}");
    Console.WriteLine($"Status: {ex.StatusCode}");
    Console.WriteLine($"Retryable: {ex.IsRetryable}");
}
```

Common error codes:
- `license_not_found` - Invalid license key
- `expired` - License has expired
- `revoked` - License has been revoked
- `suspended` - License is suspended
- `not_active` - License is not active (for example pending or canceled)
- `seat_limit_exceeded` - All seats are in use
- `device_not_activated` - Device not activated for this license
- `rate_limit_exceeded` - Too many requests (HTTP 429)

An invalid or missing API key is HTTP 401 (`ex.StatusCode`); its body is `{ "error": "invalid_token", "message": "..." }` (or `missing_token`, `expired_key`, `revoked_key`), and a key without the needed scope is a 403 with `"error": "missing_scope"`.

## Heartbeat

The SDK sends periodic heartbeat pings to let the server know the device is still active. This powers the "last seen" tracking in your LicenseSeat dashboard.

**Automatic heartbeat** starts after activation and runs on a background timer (default: every 5 minutes). A heartbeat is also sent after each auto-validation cycle.

```csharp
var client = new LicenseSeatClient(new LicenseSeatClientOptions
{
    ApiKey = "your-api-key",
    ProductSlug = "your-product",
    HeartbeatInterval = TimeSpan.FromMinutes(5) // default
});
```

**Disable the auto-heartbeat timer** by setting the interval to zero. Heartbeats will still be sent after each auto-validation cycle:

```csharp
options.HeartbeatInterval = TimeSpan.Zero;
```

**Send a heartbeat manually** at any time:

```csharp
// Async
await client.HeartbeatAsync();

// Sync
client.Heartbeat();

// Static API
await LicenseSeat.LicenseSeat.Heartbeat();
```

**Listen for heartbeat events:**

```csharp
client.Events.On(LicenseSeatEvents.HeartbeatSuccess, _ =>
    Console.WriteLine("Heartbeat acknowledged"));

client.Events.On(LicenseSeatEvents.HeartbeatError, _ =>
    Console.WriteLine("Heartbeat failed"));
```

## Telemetry & Privacy

The SDK collects device telemetry and sends it with API requests to help you understand your user base. The following data is collected:

| Field             | Example                        | Description                              |
| ----------------- | ------------------------------ | ---------------------------------------- |
| `sdk_name`        | `csharp`                       | SDK identifier (always "csharp")         |
| `sdk_version`     | `0.6.0`                        | SDK version                              |
| `os_name`         | `Windows`                      | Operating system (Windows, macOS, Linux) |
| `os_version`      | `10.0.22631.0`                 | Operating system version                 |
| `platform`        | `native`                       | Runtime platform (`native` or `unity`)   |
| `device_type`     | `desktop`                      | Device type (desktop, server, mobile)    |
| `device_model`    | `DESKTOP-ABC123`               | Machine name (nullable)                  |
| `architecture`    | `x64`                          | CPU architecture (x64, arm64, etc.)      |
| `cpu_cores`       | `8`                            | Number of processor cores                |
| `memory_gb`       | `16`                           | Total system memory in GB                |
| `locale`          | `en-US`                        | Current culture                          |
| `language`        | `en`                           | Two-letter ISO language code             |
| `timezone`        | `America/New_York`             | IANA timezone identifier                 |
| `runtime_version` | `.NET 8.0.0`                   | .NET runtime description                 |
| `app_version`     | `1.2.0`                        | Your app version (nullable)              |
| `app_build`       | `42`                           | Your app build (nullable)                |

Nullable fields are omitted when unavailable. Device model is normally the machine name and can be personal or pseudonymous data; assess disclosure/consent requirements for your users, or disable telemetry. The SDK does not add the caller's IP address to this payload, although the API server necessarily observes the connection IP.

**Set your app version** so you can track which versions your users are running:

```csharp
var client = new LicenseSeatClient(new LicenseSeatClientOptions
{
    ApiKey = "your-api-key",
    ProductSlug = "your-product",
    AppVersion = "1.2.0",
    AppBuild = "42"
});
```

If not set, `AppVersion` and `AppBuild` are auto-detected from the entry assembly metadata.

**To disable telemetry** (e.g., for GDPR compliance):

```csharp
var client = new LicenseSeatClient(new LicenseSeatClientOptions
{
    ApiKey = "your-api-key",
    ProductSlug = "your-product",
    TelemetryEnabled = false
});
```

When telemetry is disabled, no device information is sent with API requests. License activation, validation, and heartbeat continue to work normally.

## Documentation

Full API documentation: [licenseseat.com/docs](https://licenseseat.com/docs)

---

## Development

### Prerequisites

- A supported .NET SDK (CI pins the exact SDK versions in the workflow)

### Commands

```bash
# Build
dotnet build

# Test (unit tests)
dotnet test

# Test with coverage and enforce the repository floor
dotnet test tests/LicenseSeat.Tests --collect:"XPlat Code Coverage" --results-directory artifacts/coverage
./scripts/check-coverage.py "$(find artifacts/coverage -mindepth 2 -maxdepth 2 -name coverage.cobertura.xml -type f -print -quit)" --minimum-lines 80 --minimum-branches 70

# Package
dotnet pack --configuration Release --output ./artifacts
```

### Testing

The SDK has unit tests, live stress tools, and a static Unity compilation harness:

#### Unit Tests

Unit tests run offline and test internal SDK logic:

```bash
dotnet test tests/LicenseSeat.Tests
```

On Windows this runs the suite on both .NET 9 and .NET Framework 4.8. On
macOS/Linux it runs .NET 9 only: net48 is still compiled there (so the lock file
is identical everywhere) but is not a test target. To run a single framework:
`dotnet test tests/LicenseSeat.Tests --framework net9.0` (or `net48`, Windows only).

#### Integration Tests (Stress Tests)

Integration tests run against the live LicenseSeat API and validate the complete SDK functionality:

```bash
dotnet run --project tests/StressTest
```

**What's tested:**

| Category | Tests |
|----------|-------|
| **Client Operations** | Create, authenticate, validate, activate, deactivate |
| **Static API** | Singleton pattern for desktop apps |
| **Dependency Injection** | ASP.NET Core integration |
| **Error Handling** | Invalid keys, wrong product, invalid API key |
| **Stress Tests** | Concurrent validations, parallel client creation |
| **Offline Cryptography** | Ed25519 signature verification, tamper detection |
| **User Journey** | 15 real-world customer scenarios |

**User Journey Scenarios:**

1. First-time user activation
2. Entitlement/feature gating
3. Auto-validation in background
4. Offline token caching
5. Network outage handling
6. Tampered token detection
7. Clock tampering detection
8. Expired token handling
9. Device switching
10. Seat limit enforcement
11. Invalid license key handling
12. Wrong product slug (security)
13. Invalid API key (security)
14. Event-driven UI updates
15. Graceful shutdown

**Running with your own credentials:**

Set environment variables before running:

```bash
export LICENSESEAT_API_KEY="your-api-key"
export LICENSESEAT_PRODUCT_SLUG="your-product"
export LICENSESEAT_LICENSE_KEY="your-license-key"
dotnet run --project tests/StressTest
```

> **Note:** Integration tests require a valid LicenseSeat account and license. Tests may fail if the license seat limit is reached.
> Use dedicated, revocable test credentials. The tools redact API/license keys but may print product, device, plan, entitlement, and timing metadata.

### Development Workflow

#### Before Pushing / Submitting a PR

Run these checks before pushing any changes:

```bash
# 1. Build and run unit tests
dotnet build
dotnet test

# 2. Ensure Unity SDK is in sync with main SDK
./scripts/validate-unity-sync.sh

# If out of sync, run:
./scripts/sync-unity-core.sh --replace-symlinks

# 3. Validate Unity package structure
./scripts/validate-unity-package.sh

# 4. Compile Unity runtime/editor/samples/tests under the C# 9 compatibility contract
dotnet build tests/LicenseSeat.Unity.Compile --configuration Release
```

> **Important:** The Unity SDK shares core files with the main SDK. After modifying any files in `src/LicenseSeat/`, you must sync them to the Unity package using the sync script.

#### Before Releasing

1. Ensure all CI checks pass
2. Run the full validation suite:
   ```bash
   dotnet build --configuration Release
   dotnet test --configuration Release
   ./scripts/validate-unity-sync.sh
   ./scripts/validate-unity-package.sh
   dotnet build tests/LicenseSeat.Unity.Compile --configuration Release
   ```
3. Run real Unity Editor, player, and IL2CPP builds for every supported target. The static harness cannot replace them.
4. Update version numbers (see Release Steps below)
5. Update CHANGELOG.md

### Releasing

This repo contains two packages:
- **NuGet:** `LicenseSeat` for .NET/Godot
- **Unity:** `com.licenseseat.sdk` for Unity via UPM

#### Release Steps

1. **Update versions:**
   ```bash
   # src/LicenseSeat/LicenseSeat.csproj
   <Version>1.0.0</Version>

   # src/LicenseSeat.Unity/package.json
   "version": "1.0.0"

   # src/LicenseSeat.Unity/CHANGELOG.md
   ## [1.0.0] - YYYY-MM-DD
   ```

2. **Validate:**
   ```bash
   ./scripts/validate-unity-sync.sh
   ./scripts/validate-unity-package.sh
   ```

3. **Tag and release:**
   ```bash
   git add -A && git commit -m "Release v1.0.0"
   git tag v1.0.0 && git push origin main v1.0.0
   gh release create v1.0.0 --title "v1.0.0" --generate-notes
   ```

4. **Automatic:** CI publishes to NuGet. Unity is available via Git tag:
   ```
   https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity#v1.0.0
   ```

#### OpenUPM (One-Time)

1. Go to [openupm.com/packages/add](https://openupm.com/packages/add/)
2. Submit: `https://github.com/licenseseat/licenseseat-csharp`
3. OpenUPM auto-detects `src/LicenseSeat.Unity/package.json`

After approval, new tags are automatically published.

#### NuGet Trusted Publishing

This repo uses [NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) (OIDC, no API keys).

Setup:
1. Add `NUGET_USER` variable in repo settings
2. Create `nuget-publish` environment
3. Configure trusted publishing policy on nuget.org

---

## Contributing

1. Fork the repository
2. Create a feature branch: `git checkout -b feature/amazing`
3. Commit changes: `git commit -m 'Add amazing feature'`
4. Push: `git push origin feature/amazing`
5. Open a Pull Request

## License

MIT - see [LICENSE](LICENSE)
