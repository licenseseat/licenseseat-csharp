# Installation Guide

The released Unity package is `v0.6.0`. NuGet releases for .NET ship separately.
Keep Unity pinned to the reviewed Unity release.

## Requirements

- **Unity Version**: 2021.3 LTS or newer (recommended: 2022.3 LTS or Unity 6)
- **Scripting Backend**: Mono or IL2CPP
- **API Compatibility Level**: .NET Standard 2.1

## Installation Methods

### Method 1: Git URL (Recommended)

The simplest way to install the SDK is via Git URL in the Unity Package Manager.

1. Open **Window > Package Manager**
2. Click the **+** button in the top-left corner
3. Select **Add package from git URL...**
4. Enter the following URL:

```
https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity#v0.6.0
```

5. Click **Add**

The tag suffix pins the reviewed release. Keep it when copying the URL.

### Method 2: manifest.json

Add the package directly to your `Packages/manifest.json` file:

```json
{
  "dependencies": {
    "com.licenseseat.sdk": "https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity#v0.6.0"
  }
}
```

### Method 3: OpenUPM

Merge the scoped registry and pinned dependency into `Packages/manifest.json`.

```json
{
  "scopedRegistries": [
    {
      "name": "OpenUPM",
      "url": "https://package.openupm.com",
      "scopes": ["com.licenseseat"]
    }
  ],
  "dependencies": {
    "com.licenseseat.sdk": "0.6.0"
  }
}
```

### Method 4: Local Development

For local development or testing:

1. Clone the repository:
   ```bash
   git clone https://github.com/licenseseat/licenseseat-csharp.git
   ```

2. In Unity Package Manager, click **+** > **Add package from disk...**

3. Navigate to `licenseseat-csharp/src/LicenseSeat.Unity/package.json`

## Verifying Installation

After installation:

1. Check **Window > Package Manager** - you should see "LicenseSeat SDK"
2. Check **Edit > Project Settings > LicenseSeat** - settings panel should appear
3. Check **Window > LicenseSeat > Settings** - editor window should open

## Post-Installation Setup

1. **Create Settings Asset**
   - Right-click in Project window
   - Select **Create > LicenseSeat > Settings**
   - Configure your restricted SDK API key and product slug
   - Grant `licenses:activate` and `licenses:validate`. Include `licenses:heartbeat`
     for the default timer, `licenses:deactivate` for seat release and
     `licenses:offline_token` for signed tokens. Keep secret keys out of settings.

2. **Add to Scene**
   - Create an empty GameObject
   - Add the `LicenseSeatManager` component
   - Assign your Settings asset

See the [Quick Start Guide](quickstart.md) for next steps.

## Updating the SDK

Review the Unity release notes and test your target player before changing
the pin in `Packages/manifest.json`. A NuGet version alone cannot identify
a published Unity package.

## Uninstalling

1. Open **Window > Package Manager**
2. Select "LicenseSeat SDK"
3. Click **Remove**

Or remove the entry from `Packages/manifest.json`.

## Troubleshooting Installation

### "Could not resolve package"

- Ensure you have Git installed and accessible from command line
- Check your internet connection
- Verify the repository URL is correct

### "Compilation errors after install"

- Check Unity version compatibility (2021.3+)
- Set API Compatibility Level to .NET Standard 2.1
- Verify `Runtime/Plugins/DEPENDENCIES.sha256` before diagnosing or replacing
  any bundled managed assembly
- Try **Assets > Reimport All**

### Package doesn't appear in Package Manager

- Close and reopen Unity
- Delete the `Library/PackageCache` folder and let Unity reimport

See [Troubleshooting](troubleshooting.md) for more solutions.
