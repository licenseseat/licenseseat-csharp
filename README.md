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

**Restore on startup**

```csharp
using LicenseSeat;

using var client = new LicenseSeatClient(new LicenseSeatClientOptions
{
    ApiKey = "your-publishable-key",
    ProductSlug = "your-product",
    LicenseStore = FileLicenseStore.ForApplication("YourApp"),
    AutoInitialize = false // This example awaits validation itself.
});

var license = client.GetCurrentLicense();
if (license == null)
{
    // Ask once in your activation UI. Keep the key out of logs.
    license = await client.ActivateAsync(PromptForLicenseKey());
}

// The restored record starts pending. Check the actual result.
var result = await client.ValidateAsync(license.Key);
if (result.Valid && client.HasEntitlement("premium"))
{
    // Enable premium features.
}
```

`PromptForLicenseKey()` represents your app's activation UI. The
[desktop sample](samples/Desktop) builds for .NET Framework 4.8 and .NET 9.
It covers hidden key entry, startup, validation, entitlements, signed offline
access, and explicit deactivation. Closing a window should keep the activation.

On Linux, `FileLicenseStore.ForApplication` follows the runtime's local data
directory (`$XDG_DATA_HOME` or `~/.local/share`). On a first install, .NET 7+
can resolve a missing directory under an existing private home (mode `0700`).
The first write creates the directories. If the runtime cannot verify that
location, the factory throws `InvalidOperationException`. Provision a private
local data directory or pass an approved absolute path to `new FileLicenseStore(path)`.
Keep license files out of shared or temporary directories.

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
https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity#v0.7.0
```

## Usage Examples

### Basic Client

The startup example above uses a per-user `FileLicenseStore` and awaits one
validation. If you prefer automatic startup validation, keep `AutoInitialize`
enabled and subscribe to lifecycle events before calling `Initialize()`
on a manually initialized client. Never unlock from a stored key alone.

Call `await client.DeactivateAsync()` only when the user explicitly releases
a seat. A validation refusal or a network failure is not a request for a new seat.

If the server already removed the activation, HTTP 404 with `activation_not_found`
completes deactivation and clears the local activation and offline token. For
older servers, both the code `not_found` and the message `Activation not found.`
must match exactly. Other 404 responses raise `ApiException` and leave the
local session intact.

### Static API (Singleton)

Perfect for desktop apps where you want global access:

```csharp
using LicenseSeat;

// Configure once at startup
LicenseSeat.LicenseSeat.Configure("your-api-key", "your-product", options =>
{
    options.LicenseStore = FileLicenseStore.ForApplication("YourApp");
    options.AutoInitialize = false;
});

var license = LicenseSeat.LicenseSeat.GetCurrentLicense()
    ?? await LicenseSeat.LicenseSeat.Activate(PromptForLicenseKey());
var result = await LicenseSeat.LicenseSeat.Validate(license.Key);

if (result.Valid && LicenseSeat.LicenseSeat.HasEntitlement("premium"))
{
    // Premium features
}

var status = LicenseSeat.LicenseSeat.GetStatus();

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

Enable `OfflineFallbackMode.NetworkOnly` and set `MaxOfflineDays` to a positive
value (1–36,600). The default mode is `Disabled`. A limit of `0` also disables
offline fallback. The SDK counts days from the token's signed issue time.

Keep one client alive while the app runs and dispose it at shutdown. Supply
your app's configuration and the matching public signing key and ID. This
example turns off automatic initialization so you can subscribe before
activation and await validation yourself.

