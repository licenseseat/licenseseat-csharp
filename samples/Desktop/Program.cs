using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using LicenseSeat;

namespace LicenseSeatDesktopSample;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        bool release = args.Length == 1 && args[0] == "--deactivate";
        if (!release && args.Length != 0)
        {
            Console.WriteLine("Run with no arguments to restore or activate. Use --deactivate to release a seat.");
            return args.Length == 1 && args[0] == "--help" ? 0 : 2;
        }

        string? key = Environment.GetEnvironmentVariable("LICENSESEAT_PUBLISHABLE_KEY");
        string? product = Environment.GetEnvironmentVariable("LICENSESEAT_PRODUCT");
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(product))
        {
            Console.Error.WriteLine("Configure LICENSESEAT_PUBLISHABLE_KEY and LICENSESEAT_PRODUCT first.");
            return 2;
        }

        try
        {
            var options = new LicenseSeatClientOptions
            {
                ApiKey = key,
                ProductSlug = product,
                LicenseStore = FileLicenseStore.ForApplication("LicenseSeatDesktopSample"),
                StoragePrefix = product + "_",
                AutoInitialize = false, // Await a single startup check below.
                TelemetryEnabled = false,
                SoftwareVersion = Environment.GetEnvironmentVariable("LICENSESEAT_SOFTWARE_VERSION")
            };

            string? kid = Environment.GetEnvironmentVariable("LICENSESEAT_SIGNING_KEY_ID");
            string? publicKey = Environment.GetEnvironmentVariable("LICENSESEAT_SIGNING_PUBLIC_KEY");
            if (kid != null || publicKey != null)
            {
                if (string.IsNullOrEmpty(kid) || string.IsNullOrEmpty(publicKey))
                {
                    Console.Error.WriteLine("Configure both the signing key ID and the public key for offline access.");
                    return 2;
                }

                options.SigningKeyId = kid;
                options.SigningPublicKey = publicKey;
                options.OfflineFallbackMode = OfflineFallbackMode.NetworkOnly;
                options.MaxOfflineDays = 7;
            }

            using var client = new LicenseSeatClient(options);
            var license = client.GetCurrentLicense();
            if (release)
            {
                if (license == null)
                {
                    Console.WriteLine("There is no stored activation to release.");
                    return 0;
                }

                Console.Write("Release this installation's seat? Type RELEASE to confirm: ");
                if (Console.IsInputRedirected || Console.ReadLine() != "RELEASE")
                {
                    return 2;
                }
                await client.DeactivateAsync().ConfigureAwait(false);
                Console.WriteLine("Seat released.");
                return 0;
            }

            if (license == null)
            {
                var entered = ReadLicenseKey();
                if (string.IsNullOrEmpty(entered))
                {
                    Console.Error.WriteLine("No license entered.");
                    return 2;
                }
                license = await client.ActivateAsync(entered).ConfigureAwait(false);
            }

            // A hydrated activation is pending. Only validation can grant access.
            var result = await client.ValidateAsync(license.Key).ConfigureAwait(false);
            if (!result.Valid || !client.GetStatus().IsValid)
            {
                Console.WriteLine(result.Code == "version_not_entitled"
                    ? "This release is outside the license's supported version range."
                    : "License validation failed. Access is disabled.");
                return 1;
            }

            Console.WriteLine(result.Offline ? "Verified offline." : "Validated online.");
            Console.WriteLine(client.HasEntitlement("premium") ? "Premium enabled." : "Standard access.");
            // Exiting leaves the activation in place for the next launch.
            return 0;
        }
        catch (ApiException ex) when (ex.Code == "seat_limit_exceeded")
        {
            Console.Error.WriteLine("All seats are in use. Release a seat on the old installation first.");
        }
        catch (LicenseSeatException)
        {
            Console.Error.WriteLine("Licensing failed. Check connectivity, configuration and license status.");
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                   ex is ArgumentException || ex is InvalidOperationException)
        {
            Console.Error.WriteLine("Check the sample configuration and access to local application data.");
        }
        return 1;
    }

    private static string ReadLicenseKey()
    {
        if (Console.IsInputRedirected)
        {
            return string.Empty;
        }
        Console.Write("Enter license key (hidden): ");
        var buffer = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter || key.Key == ConsoleKey.Escape)
            {
                Console.WriteLine();
                return key.Key == ConsoleKey.Enter ? buffer.ToString() : string.Empty;
            }
            if (key.Key == ConsoleKey.Backspace && buffer.Length > 0)
            {
                buffer.Length--;
            }
            else if (!char.IsControl(key.KeyChar) && buffer.Length < 512)
            {
                buffer.Append(key.KeyChar);
            }
        }
    }
}
