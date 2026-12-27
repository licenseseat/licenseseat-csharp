# LicenseSeat desktop sample

This console app targets .NET 9 and .NET Framework 4.8. Build it from the
repository root with `dotnet build samples/Desktop -c Release`. Use a test
product and a publishable key scoped to that product. Running a configured
sample contacts LicenseSeat and can consume a seat. Grant `licenses:activate`,
`licenses:validate` and `licenses:heartbeat` for the default timer. Add
`licenses:offline_token` for offline setup and `licenses:deactivate` for release.

1. Supply `LICENSESEAT_PUBLISHABLE_KEY` and `LICENSESEAT_PRODUCT` in the
   local environment. For version-gated plans set `LICENSESEAT_SOFTWARE_VERSION`
   to the version of the desktop app.
2. For offline use, also supply `LICENSESEAT_SIGNING_KEY_ID` and
   `LICENSESEAT_SIGNING_PUBLIC_KEY` from your product's public signing key.
   The sample limits network-only fallback to seven days. The signed expiry
   and license expiry can shorten that period.
3. Run `dotnet run --project samples/Desktop -c Release -f net9.0`.
   On Windows you can select `-f net48`. Enter the license once at the
   hidden prompt. Keep keys out of terminal history and logs.
4. Relaunch. The sample reads the per-user activation and validates it.
   A stored key alone never unlocks features. A previously acquired, current
   signed token and the same public key are required for an offline restart.
5. To release this installation's seat, run the same command with
   `-- --deactivate` and confirm interactively. Ordinary exits preserve the seat.

The sample uses a local file store. Protect that directory as sensitive
application data. For shipping software, pin trusted public keys in the app
and integrate your own activation UI and operating-system protected storage.