```csharp
using System;
using System.Threading.Tasks;
using LicenseSeat;

public static class OfflineLicensing
{
    public static LicenseSeatClient Create(
        string apiKey, string productSlug, string signingKeyId, string signingPublicKey)
    {
        var client = new LicenseSeatClient(new LicenseSeatClientOptions
        {
            ApiKey = apiKey,
            ProductSlug = productSlug,
            AutoInitialize = false,
            OfflineFallbackMode = OfflineFallbackMode.NetworkOnly,
            MaxOfflineDays = 14,
            LicenseStore = FileLicenseStore.ForApplication("YourApp"),
            SigningKeyId = signingKeyId,
            SigningPublicKey = signingPublicKey
        });
        client.Events.On(LicenseSeatEvents.OfflineLicenseReady, _ =>
            Console.WriteLine("Offline token received for this session"));
        return client;
    }

    public static async Task<bool> CheckSavedLicenseAsync(LicenseSeatClient client)
    {
        var saved = client.GetCurrentLicense();
        if (saved == null) return false;

        var result = await client.ValidateAsync(saved.Key);
        if (result.Valid && result.Offline)
            Console.WriteLine("Validated offline");
        return result.Valid;
    }
}
```

On first use, call `await client.ActivateAsync(licenseKey)` with the user's key.
Activation schedules a background token download. Successful online
validation can renew a missing or aging token. The periodic refresh interval
(`OfflineLicenseRefreshInterval`) defaults to 72 hours.

**What ready means.** `LicenseSeatEvents.OfflineLicenseReady` reports a
signature-checked token in memory. It can fire without a store or after a
write fails. To check restart behavior, close the app, disconnect the network,
reopen it under the same user and device configuration, and validate the
saved license. A restored activation starts as `Pending`. Require both
`result.Valid` and `result.Offline` for a successful offline check. An offline
failure also sets `Offline`, with a reason in `Code`.

`ValidateAsync` tries the server first. Only network failures can trigger
offline fallback. Handle API exceptions separately. A server rejection
cannot be replaced by a cached grant. A successful offline result exposes
`ActiveEntitlements` and can have a null `License`. An absent displayed expiry
does not establish a perpetual license.

**Persistence.** Without a `LicenseStore`, cached state lasts only for the
session. `FileLicenseStore` writes under `%LOCALAPPDATA%\YourApp\LicenseSeat`
or the platform equivalent. The store can hold the activation identity and
time, a reported license expiry cap, the installation record, the signed
token, a clock-rollback floor and a current denial. Each write can fail
independently. Implement `ILicenseStore` for encrypted storage or a Unity
`persistentDataPath` location.

The SDK keeps fetched signing keys in memory. For a disconnected restart,
supply a trusted `SigningPublicKey` and matching `SigningKeyId` in the app.
Provision the pair from `GET /api/v1/signing_keys/{key_id}` while online.
A missing token can return `no_offline_license`, and an unavailable matching
public key can return `no_public_key`. Reconnect to validate and refresh
before trying again. Validation checks the signed token, license, product,
device and time bounds on each offline use.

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

**Limits of offline enforcement.** The earliest applicable deadline wins.
The SDK checks token expiry (`exp`), signed license expiry, any earlier
server expiry the client has retained, and `MaxOfflineDays` from issue. Clock-rollback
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
| `NetworkRecheckInterval` | 30 seconds | Retry a disconnected installation with automatic validation or, if only heartbeat is enabled, a heartbeat. No polling if both are disabled. |
| `HeartbeatInterval`    | 5 minutes                          | Background heartbeat interval (0 = disabled)  |
| `TelemetryEnabled`     | `true`                             | Send device telemetry with API requests       |
| `SoftwareVersion`      | `null`                             | Explicit version for licensing, independent of telemetry |
| `AppVersion`           | auto-detected                      | Your app version for telemetry                |
| `AppBuild`             | auto-detected                      | Your app build identifier for telemetry       |
| `MaxRetries`           | 3                                  | Retry attempts for failed requests            |
| `RetryDelay`           | 1 second                           | Base delay between retries                    |
| `OfflineFallbackMode`  | `Disabled`                         | Offline validation mode                       |
| `MaxOfflineDays`       | 0                                  | Token age cap from issue (0 = disabled)      |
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
| `sdk_version`     | `0.7.0`                        | SDK version                              |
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

