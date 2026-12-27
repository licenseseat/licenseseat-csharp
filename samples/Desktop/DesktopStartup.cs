using System;
using System.Threading;
using System.Threading.Tasks;
using LicenseSeat;

namespace LicenseSeatDesktopSample;

internal static class DesktopStartup
{
    internal static async Task<ValidationResult?> ValidateAsync(LicenseSeatClient client, Func<string> readLicenseKey)
    {
        // Either activation or validation can start a background token request.
        // Subscribe first so a fast response is never missed.
        TaskCompletionSource<bool>? offlineSetup = null;
        using var fetching = client.Events.On(LicenseSeatEvents.OfflineLicenseFetching, _ =>
            offlineSetup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        using var ready = client.Events.On(LicenseSeatEvents.OfflineLicenseReady, _ => offlineSetup?.TrySetResult(true));
        using var failed = client.Events.On(LicenseSeatEvents.OfflineLicenseFetchError, _ => offlineSetup?.TrySetResult(false));

        var license = client.GetCurrentLicense();
        if (license == null)
        {
            var entered = readLicenseKey();
            if (string.IsNullOrWhiteSpace(entered))
            {
                return null;
            }
            license = await client.ActivateAsync(entered).ConfigureAwait(false);
        }

        // A restored activation is pending. Only validation can grant access.
        var result = await client.ValidateAsync(license.Key).ConfigureAwait(false);
        var setup = offlineSetup;
        if (result.Valid && setup != null)
        {
            // A timeout ends this wait. Dispose the timer as soon as setup finishes.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var registration = timeout.Token.Register(() => setup.TrySetResult(false));
            if (!await setup.Task.ConfigureAwait(false))
            {
                Console.WriteLine("Offline setup did not finish. Retry online before relying on an offline restart.");
            }
        }

        return result;
    }
}
