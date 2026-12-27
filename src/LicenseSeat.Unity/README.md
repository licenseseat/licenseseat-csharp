# LicenseSeat Unity SDK

Managed C# licensing SDK for Unity. It provides license activation, validation,
entitlement checks, and signed offline fallback through UnityWebRequest.

## Compatibility and security notes

- Targets Unity 2021.3 or newer with the .NET Standard 2.1 API profile.
- Contains no native libraries. Its pinned managed JSON and cryptography
  dependencies are bundled in `Runtime/Plugins`; their versions, source,
  notices, and SHA-256 hashes are recorded alongside the binaries.
- Includes linker preservation metadata for Mono and IL2CPP. Every release must
  still be qualified in real Unity Editor and player builds for each supported
  platform and scripting backend.
- Shipped settings are inspectable. Use a publishable client key with
  `licenses:activate` and `licenses:validate`. Add `licenses:heartbeat` for
  the default heartbeat timer, `licenses:deactivate` to release seats and
  `licenses:offline_token` for signed tokens. Keep administrator and server
  keys out of the player.
- Keep license keys out of logs, analytics, crash reports and PlayerPrefs.
  The default manager holds state in memory. An offline restart needs a
  persistent `ILicenseStore`, a matching pinned signing key and ID and a
  bounded offline policy on a separately configured client.

## Installation

Install the published [Unity v0.6.0](https://github.com/licenseseat/licenseseat-csharp/releases/tag/v0.6.0).
This repository also contains newer shared source for the separate NuGet
package. Unity 0.6.0 does not expose `SoftwareVersion`. Merge this entry
into `Packages/manifest.json`.

```json
{
  "dependencies": {
    "com.licenseseat.sdk": "https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity#v0.6.0"
  }
}
```

Or select **Window > Package Manager > + > Add package from git URL** and enter
the same URL. For projects that already use the OpenUPM registry,
pin `"com.licenseseat.sdk": "0.6.0"` instead.

## Quick start

1. Select **Create > LicenseSeat > Settings** in the Project window.
2. Configure the restricted SDK credential and product slug.
3. Add `LicenseSeatManager` to a GameObject and assign the settings asset.
4. Follow the [quick start](Documentation~/quickstart.md) to activate after
   explicit key submission, validate and check the entitlement.

## Releasing a seat

Call `DeactivateAsync()` only when the user chooses to release the current
installation. Unity 0.6.0 treats any deactivation 404 or 410 as success,
including unrelated lookup failures. It also accepts 422 `not_found`.
Confirm removal on the server before telling a user a seat is available.
The newer NuGet package has different deactivation checks.

## Offline fallback

Offline authorization is fail-closed and accepts only a signed token bound to
the requested license, product, and device. It is attempted only for a genuine
transport failure; an HTTP response from the service—including 4xx, 5xx, and
408—remains authoritative.

Set `OfflineFallbackMode.NetworkOnly` and a positive `MaxOfflineDays` in
the settings asset. For a custom client, start with `settings.ToClientOptions()`
to retain the Unity transport. Set storage and trusted key options before
constructing the client. Require `result.Valid && result.Offline` when testing
a disconnected restart. `OfflineFallbackMode.Always` is a compatibility
alias for `NetworkOnly`.

## WebGL and CORS

The adapter uses UnityWebRequest and enforces HTTPS by default, bounded request
and response bodies, scoped authorization, strict media types, and no redirects.
WebGL additionally depends on the browser's CORS policy. Configure only the
origins and headers your application requires; do not enable credentialed
wildcard CORS.

## Core synchronization

The package contains copies of the core C# source under `Runtime/Core`. After a
core change, run:

```bash
./scripts/sync-unity-core.sh --replace-symlinks
./scripts/validate-unity-sync.sh
./scripts/validate-unity-package.sh
```

## Documentation

- [Installation guide](Documentation~/installation.md)
- [Quick start](Documentation~/quickstart.md)
- [Troubleshooting](Documentation~/troubleshooting.md)
- [Platform notes](Documentation~/platform-notes.md)

## License

LicenseSeat is distributed under the MIT License. Bundled dependency notices are
in `Runtime/Plugins/ThirdPartyNotices.md` and
`Runtime/Plugins/DOTNET-THIRD-PARTY-NOTICES.txt`.