Disabling telemetry omits the optional telemetry payload. License and device
identifiers required for licensing still travel with the request. An explicit
`SoftwareVersion` (1–64 visible ASCII characters) is sent separately as
`software_version` on activation, validation, heartbeats and offline-grant requests.
Check `result.Valid` on HTTP 200 too. A result with `version_not_entitled`
means that version is outside the plan. The `updates` entitlement can expose
an inclusive `MinimumVersion` and an exclusive `BelowVersion`.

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

### Releasing

The repository ships `LicenseSeat` on NuGet for .NET and Godot, and
`com.licenseseat.sdk` for Unity. Choose the release route **before creating a
tag**. OpenUPM can discover a dotted version even when the tag has a prefix.

#### Checks for both routes

1. Match the version in `src/LicenseSeat/LicenseSeat.csproj` and
   `src/LicenseSeat.Unity/package.json`. Update `CHANGELOG.md` and add a matching
   heading such as `## [0.7.0]` in `src/LicenseSeat.Unity/CHANGELOG.md`.
2. Run the release checks locally.

   ```bash
   ./scripts/test-release-source.sh
   dotnet restore LicenseSeat.sln --locked-mode
   dotnet build LicenseSeat.sln --configuration Release --no-restore
   dotnet test tests/LicenseSeat.Tests --configuration Release --no-build --framework net9.0
   ./scripts/validate-unity-sync.sh
   ./scripts/validate-unity-package.sh
   dotnet build tests/LicenseSeat.Unity.Compile --configuration Release --no-restore
   ```

3. Wait for all required CI checks on the exact commit, including .NET 9 on
   Linux, macOS and Windows, .NET Framework 4.8 on Windows, compatibility,
   static Unity validation, coverage, analyzers, dependency audit and packaging.

#### Stable NuGet release while Unity qualification is pending

1. Select the fully checked commit on `origin/main`. For version `0.7.0`,
   create the immutable Git tag `nuget/0_7_0` on that exact commit. Use
   underscores between the three numbers. Keep the tag free of dots and
   prerelease suffixes. Never move or reuse it. Do not create a GitHub release
   or push `v0.7.0` for this step.
2. Run the **Release** workflow manually (`workflow_dispatch`) on the marker
   with publication disabled. For example, run this from the repository.

   ```bash
   gh workflow run release.yml --ref nuget/0_7_0 -f version=0.7.0 -f publish_to_nuget=false
   ```

3. Check that the run used the intended commit and passed all checks. Dispatch
   again with publication enabled and review the `nuget-publish` approval.

   ```bash
   gh workflow run release.yml --ref nuget/0_7_0 -f version=0.7.0 -f publish_to_nuget=true
   ```

   The publishing run builds and validates its own package and symbols. It
   checks the marker, workflow commit and `origin/main` history again before
   NuGet login. A branch run can only validate a build. Confirm the published
   version on NuGet.org. Unity still requires the checks below.

#### Combined release with Unity

1. Run real Unity Editor, player and IL2CPP builds for every supported target
   on the qualified commit. The static compatibility harness cannot replace
   these checks.
2. Only after those checks pass, push the matching immutable `vX.Y.Z` tag
   (for example, `v0.7.0`). This makes the Unity package available via Git and
   can trigger [OpenUPM](https://openupm.com/packages/com.licenseseat.sdk/)
   publication. Confirm the registry version before recommending it.

   ```
   https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity#v0.7.0
   ```

3. Publish the GitHub release. The Release workflow builds, tests and attaches
   the NuGet package and symbols. This event does not publish to NuGet.org.
4. If this version is already on NuGet.org, skip the NuGet dispatch. Otherwise,
   manually run **Release** from the matching `v0.7.0` tag with `version` set to
   `0.7.0` and `publish_to_nuget` enabled.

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

MIT - see [LICENSE.txt](https://github.com/licenseseat/licenseseat-csharp/blob/main/LICENSE.txt)
