# LicenseSeat C# SDK

[![CI](https://github.com/licenseseat/licenseseat-csharp/actions/workflows/ci.yml/badge.svg)](https://github.com/licenseseat/licenseseat-csharp/actions/workflows/ci.yml)
[![NuGet](https://img.shields.io/nuget/v/LicenseSeat.svg)](https://www.nuget.org/packages/LicenseSeat/)
[![OpenUPM](https://img.shields.io/npm/v/com.licenseseat.sdk?label=openupm&registry_uri=https://package.openupm.com)](https://openupm.com/packages/com.licenseseat.sdk/)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](https://opensource.org/licenses/MIT)

Use [LicenseSeat 0.7.1 on NuGet](https://www.nuget.org/packages/LicenseSeat/0.7.1)
for .NET and Godot 4 .NET. Unity ships separately. Install the
[Unity package at v0.6.0](#unity) through Unity Package Manager.

## Quick Start

Install the .NET package in your application project.

```bash
dotnet add package LicenseSeat --version 0.7.1
```

Use a publishable key scoped to your product. Grant `licenses:activate` and
`licenses:validate` for the example below. Add `licenses:deactivate` to release
a seat, `licenses:heartbeat` for heartbeats and `licenses:offline_token` for
signed tokens. A validation-only key cannot activate an installation.

Client builds can be inspected. Keep administrator and server keys out of
your app. Keep end-user license keys out of URLs, logs, crash reports,
analytics and API responses.

Keep one client alive for the desktop session. On startup, check for a saved
installation before asking for a key. Call `CheckPremiumAsync(client)` first.
If there is no saved license, let the user enter their key and explicitly
choose **Activate**. Only that action should supply `submittedKey`.

```csharp
using System;
using System.Threading.Tasks;
using LicenseSeat;

public static class DesktopLicensing
{
    public static LicenseSeatClientOptions Options(string publishableKey, string productSlug)
    {
        return new LicenseSeatClientOptions(publishableKey, productSlug)
        {
            LicenseStore = FileLicenseStore.ForApplication("YourApp"),
            SoftwareVersion = "2.1.0",
            TelemetryEnabled = false,
            AutoInitialize = false,
            AutoValidateInterval = TimeSpan.Zero,
            HeartbeatInterval = TimeSpan.Zero
        };
    }

    public static async Task<bool> CheckPremiumAsync(
        LicenseSeatClient client, string? submittedKey = null)
    {
        var license = client.GetCurrentLicense();
        if (license == null)
        {
            if (submittedKey == null || string.IsNullOrWhiteSpace(submittedKey)) return false;
            license = await client.ActivateAsync(submittedKey);
        }

        var result = await client.ValidateAsync(license.Key);
        return result.Valid && client.HasEntitlement("premium");
    }
}
```

Create the client in your application's startup scope. Replace `YourApp`
with a stable folder name, `2.1.0` with the version you ship and `premium`
with your entitlement key.

```csharp
using LicenseSeat;

var options = DesktopLicensing.Options("your-publishable-key", "your-product");
using var client = new LicenseSeatClient(options);
var premiumEnabled = await DesktopLicensing.CheckPremiumAsync(client);
// Keep this scope alive while the app runs.
```

A restored license starts as `Pending`. Activation can also provide
optimistic entitlements. Await validation before enabling features. A
`false` result can mean a refusal or a missing entitlement. On an exception,
keep access off and investigate the cause before retrying. Never activate
automatically after a refusal, timeout or storage error.

This example turns off background startup validation and both session
timers. Recheck during long sessions and on resume. The default configuration
starts background checks for a saved installation on initialization and for
a new one after activation. Dispose the client on ordinary exit. This keeps
the seat installed.

The [desktop sample](https://github.com/licenseseat/licenseseat-csharp/tree/main/samples/Desktop)
targets .NET 10 and .NET Framework 4.8. The .NET 9 SDK can still build
the sample for .NET 9 and .NET Framework 4.8. It covers hidden input,
startup, validation, entitlements, signed offline access and explicit deactivation.

On Linux, `FileLicenseStore.ForApplication` follows the runtime's local data
directory (`$XDG_DATA_HOME` or `~/.local/share`). On a first install, .NET 7+
can resolve a missing directory under an existing private home (mode `0700`).
The first write creates the directories. If the runtime cannot verify that
location, the factory throws `InvalidOperationException`. Provision a private
local data directory or pass an approved absolute path to `new FileLicenseStore(path)`.
Keep license files out of shared or temporary directories.

## Features

Activate and release a device, validate its license, check entitlements,
verify signed offline tokens and react to license changes. Background
validation, heartbeats, telemetry and ASP.NET Core DI are configurable.

## Platform Support

| Platform                               | Package | Install                                          |
| -------------------------------------- | ------- | ------------------------------------------------ |
| **.NET** (Console, ASP.NET, WPF, MAUI) | NuGet   | `dotnet add package LicenseSeat --version 0.7.1` |
| **Godot 4**                            | NuGet   | `dotnet add package LicenseSeat --version 0.7.1` |
| **Unity**                              | UPM     | [See Unity section](#unity)                      |

## Installation

### NuGet (.NET, Godot)

Use the [quickstart](#quick-start) command. The package targets .NET Standard
2.0. Examples use C# 9 or newer. Short snippets assume `using System;` and
`using LicenseSeat;`. CI runs tests on .NET 9 (Linux, macOS and Windows) and
.NET Framework 4.8 (Windows). Enable `AutoGenerateBindingRedirects` in your
.NET Framework executable to resolve transitive dependencies.

### Unity

Use Unity 2021.3 or newer with the .NET Standard 2.1 API profile. Choose
**Window > Package Manager > + > Add package from git URL** and paste
this URL for the released [Unity v0.6.0](https://github.com/licenseseat/licenseseat-csharp/releases/tag/v0.6.0).

```
https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity#v0.6.0
```

Alternatively, merge the dependency into `Packages/manifest.json`.

```json
{
  "dependencies": {
    "com.licenseseat.sdk": "https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity#v0.6.0"
  }
}
```

If your project already uses [OpenUPM](https://openupm.com/packages/com.licenseseat.sdk/),
pin `"com.licenseseat.sdk": "0.6.0"` instead. Install only one copy. Keep the
NuGet assembly out of Unity projects.

Unity 0.6.0 does not expose `SoftwareVersion`. It treats any deactivation
404 or 410 as success, including unrelated lookup errors. Verify removal
on the server before promising a free seat. Test the actual Unity Editor,
player and IL2CPP configurations you ship.

## Usage Examples

### Basic Client

With `AutoInitialize = false`, call `ValidateAsync` for a saved license as
shown above. For background startup checks, leave `AutoInitialize` enabled
or subscribe first and then call `Initialize()` once on a manually configured
client. Initialization can start a background validation.

Call `await client.DeactivateAsync()` only when the user explicitly releases a
seat. An ordinary exit or `PurgeCachedLicense()` cannot release a server seat.
For a two-device plan, configure a seat limit of two on the server. Activate
the same issued key on each PC with separate installation identities and
private stores. To replace one PC, confirm its removal before activating
the replacement. If the old PC is unavailable, use an authorized remote
management or support flow. Leave the other PC connected.

In the NuGet package, HTTP 404 with `activation_not_found` on deactivation
confirms the requested activation is already gone. Older servers require
both `not_found` and the exact message `Activation not found.` (including
the period). Other 404s raise `ApiException` and leave the session intact.
Treat a conflicting reply or connection failure as unconfirmed.

### Static API (Singleton)

For one shared desktop session, configure the singleton once using the same
options. `Configure` returns the client, so the startup check stays the same.

```csharp
using Seats = LicenseSeat.LicenseSeat;

var options = DesktopLicensing.Options("your-publishable-key", "your-product");
var client = Seats.Configure(options);
try
{
    var premiumEnabled = await DesktopLicensing.CheckPremiumAsync(client);
    // Run the app here. Seats.GetStatus() reads this client's status.
}
finally
{
    Seats.Shutdown();
}
```

### ASP.NET Core Dependency Injection

`AddLicenseSeatClient` registers one singleton `ILicenseSeatClient`. Use
this for a license belonging to the deployed service itself. Sharing this
mutable client across unrelated customer licenses can mix their state.
Keep activation and management behind authorized server operations.

```csharp
using LicenseSeat;

// Program.cs
builder.Services.AddLicenseSeatClient(options =>
{
    options.ApiKey = "your-publishable-key";
    options.ProductSlug = "your-product";
    options.SoftwareVersion = "2.1.0";
    options.AutoValidateInterval = TimeSpan.FromMinutes(30);
});
```

For an authorized operator, expose only the current status of the configured
installation. Configure the authorization policy in your application.

```csharp
using LicenseSeat;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

[Authorize(Policy = "LicenseOperators")]
public class LicenseController : ControllerBase
{
    private readonly ILicenseSeatClient _client;

    public LicenseController(ILicenseSeatClient client) => _client = client;

    [HttpGet("license/status")]
    public IActionResult GetStatus() => Ok(new { _client.GetStatus().StatusType });
}
```

### Event Handling

Subscribe before the operation. Keep the subscriptions alive for the
session and dispose them when the UI closes. Events can arrive on a
background thread. Marshal UI changes to the main thread.

```csharp
using var activated = client.Events.On(LicenseSeatEvents.ActivationSuccess, _ =>
    Console.WriteLine("Activated. Waiting for validation."));
using var validated = client.Events.On(LicenseSeatEvents.ValidationSuccess, _ =>
    Console.WriteLine("Validated online."));
using var refused = client.Events.On(LicenseSeatEvents.ValidationFailed, _ =>
    Console.WriteLine("Validation refused."));
using var released = client.Events.On(LicenseSeatEvents.DeactivationSuccess, _ =>
    Console.WriteLine("Local activation cleared."));
```

`ValidationError` can precede an offline attempt. Use the final validation
result to grant access. `ValidationOfflineSuccess` and `ValidationOfflineFailed`
report the outcome of that attempt. Keep event data out of logs.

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
            SoftwareVersion = "2.1.0", // Replace with your app version.
            AutoInitialize = false,
            HeartbeatInterval = TimeSpan.Zero,
            AutoValidateInterval = TimeSpan.Zero,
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

On first use, call `DesktopLicensing.CheckPremiumAsync(client, submittedKey)`
with the configured offline client. Activation schedules a background token
download. Successful online validation can renew a missing or aging token.
The periodic refresh interval (`OfflineLicenseRefreshInterval`) defaults to
72 hours. Recheck the license and feature during long sessions.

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

**Device fingerprint.** With a readable store, the default fingerprint can
be reused across OS updates on the same machine and user account. Keep your
own `DeviceId` stable if you set one. If the stored device record exists but
cannot be read, `ActivateAsync` can throw `device_identity_unavailable`.
Restore access and retry. Never copy a store to a different machine.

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

Use the Godot 4 .NET edition with the NuGet package. Include the
`DesktopLicensing` helper from the quickstart. Await `CheckPremiumAsync()`
on startup and supply a key only on explicit activation.

```csharp
using System.Threading.Tasks;
using Godot;
using LicenseSeat;

public partial class LicenseManager : Node
{
    private LicenseSeatClient? _client;

    public override void _Ready()
    {
        var options = DesktopLicensing.Options("your-publishable-key", "your-product");
        _client = new LicenseSeatClient(options);
    }

    public Task<bool> CheckPremiumAsync(string? submittedKey = null)
    {
        return _client == null
            ? Task.FromResult(false)
            : DesktopLicensing.CheckPremiumAsync(_client, submittedKey);
    }

    public override void _ExitTree()
    {
        _client?.Dispose();
        _client = null;
    }
}
```

### Unity game integration

Use the [Unity installation instructions](#unity) above and the
[Unity guide](https://licenseseat.com/docs/sdks-csharp/#unity). The manager
exposes `ActivateCoroutine` and `ValidateCoroutine`. Check validation before
enabling entitlements. Its default state lasts only for the current process.

## Configuration

| Option                 | Default                            | Description                                   |
| ---------------------- | ---------------------------------- | --------------------------------------------- |
| `ApiKey`               | --                                 | Your LicenseSeat API key **(required)**       |
| `ProductSlug`          | --                                 | Your product identifier **(required)**        |
| `ApiBaseUrl`           | `https://licenseseat.com/api/v1`   | API endpoint                                  |
| `AutoInitialize`       | `true`                             | Initialize saved activation on construction  |
| `AutoValidateInterval` | 1 hour                             | Background validation interval (0 = disabled) |
| `NetworkRecheckInterval` | 30 seconds | Retry a disconnected installation with automatic validation or, if only heartbeat is enabled, a heartbeat. No polling if both are disabled. |
| `HeartbeatInterval`    | 5 minutes                          | Background heartbeat interval (0 = disabled)  |
| `TelemetryEnabled`     | `true`                             | Send device telemetry with API requests       |
| `SoftwareVersion`      | `null`                             | Explicit version for licensing, independent of telemetry |
| `AppVersion`           | auto-detected                      | Your app version for telemetry                |
| `AppBuild`             | auto-detected                      | Your app build identifier for telemetry       |
| `MaxRetries`           | 3                                  | Retries for eligible requests            |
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
| `TestAuthAsync()` | Test API authentication and the `licenses:validate` permission |

All async methods also have synchronous wrappers (`Activate`, `Validate`, `Deactivate`, `Heartbeat`, `TestAuth`) for environments that don't support async.

### ValidationResult Properties

| Property | Type | Description |
|----------|------|-------------|
| `Valid` | `bool` | Whether the license is valid |
| `Code` | `string?` | Error code if invalid |
| `Message` | `string?` | Error message if invalid |
| `Offline` | `bool` | An offline check was attempted. Check `Valid` for its outcome |
| `License` | `License?` | Can be null on offline success |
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

Call this from the activation UI with the key the user submitted and
the client from the quickstart.

```csharp
try
{
    var premiumEnabled = await DesktopLicensing.CheckPremiumAsync(client, submittedKey);
}
catch (ApiException ex) when (ex.Code == "license_not_found")
{
    Console.WriteLine("License key not found");
}
catch (ApiException ex) when (ex.Code == "seat_limit_exceeded")
{
    Console.WriteLine("All seats for this license are in use.");
}
catch (ApiException ex) when (ex.Code == "organization_limit_reached")
{
    Console.WriteLine("Please contact the software publisher to activate this device.");
}
catch (ApiException ex)
{
    Console.WriteLine($"Licensing request failed (HTTP {ex.StatusCode}).");
}
```

Also handle a `false` result without an exception. Distinguish cancellation,
configuration and local storage errors in your application. Retry transient
checks with backoff. Avoid blind activation retries after an uncertain result.

### Common Error Codes

- `not_found` or `license_not_found` during activation requires checking
  product scope, purchase environment and license issuance.
- `not_started` on validation means the key is waiting for its first online activation. Keep access off until activation succeeds.
- `expired`, `revoked`, `suspended` and `not_active` deny access.
- `seat_limit_exceeded` means all seats for this license are currently in use.
- `organization_limit_reached` means the publisher cannot
  accept a new activation. Read `ApiException.Code` on HTTP 422 and keep
  working devices connected.
- `device_not_activated` means the fingerprint lacks an activation.
- `version_not_entitled` can arrive as `Valid == false` on HTTP 200.
- `product_mismatch` means the license belongs to another product.
- `parameter_missing` calls for checking the required fields in the request.
- `rate_limit_exceeded` means HTTP 429. Wait for the interval in `Retry-After`.
- For `unauthorized`, `missing_token`, `invalid_token`, `expired_key` or `revoked_key`, check the configured credential and environment.
- For HTTP 403 `missing_scope`, check the permission required for this operation.

## Heartbeat

Automatic heartbeats use a separate timer. After activation or initialization
with a saved license, the default interval is five minutes. The quickstart
disables this timer. Set `HeartbeatInterval` before creating the client.
Auto-validation and heartbeats are independent. If both intervals are zero,
neither automatic check runs.

```csharp
var options = DesktopLicensing.Options("your-publishable-key", "your-product");
options.HeartbeatInterval = TimeSpan.FromMinutes(5);
options.AutoInitialize = true;
using var client = new LicenseSeatClient(options);
```

With `licenses:heartbeat`, you can also send a heartbeat for the installed
license manually. Observe `HeartbeatSuccess` or `HeartbeatError` as needed.

```csharp
using var acknowledged = client.Events.On(LicenseSeatEvents.HeartbeatSuccess, _ =>
    Console.WriteLine("Heartbeat acknowledged."));
using var failed = client.Events.On(LicenseSeatEvents.HeartbeatError, _ =>
    Console.WriteLine("Heartbeat failed."));
await client.HeartbeatAsync();
```

## Telemetry & Privacy

Optional telemetry is enabled by default on supported requests. It can include these fields when available.

| Field             | Example                        | Description                              |
| ----------------- | ------------------------------ | ---------------------------------------- |
| `sdk_name`        | `csharp`                       | SDK identifier (always "csharp")         |
| `sdk_version`     | `0.7.1`                        | SDK version                              |
| `os_name`         | `Windows`                      | Operating system (Windows, macOS, Linux) |
| `os_version`      | `10.0.22631.0`                 | Operating system version                 |
| `platform`        | `native`                       | Runtime platform (`native` or `unity`)   |
| `device_type`     | `desktop`                      | Device type (desktop, server, mobile)    |
| `device_model`    | `DESKTOP-ABC123`               | Machine name (nullable)                  |
| `architecture`    | `x64`                          | CPU architecture (x64, arm64, etc.)      |
| `cpu_cores`       | `8`                            | Number of processor cores                |
| `memory_gb`       | `16`                           | Whole GiB available to the runtime                |
| `locale`          | `en-US`                        | Current culture                          |
| `language`        | `en`                           | Two-letter ISO language code             |
| `timezone`        | `America/New_York`             | Local timezone ID, IANA when supported                 |
| `runtime_version` | `.NET 8.0.0`                   | .NET runtime description                 |
| `app_version`     | `1.2.0`                        | Your app version (nullable)              |
| `app_build`       | `42`                           | Your app build (nullable)                |

Some fields can be identifying, including the machine name. Review the
data your app sends. Use `AppVersion` and `AppBuild` for telemetry or allow
the SDK to read entry assembly metadata when available.

```csharp
var options = new LicenseSeatClientOptions("your-publishable-key", "your-product")
{
    SoftwareVersion = "2.1.0",
    TelemetryEnabled = false
};
```

Disabling telemetry omits the optional telemetry payload. Required license
and device identifiers still travel with the request. The server sees the
source IP. `SoftwareVersion` (1–64 visible ASCII characters) is sent separately
as `software_version` on activation, validation, heartbeat and offline-token
requests. The `updates` entitlement can expose an inclusive `MinimumVersion`
and exclusive `BelowVersion`. For a fresh decision on a new build, validate
that version online.

## Documentation

Read the [API documentation](https://licenseseat.com/docs).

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

The optional stress tests contact the live API and can allocate and release
seats. Use a dedicated test product, revocable client key and test license.

**Test coverage**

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

Supply `LICENSESEAT_API_KEY`, `LICENSESEAT_PRODUCT_SLUG` and
`LICENSESEAT_LICENSE_KEY` through your local secret manager. Keep values
out of shell history. Run `dotnet run --project tests/StressTest` only
when ready for live operations. The tool can print product, device, plan,
entitlement and timing metadata.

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
   heading such as `## [0.7.1]` in `src/LicenseSeat.Unity/CHANGELOG.md`.
   Keep the shared `LicenseSeatClient.SdkVersion` and the NuGet installation
   command in sync. Keep the Unity installation pin on the published tag
   until its own release is qualified.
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

1. Select the fully checked commit on `origin/main`. For version `0.7.1`,
   create the immutable Git tag `nuget/0_7_1` on that exact commit. Use
   underscores between the three numbers. Keep the tag free of dots and
   prerelease suffixes. Never move or reuse it. Do not create a GitHub release
   or push a combined `vX.Y.Z` tag for this step.
2. Run the **Release** workflow manually (`workflow_dispatch`) on the marker
   with publication disabled. For example, run this from the repository.

   ```bash
   gh workflow run release.yml --ref nuget/0_7_1 -f version=0.7.1 -f publish_to_nuget=false
   ```

3. Check that the run used the intended commit and passed all checks. Dispatch
   again with publication enabled and review the `nuget-publish` approval.

   ```bash
   gh workflow run release.yml --ref nuget/0_7_1 -f version=0.7.1 -f publish_to_nuget=true
   ```

   The publishing run builds and validates its own package and symbols. It
   checks the marker, workflow commit and `origin/main` history again before
   NuGet login. A branch run can only validate a build. Confirm the published
   version on NuGet.org. Unity still requires the checks below.

#### Combined release with Unity

1. Run real Unity Editor, player and IL2CPP builds for every supported target
   on the qualified commit. The static compatibility harness cannot replace
   these checks.
2. Only after those checks pass, push the matching immutable `vX.Y.Z` tag.
   This makes the Unity package available via Git and can trigger
   [OpenUPM](https://openupm.com/packages/com.licenseseat.sdk/) publication.
   Confirm the registry version before recommending it.
3. Publish the GitHub release. The Release workflow builds, tests and attaches
   the NuGet package and symbols. This event does not publish to NuGet.org.
4. If this version is already on NuGet.org, skip the NuGet dispatch. Otherwise,
   manually run **Release** from the matching combined tag with `version` set
   to the tag's version without the `v` prefix and `publish_to_nuget` enabled.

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
