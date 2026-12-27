# Quick Start Guide

Get up and running with the LicenseSeat Unity SDK in minutes.

## Prerequisites

- LicenseSeat account with API credentials
- Unity 2021.3+ with the SDK installed (see [Installation](installation.md))

## Step 1: Create Settings Asset

1. In the Project window, right-click
2. Select **Create > LicenseSeat > Settings**
3. Name it `LicenseSeatSettings` (or your preference)
4. Select the created asset

## Step 2: Configure Settings

In the Inspector, configure:

| Setting | Description |
|---------|-------------|
| **API Key** | A publishable key with `licenses:activate`, `licenses:validate` and `licenses:heartbeat` for the default timer |
| **Product Slug** | Your product slug |
| **Base URL** | Leave default unless self-hosting |
| **Enable Debug Logging** | Show SDK logs in console |

## Step 3: Add Manager to Scene

1. Create an empty GameObject (name it "LicenseSeatManager")
2. Add Component: **LicenseSeat > LicenseSeat Manager**
3. Drag your Settings asset to the "Settings" field

## Step 4: Activate, validate and check access

Use the Unity 0.6.0 manager. After the user submits a key, call
`ActivateLicense`. Keep the feature disabled until validation succeeds.
Use `manager.GetCurrentLicense()` to look up an existing activation in
this session. Revalidate it with `manager.ValidateCoroutine(license.Key, ...)`
before using it again.

```csharp
using UnityEngine;
using LicenseSeat;

public class LicenseController : MonoBehaviour
{
    public void ActivateLicense(string licenseKey)
    {
        var manager = LicenseSeatManager.Instance;
        if (manager == null || !manager.IsInitialized) return;

        StartCoroutine(manager.ActivateCoroutine(licenseKey, (license, error) =>
        {
            if (error != null || license == null) return;

            StartCoroutine(manager.ValidateCoroutine(license.Key, (result, failure) =>
            {
                if (failure == null && result?.Valid == true && manager.HasEntitlement("premium"))
                {
                    // Enable the feature for this session.
                }
            }));
        }));
    }
}
```

Use your own entitlement key in place of `premium`. For seat release, add
`licenses:deactivate` and review the [Unity 0.6.0 behavior](../README.md#releasing-a-seat).
For signed offline fallback, add `licenses:offline_token`.

## Async/await

The core async API is available, but pass a cancellation token tied to the
owning object's lifetime and observe the returned `Task`. Avoid `async void`
except for a Unity event boundary, and never log license keys or credentials.

## Secret handling

The settings asset and all client code are inspectable in a shipped player.
Never embed an administrator/server credential. Do not store license keys in
PlayerPrefs or emit them through logs, analytics, or exception reporting.

## Testing in Editor

1. Open **Window > LicenseSeat > Settings**
2. Use a dedicated test product and license. These requests contact the API.
3. Click **Test Activate** to allocate a seat, then **Test Validate**.
4. Check the reported results and confirm the test activation on the server.

## Next Steps

- [Platform Notes](platform-notes.md) - Platform-specific configuration
- [Troubleshooting](troubleshooting.md) - Common issues and solutions
- Import the **BasicUsage** sample from Package Manager for a complete example

## Sample Code Structure

```
YourGame/
├── Scripts/
│   ├── LicenseManager.cs      # Your license handling code
│   └── MainMenu.cs            # UI that uses licensing
├── Resources/
│   └── LicenseSeatSettings.asset
└── Scenes/
    └── MainMenu.unity         # Contains LicenseSeatManager
```
