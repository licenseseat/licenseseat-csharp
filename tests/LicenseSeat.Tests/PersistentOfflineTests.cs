using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LicenseSeatDesktopSample;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace LicenseSeat.Tests;

/// <summary>
/// Issue #25: activations and signed offline tokens survive process and OS
/// restarts, the activated fingerprint stays authoritative across OS updates,
/// and nothing read back from storage grants authority on its own.
/// </summary>
public sealed class PersistentOfflineTests : IDisposable
{
    private const string LicenseKey = "TEST-KEY";
    private const string ProductSlug = "test-product";
    private const string KeyId = "offline-v1";
    private const string Configured = "device-123";

    private static readonly DeviceInputs BeforeUpdate = new DeviceInputs("GAMING-PC", "denis", "Microsoft Windows NT 10.0.19045.0");
    private static readonly DeviceInputs AfterUpdate = new DeviceInputs("GAMING-PC", "denis", "Microsoft Windows NT 10.0.22631.0");
    private static readonly DeviceInputs OtherMachine = new DeviceInputs("OTHER-PC", "mallory", "Microsoft Windows NT 10.0.19045.0");

    private static readonly JsonSerializerOptions TokenJsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = false,
        MaxDepth = SecurityValidation.MaxJsonDepth,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string _directory;
    private readonly Ed25519PrivateKeyParameters _privateKey;
    private readonly string _publicKey;

    public PersistentOfflineTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "licenseseat-tests", Guid.NewGuid().ToString("N"));
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var keyPair = generator.GenerateKeyPair();
        _privateKey = (Ed25519PrivateKeyParameters)keyPair.Private;
        _publicKey = Convert.ToBase64String(((Ed25519PublicKeyParameters)keyPair.Public).GetEncoded());
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static string Derived(DeviceInputs inputs) => DeviceIdentifier.FromInputs(inputs.MachineName, inputs.UserName, inputs.OsVersion);

    // ------------------------------------------------------------------
    // The customer scenario: activate online, restart offline.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ColdStart_OfflineAfterRestart_VerifiesPersistedTokenWithPinnedKey()
    {
        using (var first = CreateClient(new FakeServer(this), pinKey: true))
        {
            var ready = WaitFor(first, LicenseSeatEvents.OfflineLicenseReady);
            await first.ActivateAsync(LicenseKey);
            await ready;
        }

        using var second = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.Equal(LicenseStatusType.Pending, second.GetStatus().StatusType);
        Assert.False(second.GetCurrentLicense()!.IsActive);

        var result = await second.ValidateAsync(LicenseKey);

        Assert.True(result.Valid, result.Code);
        Assert.True(result.Offline);
        Assert.True(second.HasEntitlement("pro_feature"));
        Assert.Equal(LicenseStatusType.OfflineValid, second.GetStatus().StatusType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DesktopStartup_WaitsForOfflineSetupBeforeExit(bool restored)
    {
        if (restored)
        {
            var saved = new LicenseCache("licenseseat_", Store(), () => BeforeUpdate, Configured, null);
            saved.SetLicense(new License { Key = LicenseKey, DeviceId = Configured });
        }

        var server = new FakeServer(this) { HoldOfflineTokens = true };
        using (var online = CreateClient(server, pinKey: true))
        {
            var startup = DesktopStartup.ValidateAsync(online, () => LicenseKey);
            await server.OfflineTokenRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var exitedEarly = startup.IsCompleted;
            server.ReleaseOfflineTokens.SetResult(true);
            Assert.True((await startup)!.Valid);
            Assert.False(exitedEarly);
            Assert.Equal(restored ? 0 : 1, server.Posts.Count(url => url.EndsWith("/activate", StringComparison.Ordinal)));
        }

        using var offline = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await DesktopStartup.ValidateAsync(offline, () => throw new InvalidOperationException());
        Assert.True(result!.Valid);
        Assert.True(result.Offline);
        Assert.True(offline.HasEntitlement("pro_feature"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ColdStart_FailedOfflineTokenWrite_ReadyAppliesOnlyToCurrentClient(bool throwOnWrite)
    {
        var server = new FakeServer(this);
        var store = new FailedTokenWriteStore(Store(), throwOnWrite);
        using (var first = CreateClient(server, pinKey: true, store: store))
        {
            var ready = WaitFor(first, LicenseSeatEvents.OfflineLicenseReady);
            await first.ActivateAsync(LicenseKey);
            await ready;

            Assert.True(store.TokenWriteAttempted);
            Assert.True(first.GetCurrentLicense()!.IsActive);
            server.GoOffline();
            var current = await first.ValidateAsync(LicenseKey);
            Assert.True(current.Valid, current.Code);
            Assert.True(current.Offline);
            Assert.Null(current.License);
            Assert.NotEmpty(current.ActiveEntitlements!);
            Assert.True(first.HasEntitlement("pro_feature"));
        }

        // Reopen the same directory with a normal store. Only the activation survived.
        using var second = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.Equal(LicenseStatusType.Pending, second.GetStatus().StatusType);
        Assert.False(second.GetCurrentLicense()!.IsActive);
        var restarted = await second.ValidateAsync(LicenseKey);
        Assert.True(restarted.Offline);
        Assert.False(restarted.Valid);
        Assert.Equal("no_offline_license", restarted.Code);
        Assert.False(second.HasEntitlement("pro_feature"));
    }

    [Fact]
    public async Task ColdStart_AfterOsUpdate_DerivedFingerprintIsRestoredAndVerifiesOffline()
    {
        using (var first = CreateClient(new FakeServer(this), pinKey: true, configuredDeviceId: null, environment: BeforeUpdate))
        {
            var ready = WaitFor(first, LicenseSeatEvents.OfflineLicenseReady);
            await first.ActivateAsync(LicenseKey);
            await ready;
        }

        using var second = CreateClient(FakeServer.Unreachable(), pinKey: true, configuredDeviceId: null, environment: AfterUpdate);
        var result = await second.ValidateAsync(LicenseKey);

        Assert.True(result.Valid, result.Code);
        Assert.Equal(Derived(BeforeUpdate), second.GetCurrentLicense()!.DeviceId);
    }

    [Fact]
    public async Task ColdStart_WithoutPinnedKey_FailsClosedBecauseKeysAreNeverPersisted()
    {
        using (var first = CreateClient(new FakeServer(this), pinKey: false))
        {
            var ready = WaitFor(first, LicenseSeatEvents.OfflineLicenseReady);
            await first.ActivateAsync(LicenseKey);
            await ready;
        }

        Assert.DoesNotContain(Directory.GetFiles(_directory), path => File.ReadAllText(path).Contains(_publicKey, StringComparison.Ordinal));

        using var second = CreateClient(FakeServer.Unreachable(), pinKey: false);
        var result = await second.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("no_public_key", result.Code);
    }

    [Fact]
    public async Task ColdStart_RejectsAttackerSignedTokenPlantedInStorage()
    {
        Seed(SignToken(SignedBy.Attacker));

        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("signature_invalid", result.Code);
    }

    [Fact]
    public async Task ColdStart_OutsideMaxOfflineDays_IsRejected()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Seed(SignToken(iat: now - (8 * 86400), exp: now + 86400));

        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true, maxOfflineDays: 7);
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("grace_period_expired", result.Code);
    }

    [Fact]
    public async Task ColdStart_TokenNeverOutlivesLicenseExpiry()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Seed(SignToken(iat: now - 7200, exp: now + 86400, licenseExpiresAt: now - 60));

        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("license_expired", result.Code);
    }

    [Fact]
    public async Task ColdStart_MalformedPersistedTokenFailsClosedWithoutThrowing()
    {
        Seed(SignToken());
        var path = Path.Combine(_directory, "licenseseat_offline_token.json");
        var original = File.ReadAllText(path);
        var malformed = original.Replace("\"entitlements\":[{", "\"entitlements\":[null,{", StringComparison.Ordinal);
        Assert.NotEqual(original, malformed);
        File.WriteAllText(path, malformed);

        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
    }

    // ------------------------------------------------------------------
    // Clock rollback.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ClockRollback_IsDetectedAcrossRestarts()
    {
        Seed(SignToken());
        new LicenseCache("licenseseat_", Store(), () => BeforeUpdate, Configured, null)
            .SetLastSeenTimestamp(DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds());

        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("clock_tamper", result.Code);
    }

    [Fact]
    public async Task DeletingTheRollbackFloor_DoesNotRestoreTheToken()
    {
        Seed(SignToken());
        File.Delete(Path.Combine(_directory, "licenseseat_last_seen.json"));

        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("no_offline_license", result.Code);
    }

    [Fact]
    public async Task SuccessfulOfflineVerification_PersistsTheRollbackFloor()
    {
        Seed(SignToken());
        using (var client = CreateClient(FakeServer.Unreachable(), pinKey: true))
        {
            Assert.True((await client.ValidateAsync(LicenseKey)).Valid);
        }

        var reloaded = new LicenseCache("licenseseat_", Store(), () => BeforeUpdate, Configured, null);
        Assert.InRange(
            reloaded.GetLastSeenTimestamp(),
            DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(),
            DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds());
    }

    // ------------------------------------------------------------------
    // Device binding.
    // ------------------------------------------------------------------

    [Fact]
    public async Task ColdStart_FolderCopiedToAnotherMachine_CarriesNoActivation()
    {
        SeedDerived(BeforeUpdate);

        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true, configuredDeviceId: null, environment: OtherMachine);

        Assert.Null(client.GetCurrentLicense());
        Assert.Equal(LicenseStatusType.Inactive, client.GetStatus().StatusType);
        Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
    }

    [Fact]
    public void ColdStart_RewrittenDeviceRecordCannotAdoptAnotherMachinesFingerprint()
    {
        // The attacker copies a genuine install's files and edits the device
        // record any way they like: the stored fingerprint must re-derive from
        // this machine's name and user, which needs a SHA-256 preimage.
        SeedDerived(BeforeUpdate);
        var path = Path.Combine(_directory, "licenseseat_device.json");
        foreach (var osVersion in new[] { OtherMachine.OsVersion, "anything", BeforeUpdate.OsVersion })
        {
            var record = JsonSerializer.Serialize(new { version = 1, fingerprint = Derived(BeforeUpdate), os_version = osVersion });
            File.WriteAllText(path, record);

            var cache = new LicenseCache("licenseseat_", Store(), () => OtherMachine, null, null);
            Assert.Null(cache.GetLicense());
            Assert.Null(cache.GetDeviceId());
        }
    }

    // ------------------------------------------------------------------
    // Revocation and session lifecycle.
    // ------------------------------------------------------------------

    [Fact]
    public async Task AuthoritativeOnlineRejection_DeletesThePersistedToken()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationBody = TestResponses.InvalidValidation(LicenseKey, ProductSlug) };

        using (var client = CreateClient(server, pinKey: true))
        {
            var result = await client.ValidateAsync(LicenseKey);
            Assert.False(result.Valid);
            Assert.False(result.Offline);
        }

        Assert.False(File.Exists(Path.Combine(_directory, "licenseseat_offline_token.json")));
        using var offline = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var offlineResult = await offline.ValidateAsync(LicenseKey);
        Assert.False(offlineResult.Valid);
        Assert.Equal("no_offline_license", offlineResult.Code);
    }

    [Fact]
    public async Task AuthoritativeOnlineRejection_TombstonesTheTokenWhenDeletionFails()
    {
        Seed(SignToken());
        var store = new UndeletableStore(Store());
        var server = new FakeServer(this) { ValidationBody = TestResponses.InvalidValidation(LicenseKey, ProductSlug) };

        using (var client = CreateClient(server, pinKey: true, store: store))
        {
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        }

        using var offline = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await offline.ValidateAsync(LicenseKey);
        Assert.False(result.Valid);
        Assert.Equal("no_offline_license", result.Code);
    }

    [Fact]
    public async Task InFlightOfflineSync_CannotWriteBackAfterARejection()
    {
        var server = new FakeServer(this) { HoldOfflineTokens = true };
        using var client = CreateClient(server, pinKey: true);
        await client.ActivateAsync(LicenseKey);
        await server.OfflineTokenRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        server.ValidationBody = TestResponses.InvalidValidation(LicenseKey, ProductSlug);
        Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        var fetched = WaitFor(client, LicenseSeatEvents.OfflineLicenseFetched);
        server.ReleaseOfflineTokens.SetResult(true);
        await fetched;
        await Task.Delay(100);

        Assert.Null(GetCacheToken(client));
        Assert.False(File.Exists(Path.Combine(_directory, "licenseseat_offline_token.json")));
    }

    [Fact]
    public async Task OnlineValidation_RefreshesAStaleTokenWithoutRestart()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Seed(SignToken(iat: now - (4 * 86400)));
        var server = new FakeServer(this);
        using var client = CreateClient(server, pinKey: true);
        var ready = WaitFor(client, LicenseSeatEvents.OfflineLicenseReady);

        Assert.True((await client.ValidateAsync(LicenseKey)).Valid);
        await ready;

        Assert.InRange(GetCacheToken(client)!.Token!.Iat, now - 60, now + 60);
    }

    [Fact]
    public async Task ServerReportedShorterLicenseExpiry_BoundsOfflineUseOfAnOlderToken()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Seed(SignToken(licenseExpiresAt: now + (30 * 86400)));
        var shortened = DateTimeOffset.FromUnixTimeSeconds(now + 2).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var validBody = TestResponses.ValidValidation(LicenseKey, ProductSlug);
        var shortenedBody = validBody.Replace("\"status\":\"active\",", $"\"status\":\"active\",\"expires_at\":\"{shortened}\",", StringComparison.Ordinal);
        Assert.NotEqual(validBody, shortenedBody);
        var server = new FakeServer(this)
        {
            // The refresh fails, so only the older token is available offline.
            OfflineTokensUnavailable = true,
            ValidationBody = shortenedBody
        };
        using var client = CreateClient(server, pinKey: true);
        Assert.True((await client.ValidateAsync(LicenseKey)).Valid);

        server.GoOffline();
        while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() < now + 2)
        {
            await Task.Delay(100);
        }

        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("license_expired", result.Code);
    }

    [Fact]
    public async Task RestoredSession_FetchesSigningKeyAndRefreshesTokenAfterOnlineValidation()
    {
        Seed(SignToken());
        var server = new FakeServer(this);
        using var client = CreateClient(server, pinKey: false, autoInitialize: true);
        var ready = WaitFor(client, LicenseSeatEvents.OfflineLicenseReady);

        await ready;

        Assert.Contains(server.Posts, url => url.EndsWith("/licenses/validate", StringComparison.Ordinal));
        Assert.Contains(server.Posts, url => url.EndsWith("/licenses/offline-token", StringComparison.Ordinal));
        Assert.Contains(server.Gets, url => url.EndsWith("/signing_keys/" + KeyId, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OfflineStatusAndEntitlements_LapseAtTheAuthorityDeadline()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Seed(SignToken(exp: now + 2));
        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.True((await client.ValidateAsync(LicenseKey)).Valid);
        Assert.True(client.HasEntitlement("pro_feature"));

        while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() < now + 2)
        {
            await Task.Delay(100);
        }

        Assert.Equal(LicenseStatusType.OfflineInvalid, client.GetStatus().StatusType);
        Assert.False(client.HasEntitlement("pro_feature"));
    }

    [Fact]
    public async Task OfflineFallback_IsBoundToTheRequestedLicenseAndDevice()
    {
        Seed(SignToken());
        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true);

        var otherLicense = await client.ValidateAsync("OTHER-KEY");
        var otherDevice = await client.ValidateAsync(LicenseKey, new ValidationOptions { DeviceId = "some-other-device" });

        Assert.False(otherLicense.Valid);
        Assert.Equal("license_mismatch", otherLicense.Code);
        Assert.False(otherDevice.Valid);
        Assert.Equal("device_mismatch", otherDevice.Code);
    }

    // ------------------------------------------------------------------
    // Authoritative denials (never overridden by the offline grant).
    // ------------------------------------------------------------------

    public static TheoryData<string> DenialCodes => new TheoryData<string>
    {
        "not_entitled", "VERSION_NOT_ENTITLED", "product_mismatch", "Floating_Not_Implemented", "named_user_not_implemented"
    };

    private static string Denial(string code) => TestResponses.ValidValidation(LicenseKey, ProductSlug)
        .Replace("\"valid\":true", $"\"valid\":false,\"code\":\"{code}\",\"message\":\"denied\"", StringComparison.Ordinal);

    private static string ThrownDenial(string code) => $"{{\"error\":{{\"code\":\"{code}\",\"message\":\"denied\"}}}}";

    [Theory]
    [InlineData("device_not_activated")]
    [InlineData("seat_limit_exceeded")]
    [InlineData("activation_not_found")]
    [InlineData("license_not_found")]
    public async Task ReleasedDevice_CannotReuseATokenAfterValidationOrRelaunch(string code)
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationBody = Denial(code) };
        using (var client = CreateClient(server, pinKey: true))
        {
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
            server.GoOffline();
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
            Assert.Null(GetCacheToken(client));
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.False((await relaunched.ValidateAsync(LicenseKey)).Valid);
        Assert.Null(GetCacheToken(relaunched));
    }

    [Theory]
    [MemberData(nameof(DenialCodes))]
    public async Task ValidFalseDenial_ThenOutage_DoesNotReviveTheOfflineGrant(string code)
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationBody = Denial(code) };
        using var client = CreateClient(server, pinKey: true);

        Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        server.GoOffline();
        var afterOutage = await client.ValidateAsync(LicenseKey);

        Assert.False(afterOutage.Valid);
        Assert.Equal(code.ToLowerInvariant(), afterOutage.Code);
        Assert.NotNull(GetCacheToken(client)); // the grant is kept, not purged
        Assert.NotEqual(LicenseStatusType.OfflineValid, client.GetStatus().StatusType);
    }

    [Theory]
    [MemberData(nameof(DenialCodes))]
    public async Task ValidFalseDenial_ThenRelaunchOffline_StaysDenied(string code)
    {
        Seed(SignToken());
        using (var client = CreateClient(new FakeServer(this) { ValidationBody = Denial(code) }, pinKey: true))
        {
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await relaunched.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal(code.ToLowerInvariant(), result.Code);
        Assert.NotNull(GetCacheToken(relaunched));
    }

    [Theory]
    [InlineData(403, "not_entitled")]
    [InlineData(422, "product_mismatch")]
    [InlineData(422, "product_mismatch", """{"error":{"code":"product_mismatch"},"errors":[{"code":"invalid_fingerprint"}]}""")]
    [InlineData(501, "floating_not_implemented")]
    public async Task ThrownDenial_ThenOutageAndRelaunch_StaysDenied(int status, string code, string? body = null)
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationStatus = status, ValidationBody = body ?? ThrownDenial(code) };
        using (var client = CreateClient(server, pinKey: true))
        {
            var error = await Assert.ThrowsAsync<ApiException>(() => client.ValidateAsync(LicenseKey));
            Assert.Equal(code, error.Code);
            Assert.NotNull(GetCacheToken(client));

            server.GoOffline();
            var afterOutage = await client.ValidateAsync(LicenseKey);
            Assert.False(afterOutage.Valid);
            Assert.Equal(code, afterOutage.Code);
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await relaunched.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal(code, result.Code);
    }

    [Fact]
    public async Task LaterOnlineSuccess_ClearsTheDenial()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationBody = Denial("version_not_entitled") };
        using (var client = CreateClient(server, pinKey: true))
        {
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
            server.ValidationBody = null;
            Assert.True((await client.ValidateAsync(LicenseKey)).Valid);
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await relaunched.ValidateAsync(LicenseKey);

        Assert.True(result.Valid, result.Code);
        Assert.True(result.Offline);
    }

    [Theory]
    [InlineData(401, "unauthorized")]
    [InlineData(429, "rate_limited")]
    [InlineData(503, "unavailable")]
    public async Task NonDenialHttpErrors_AreNotRecordedAsDenials(int status, string code)
    {
        Seed(SignToken());
        using (var client = CreateClient(new FakeServer(this) { ValidationStatus = status, ValidationBody = ThrownDenial(code) }, pinKey: true))
        {
            await Assert.ThrowsAsync<ApiException>(() => client.ValidateAsync(LicenseKey));
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.True((await relaunched.ValidateAsync(LicenseKey)).Valid);
    }

    // ------------------------------------------------------------------
    // Codex round 2 findings (F2, F5, F6, F7, F12, F13).
    // ------------------------------------------------------------------

    [Fact]
    public async Task ClockRollback_DetectsAFloorAdvancedByAnotherInstanceAfterLaunch()
    {
        Seed(SignToken());
        using var client = CreateClient(FakeServer.Unreachable(), pinKey: true);
        new LicenseCache("licenseseat_", Store(), () => BeforeUpdate, Configured, null)
            .SetLastSeenTimestamp(DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds());

        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("clock_tamper", result.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Rejection_WhileCachedTokenIsHiddenOrUnreadable_RetiresEarlierGrants(bool hidden)
    {
        var issued = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 300;
        Seed(SignToken(iat: issued));
        var tokenPath = Path.Combine(_directory, "licenseseat_offline_token.json");
        var saved = File.ReadAllText(tokenPath);
        if (hidden)
        {
            File.Delete(tokenPath);
        }
        else
        {
            var damaged = saved.Replace($"\"iat\":{issued}", $"\"iat\":{issued - 120}", StringComparison.Ordinal);
            Assert.NotEqual(saved, damaged);
            File.WriteAllText(tokenPath, damaged);
        }

        using (var online = CreateClient(new FakeServer(this) { ValidationBody = TestResponses.InvalidValidation(LicenseKey, ProductSlug) }, pinKey: true))
        {
            Assert.False((await online.ValidateAsync(LicenseKey)).Valid);
        }

        File.WriteAllText(tokenPath, saved);
        using var offline = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.False((await offline.ValidateAsync(LicenseKey)).Valid);
    }

    [Fact]
    public void FileStoreAliases_SerializeTheirRollbackFloorUpdates()
    {
        var original = new LicenseCache("licenseseat_", Store(), () => BeforeUpdate, Configured, null);
        var alias = new FileLicenseStore(_directory + Path.DirectorySeparatorChar);
        var another = new LicenseCache("licenseseat_", alias, () => BeforeUpdate, Configured, null);
        Assert.Same(original.FloorLock, another.FloorLock);
    }

    [Fact]
    public async Task RemoteRelease_ByAnotherInstance_RetiresTheGrantEvenIfItsFileIsUnavailable()
    {
        Seed(SignToken(iat: DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 300));
        using var offline = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.NotNull(GetCacheToken(offline));
        File.Delete(Path.Combine(_directory, "licenseseat_offline_token.json"));

        using var online = CreateClient(new FakeServer(this)
        {
            HeartbeatStatus = 422,
            HeartbeatBody = ThrownDenial("device_not_activated")
        }, pinKey: true);
        await Assert.ThrowsAsync<ApiException>(() => online.HeartbeatAsync());

        var result = await offline.ValidateAsync(LicenseKey);
        Assert.False(result.Valid);
        Assert.Equal("no_offline_license", result.Code);
        Assert.NotEqual(LicenseStatusType.OfflineValid, offline.GetStatus().StatusType);
    }

    [Fact]
    public async Task Rejection_ByAnotherInstance_StopsAnAlreadyLoadedGrant()
    {
        Seed(SignToken());
        using var offline = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.NotNull(GetCacheToken(offline));
        using var online = CreateClient(new FakeServer(this) { ValidationBody = TestResponses.InvalidValidation(LicenseKey, ProductSlug) }, pinKey: true);
        Assert.False((await online.ValidateAsync(LicenseKey)).Valid);

        var result = await offline.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("no_offline_license", result.Code);
        Assert.NotEqual(LicenseStatusType.OfflineValid, offline.GetStatus().StatusType);
    }

    [Fact]
    public async Task RevokedToken_RestoredIntoTheStore_IsNotLoadedAgain()
    {
        Seed(SignToken());
        var tokenPath = Path.Combine(_directory, "licenseseat_offline_token.json");
        var saved = File.ReadAllText(tokenPath);
        using (var client = CreateClient(new FakeServer(this) { ValidationBody = TestResponses.InvalidValidation(LicenseKey, ProductSlug) }, pinKey: true))
        {
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        }

        File.WriteAllText(tokenPath, saved);
        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await relaunched.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("no_offline_license", result.Code);
    }

#if NET // Unix permission APIs (File.SetUnixFileMode) are .NET 7+.
    [Fact]
    public async Task Activation_DoesNotDeriveANewDeviceWhenTheStoreDirectoryWasInaccessibleAtLaunch()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Unix permission bits; Windows ACLs are exercised by the I/O-fault tests.
        }

        SeedDerived(BeforeUpdate);
        var server = new FakeServer(this);
        LicenseSeatClient client;
        File.SetUnixFileMode(_directory, UnixFileMode.None);
        try
        {
            client = CreateClient(server, pinKey: true, configuredDeviceId: null, environment: AfterUpdate);
        }
        finally
        {
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        using (client)
        {
            await client.ActivateAsync(LicenseKey);
        }

        Assert.Equal(Derived(BeforeUpdate), server.LastFingerprint);
    }
#endif

    [Fact]
    public async Task OnlineValidation_RefreshesATokenPastItsExp()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Seed(SignToken(iat: now - 100, exp: now - 1));
        using var client = CreateClient(new FakeServer(this), pinKey: true);
        var ready = WaitFor(client, LicenseSeatEvents.OfflineLicenseReady);

        Assert.True((await client.ValidateAsync(LicenseKey)).Valid);
        await ready;

        Assert.True(GetCacheToken(client)!.Token!.Exp > now);
    }

    [Fact]
    public async Task OnlineValidation_RefreshesATokenBeyondTheLocalGraceWindow()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Seed(SignToken(iat: now - (2 * 86400)));
        using var client = CreateClient(new FakeServer(this), pinKey: true, maxOfflineDays: 1);
        var ready = WaitFor(client, LicenseSeatEvents.OfflineLicenseReady);

        Assert.True((await client.ValidateAsync(LicenseKey)).Valid);
        await ready;

        Assert.InRange(GetCacheToken(client)!.Token!.Iat, now - 60, now + 60);
    }

    [Fact]
    public async Task ServerReportedShorterLicenseExpiry_SurvivesARelaunch()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Seed(SignToken(licenseExpiresAt: now + (30 * 86400)));
        using (var client = CreateClient(new FakeServer(this) { OfflineTokensUnavailable = true, ValidationBody = ExpiringValidation(LicenseKey, now + 2) }, pinKey: true))
        {
            Assert.True((await client.ValidateAsync(LicenseKey)).Valid);
        }

        while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() < now + 2)
        {
            await Task.Delay(100);
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await relaunched.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("license_expired", result.Code);
    }

    [Fact]
    public async Task ValidatingAnotherLicense_DoesNotLiftTheCachedLicensesExpiryBound()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Seed(SignToken(licenseExpiresAt: now + (30 * 86400)));
        var server = new FakeServer(this) { OfflineTokensUnavailable = true, ValidationBody = ExpiringValidation(LicenseKey, now + 2) };
        using var client = CreateClient(server, pinKey: true);
        Assert.True((await client.ValidateAsync(LicenseKey)).Valid);

        server.ValidationBody = TestResponses.ValidValidation("OTHER-KEY", ProductSlug);
        Assert.True((await client.ValidateAsync("OTHER-KEY")).Valid);

        server.GoOffline();
        while (DateTimeOffset.UtcNow.ToUnixTimeSeconds() < now + 2)
        {
            await Task.Delay(100);
        }

        var result = await client.ValidateAsync(LicenseKey);
        Assert.False(result.Valid);
        Assert.Equal("license_expired", result.Code);
    }

    private static string WithProFeature(string reply) =>
        reply.Replace("\"active_entitlements\":[]", "\"active_entitlements\":[{\"key\":\"pro_feature\"}]", StringComparison.Ordinal);

    [Fact]
    public async Task DelayedValidation_CannotRestoreASeatReleasedByALaterHeartbeat()
    {
        Seed(SignToken());
        var server = new FakeServer(this)
        {
            DelayResponse = "validate",
            HeartbeatStatus = 422,
            HeartbeatBody = ThrownDenial("device_not_activated"),
            ValidationBody = WithProFeature(TestResponses.ValidValidation(LicenseKey, ProductSlug))
        };
        using var client = CreateClient(server, pinKey: true);
        var old = client.ValidateAsync(LicenseKey);
        await server.ResponseHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<ApiException>(() => client.HeartbeatAsync());
        server.ContinueResponse.SetResult(true);
        Assert.False((await old).Valid);
        Assert.False(client.HasEntitlement("pro_feature"));
        using var restarted = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.False((await restarted.ValidateAsync(LicenseKey)).Valid);
    }

    [Fact]
    public async Task DelayedHeartbeat_CannotWithdrawANewerActivationOfTheSameKey()
    {
        Seed(SignToken());
        var server = new FakeServer(this)
        {
            DelayResponse = "heartbeat",
            HeartbeatStatus = 422,
            HeartbeatBody = ThrownDenial("device_not_activated"),
            ActivationBody = WithProFeature(TestResponses.Activation(LicenseKey, Configured, ProductSlug))
        };
        using var client = CreateClient(server, pinKey: true);
        var old = client.HeartbeatAsync();
        await server.ResponseHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await client.ActivateAsync(LicenseKey);
        Assert.True(client.HasEntitlement("pro_feature"));
        server.ContinueResponse.SetResult(true);
        await Assert.ThrowsAsync<ApiException>(() => old);
        Assert.Equal(LicenseStatusType.Active, client.GetStatus().StatusType);
        Assert.True(client.HasEntitlement("pro_feature"));
    }

    [Fact]
    public async Task DelayedOfflineDenial_CannotWithdrawANewerActivationOfTheSameKey()
    {
        var server = new FakeServer(this)
        {
            DelayResponse = "offline-token",
            OfflineTokenStatus = 422,
            OfflineTokenBody = ThrownDenial("device_not_activated")
        };
        using var client = CreateClient(server, pinKey: true);
        await client.ActivateAsync(LicenseKey);
        await server.ResponseHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        server.OfflineTokenBody = null;
        var ready = WaitFor(client, LicenseSeatEvents.OfflineLicenseReady);
        var rejected = WaitFor(client, LicenseSeatEvents.OfflineLicenseFetchError);
        await client.ActivateAsync(LicenseKey);
        server.ContinueResponse.SetResult(true);
        await Task.WhenAll(ready, rejected);
        Assert.Equal(LicenseStatusType.Active, client.GetStatus().StatusType);
        using var restarted = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.True((await restarted.ValidateAsync(LicenseKey)).Valid);
    }

    [Theory]
    [InlineData(200, """{"object":"deactivation","activation_id":123,"deactivated_at":"2024-01-01T00:00:00Z","metadata":{"errors":0},"request_id":"test"}""")]
    [InlineData(404, """{"error":{"code":"activation_not_found"}}""")]
    [InlineData(404, """{"error":{"code":"activation_not_found","message":"Seat released.","details":{"reason":"removed"}},"request_id":"test"}""")]
    [InlineData(404, """{"error":{"code":"not_found","message":"Activation not found."}}""")]
    public async Task Deactivation_ConfirmedRelease_ClearsThePersistedSeatAndGrant(int status, string body)
    {
        var server = new FakeServer(this) { DeactivationResponse = new HttpResponse(status, body) };
        using (var client = CreateClient(server, pinKey: true))
        {
            var ready = WaitFor(client, LicenseSeatEvents.OfflineLicenseReady);
            await client.ActivateAsync(LicenseKey);
            await ready;
            Assert.NotNull(Store().Read("licenseseat_license"));
            Assert.NotNull(Store().Read("licenseseat_offline_token"));

            var released = WaitFor(client, LicenseSeatEvents.DeactivationSuccess);
            await client.DeactivateAsync();
            await released;
            Assert.Null(client.GetCurrentLicense());
            Assert.False(client.HasEntitlement("pro_feature"));
        }

        Assert.Null(Store().Read("licenseseat_license"));
        Assert.Null(Store().Read("licenseseat_offline_token"));
        using var restarted = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.Null(restarted.GetCurrentLicense());
        var result = await restarted.ValidateAsync(LicenseKey);
        Assert.False(result.Valid);
        Assert.Equal("no_offline_license", result.Code);
        Assert.False(restarted.HasEntitlement("pro_feature"));
    }

    [Theory]
    [InlineData(200, """{"object":"deactivation","activation_id":"123","deactivated_at":"2024-01-01T00:00:00Z","error":{"code":"license_not_found"}}""")]
    [InlineData(200, """{"object":"deactivation","activation_id":"123","deactivated_at":"2024-01-01T00:00:00Z","errors":[{"code":"invalid_fingerprint"}]}""")]
    [InlineData(404, """{"error":{"code":"license_not_found","message":"Activation not found."}}""")]
    [InlineData(404, """{"error":{"code":"license_not_found","code":"activation_not_found"}}""")]
    [InlineData(404, """{"error":{"code":"not_found","message":"Activation not found. "}}""")]
    [InlineData(404, """{"error":{"code":"not_found"},"message":"Activation not found."}""")]
    [InlineData(404, """{"error":{"code":"not_found","message":"Activation not found."},"message":"Product not found."}""")]
    [InlineData(404, """{"error":{"code":"activation_not_found"},"errors":[{"code":"license_not_found"}]}""")]
    [InlineData(404, """{"code":"product_not_found","error":{"code":"activation_not_found"}}""")]
    [InlineData(404, """{"errors":[{"code":"activation_not_found"},{"code":"license_not_found"}]}""")]
    [InlineData(410, """{"error":{"code":"already_deactivated"},"code":"product_gone"}""")]
    [InlineData(422, """{"error":{"code":"revoked"},"errors":[{"code":"invalid_fingerprint"}]}""")]
    public async Task Deactivation_UnrelatedOrAmbiguousError_PreservesThePersistedSeatAndGrant(int status, string body)
    {
        Seed(SignToken());
        var server = new FakeServer(this) { DeactivationResponse = new HttpResponse(status, body) };
        using (var client = CreateClient(server, pinKey: true))
        {
            var released = false;
            var failed = false;
            client.Events.On(LicenseSeatEvents.DeactivationSuccess, _ => released = true);
            client.Events.On(LicenseSeatEvents.DeactivationError, _ => failed = true);

            var error = await Assert.ThrowsAsync<ApiException>(() => client.DeactivateAsync());
            Assert.Equal(status, error.StatusCode);
            Assert.True(failed);
            Assert.False(released);
            Assert.NotNull(client.GetCurrentLicense());
        }

        using var restarted = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.Equal(LicenseStatusType.Pending, restarted.GetStatus().StatusType);
        var result = await restarted.ValidateAsync(LicenseKey);
        Assert.True(result.Valid, result.Code);
        Assert.True(result.Offline);
        Assert.True(restarted.HasEntitlement("pro_feature"));
    }

    [Fact]
    public async Task DelayedDeactivation_CannotClearAReplacementAfterReset()
    {
        Seed(SignToken());
        var server = new FakeServer(this)
        {
            DelayResponse = "deactivate",
            ActivationBody = WithProFeature(TestResponses.Activation(LicenseKey, Configured, ProductSlug))
        };
        using var client = CreateClient(server, pinKey: true);
        var old = client.DeactivateAsync();
        await server.ResponseHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        client.Reset();
        await client.ActivateAsync(LicenseKey);
        Assert.True(client.HasEntitlement("pro_feature"));
        server.ContinueResponse.SetResult(true);
        await old;
        Assert.Equal(LicenseStatusType.Active, client.GetStatus().StatusType);
        Assert.True(client.HasEntitlement("pro_feature"));
    }

    [Fact]
    public async Task DelayedActivation_CannotRestoreTheSessionAfterReset()
    {
        var server = new FakeServer(this) { DelayResponse = "activate" };
        using var client = CreateClient(server, pinKey: true);
        var old = client.ActivateAsync(LicenseKey);
        await server.ResponseHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        client.Reset();
        server.ContinueResponse.SetResult(true);
        await Assert.ThrowsAsync<LicenseException>(() => old);
        Assert.Null(client.GetCurrentLicense());
        Assert.False(client.HasEntitlement("pro_feature"));
    }

    [Fact]
    public async Task SeatEvent_ResetDuringActivationStartSkipsTheRemoteOperation()
    {
        var server = new FakeServer(this);
        using var client = CreateClient(server, pinKey: true);
        client.Events.On(LicenseSeatEvents.ActivationStart, _ => client.Reset());

        var error = await Assert.ThrowsAsync<LicenseException>(() => client.ActivateAsync(LicenseKey));

        Assert.Equal("superseded", error.ErrorCode);
        Assert.Empty(server.Posts);
        Assert.Null(client.GetCurrentLicense());
    }

    [Fact]
    public async Task SeatEvent_ResetDuringDeactivationStartSkipsTheRemoteOperation()
    {
        Seed(SignToken());
        var server = new FakeServer(this);
        using var client = CreateClient(server, pinKey: true);
        client.Events.On(LicenseSeatEvents.DeactivationStart, _ => client.Reset());

        var error = await Assert.ThrowsAsync<LicenseException>(() => client.DeactivateAsync());

        Assert.Equal("superseded", error.ErrorCode);
        Assert.Empty(server.Posts);
        Assert.Null(client.GetCurrentLicense());
    }

    [Fact]
    public async Task SeatEvent_EditingTheNotificationCannotRedirectADeactivation()
    {
        Seed(SignToken());
        var server = new FakeServer(this);
        using var client = CreateClient(server, pinKey: true);
        var notified = false;
        client.Events.On<License>(LicenseSeatEvents.DeactivationStart, license =>
        {
            notified = true;
            license!.Key = "OTHER-KEY";
            license.DeviceId = "other-device";
        });

        await client.DeactivateAsync();

        Assert.True(notified);
        Assert.True(server.ReleasedExpectedSeat);
        Assert.Null(client.GetCurrentLicense());
    }

    [Fact]
    public async Task Reconnect_ResumesAutomaticValidationAfterAnOutage()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { OfflineAfterValidations = 0 };
        var options = Options(pinKey: true);
        options.AutoValidateInterval = TimeSpan.FromHours(1);
        options.NetworkRecheckInterval = TimeSpan.FromMilliseconds(100);
        using var client = new LicenseSeatClient(options, server, () => BeforeUpdate);
        var offline = WaitFor(client, LicenseSeatEvents.ValidationOfflineSuccess);
        var validated = WaitFor(client, LicenseSeatEvents.ValidationSuccess);
        client.Initialize();
        await offline;
        server.OfflineAfterValidations = int.MaxValue;
        await validated;
        Assert.True(client.IsOnline);
        Assert.Equal(LicenseStatusType.Active, client.GetStatus().StatusType);
    }

    [Fact]
    public async Task Reconnect_ReleasedSeatIsWithdrawnBeforeTheErrorCallbackAndRelaunch()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { OfflineAfterValidations = 0 };
        var options = Options(pinKey: true);
        options.AutoValidateInterval = TimeSpan.FromHours(1);
        options.NetworkRecheckInterval = TimeSpan.FromMilliseconds(100);
        using (var client = new LicenseSeatClient(options, server, () => BeforeUpdate))
        {
            var offline = WaitFor(client, LicenseSeatEvents.ValidationOfflineSuccess);
            client.Initialize();
            await offline;
            Assert.True(client.HasEntitlement("pro_feature"));
            var observed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Events.On(LicenseSeatEvents.ValidationError, _ =>
            {
                if (client.IsOnline) observed.TrySetResult(client.HasEntitlement("pro_feature"));
            });
            server.ValidationBody = ThrownDenial("device_not_activated");
            server.ValidationStatus = 422;
            server.OfflineAfterValidations = int.MaxValue;
            Assert.False(await observed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        using var restarted = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.False((await restarted.ValidateAsync(LicenseKey)).Valid);
    }

    [Fact]
    public async Task Reconnect_KeepsAutomaticChecksDisabled()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { OfflineAfterValidations = 0 };
        var options = Options(pinKey: true);
        options.NetworkRecheckInterval = TimeSpan.FromMilliseconds(50);
        using var client = new LicenseSeatClient(options, server, () => BeforeUpdate);
        var offline = WaitFor(client, LicenseSeatEvents.ValidationOfflineSuccess);
        client.Initialize();
        await offline;
        server.OfflineAfterValidations = int.MaxValue;
        await Task.Delay(TimeSpan.FromMilliseconds(300));
        Assert.Single(server.Posts);
        Assert.False(client.IsOnline);
    }

    [Fact]
    public async Task Reconnect_HeartbeatCanRecoverWhenAutomaticValidationIsDisabled()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { OfflineAfterValidations = 0 };
        var options = Options(pinKey: true);
        options.HeartbeatInterval = TimeSpan.FromHours(1);
        options.NetworkRecheckInterval = TimeSpan.FromMilliseconds(100);
        using var client = new LicenseSeatClient(options, server, () => BeforeUpdate);
        var offline = WaitFor(client, LicenseSeatEvents.ValidationOfflineSuccess);
        var heartbeat = WaitFor(client, LicenseSeatEvents.HeartbeatSuccess);
        client.Initialize();
        await offline;
        await heartbeat;
        Assert.True(client.IsOnline);
        Assert.Single(server.Posts, url => url.EndsWith("/licenses/validate", StringComparison.Ordinal));
    }

    [Fact]
    public void Reconnect_ResetFromLicenseLoadedPreventsBackgroundWork()
    {
        Seed(SignToken());
        var server = new FakeServer(this);
        var options = Options(pinKey: true);
        options.AutoValidateInterval = TimeSpan.FromHours(1);
        using var client = new LicenseSeatClient(options, server, () => BeforeUpdate);
        var scheduled = false;
        client.Events.On(LicenseSeatEvents.LicenseLoaded, _ => client.Reset());
        client.Events.On(LicenseSeatEvents.AutoValidationCycle, _ => scheduled = true);
        client.Initialize();
        Assert.Null(client.GetCurrentLicense());
        Assert.False(scheduled);
        Assert.Empty(server.Posts);
    }

    [Fact]
    public async Task Reconnect_ResetFromTimerSetupPreventsStaleActivationSuccess()
    {
        var options = Options(pinKey: true);
        options.AutoValidateInterval = TimeSpan.FromHours(1);
        using var client = new LicenseSeatClient(options, new FakeServer(this), () => BeforeUpdate);
        var succeeded = false;
        client.Events.On(LicenseSeatEvents.AutoValidationCycle, _ => client.Reset());
        client.Events.On(LicenseSeatEvents.ActivationSuccess, _ => succeeded = true);
        await Assert.ThrowsAsync<LicenseException>(() => client.ActivateAsync(LicenseKey));
        Assert.False(succeeded);
        Assert.Null(client.GetCurrentLicense());
    }

    [Fact]
    public async Task ReplacementActivation_StillSyncsAfterAnInFlightSyncIsDiscarded()
    {
        var server = new FakeServer(this) { HoldOfflineTokens = true };
        using var client = CreateClient(server, pinKey: true);
        await client.ActivateAsync(LicenseKey);
        await server.OfflineTokenRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await client.ActivateAsync(LicenseKey);
        var ready = WaitFor(client, LicenseSeatEvents.OfflineLicenseReady);
        server.ReleaseOfflineTokens.SetResult(true);
        await ready;

        Assert.NotNull(GetCacheToken(client));
        Assert.True(File.Exists(Path.Combine(_directory, "licenseseat_offline_token.json")));
    }

    [Fact]
    public async Task RejectingAnUnrelatedLicense_KeepsTheCachedLicensesOfflineGrant()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationBody = TestResponses.InvalidValidation("OTHER-KEY", ProductSlug) };
        using (var client = CreateClient(server, pinKey: true))
        {
            Assert.False((await client.ValidateAsync("OTHER-KEY")).Valid);
            Assert.NotNull(GetCacheToken(client));
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await relaunched.ValidateAsync(LicenseKey);

        Assert.True(result.Valid, result.Code);
        Assert.True(result.Offline);
    }

    private static string ExpiringValidation(string licenseKey, long expiresAt)
    {
        var expiry = DateTimeOffset.FromUnixTimeSeconds(expiresAt).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var body = TestResponses.ValidValidation(licenseKey, ProductSlug)
            .Replace("\"status\":\"active\",", $"\"status\":\"active\",\"expires_at\":\"{expiry}\",", StringComparison.Ordinal);
        Assert.Contains(expiry, body, StringComparison.Ordinal);
        return body;
    }

    // ------------------------------------------------------------------
    // Fingerprint stability (the seat-burning regression).
    // ------------------------------------------------------------------

    [Fact]
    public async Task Activation_ReusesPersistedFingerprintAfterOsUpdateChangesTheDerivedOne()
    {
        SeedDerived(BeforeUpdate);
        Assert.NotEqual(Derived(BeforeUpdate), Derived(AfterUpdate));

        var server = new FakeServer(this);
        using var client = CreateClient(server, pinKey: true, configuredDeviceId: null, environment: AfterUpdate);
        await client.ActivateAsync(LicenseKey);

        Assert.Equal(Derived(BeforeUpdate), server.LastFingerprint);
    }

    [Fact]
    public async Task Activation_WithoutPersistedFingerprint_UsesTheUnchangedLegacyDerivation()
    {
        var server = new FakeServer(this);
        using var client = CreateClient(server, pinKey: true, configuredDeviceId: null, environment: BeforeUpdate);
        await client.ActivateAsync(LicenseKey);

        Assert.Equal(Derived(BeforeUpdate), server.LastFingerprint);
        var reloaded = new LicenseCache("licenseseat_", Store(), () => AfterUpdate, null, null);
        Assert.Equal(Derived(BeforeUpdate), reloaded.GetDeviceId());
    }

    [Fact]
    public async Task Activation_RefusesToDeriveANewDeviceWhileTheStoredOneIsUnreadable()
    {
        SeedDerived(BeforeUpdate);
        var flaky = new FlakyReadStore(Store(), "licenseseat_device", failures: 2);
        var server = new FakeServer(this);
        using var client = CreateClient(server, pinKey: true, configuredDeviceId: null, environment: AfterUpdate, store: flaky);

        var error = await Assert.ThrowsAsync<LicenseException>(() => client.ActivateAsync(LicenseKey));
        Assert.Equal("device_identity_unavailable", error.ErrorCode);
        Assert.Null(server.LastFingerprint);

        await client.ActivateAsync(LicenseKey);
        Assert.Equal(Derived(BeforeUpdate), server.LastFingerprint);
    }

    [Fact]
    public async Task Activation_ExplicitDeviceIdStillWinsOverPersistedFingerprint()
    {
        SeedDerived(BeforeUpdate);
        var server = new FakeServer(this);
        using var client = CreateClient(server, pinKey: true, configuredDeviceId: "configured-device", environment: BeforeUpdate);

        await client.ActivateAsync(LicenseKey);

        Assert.Equal("configured-device", server.LastFingerprint);
    }

    [Fact]
    public async Task WithoutAStore_ActivationFingerprintSelectionIsUnchanged()
    {
        var server = new FakeServer(this);
        var options = Options(pinKey: true, configuredDeviceId: null);
        options.LicenseStore = null;
        using var client = new LicenseSeatClient(options, server, () => BeforeUpdate);

        await client.ActivateAsync(LicenseKey, new ActivationOptions { DeviceId = "custom-device-for-this-call" });
        await client.ActivateAsync(LicenseKey);

        Assert.Equal(Derived(BeforeUpdate), server.LastFingerprint);
    }

    [Fact]
    public void LegacyFingerprintDerivation_IsPinned()
    {
        // Golden vector: SHA-256, first 16 bytes, lowercase hex. Changing this
        // re-fingerprints every existing install.
        Assert.Equal(
            "44bae8042dfecd4448362d1ed54ba2a7",
            DeviceIdentifier.FromInput("HOST:user:Microsoft Windows NT 10.0.19045.0"));
        Assert.Equal(
            "44bae8042dfecd4448362d1ed54ba2a7",
            DeviceIdentifier.FromInputs("HOST", "user", "Microsoft Windows NT 10.0.19045.0"));
        Assert.Equal(
            DeviceIdentifier.FromInput($"{Environment.MachineName}:{Environment.UserName}:{Environment.OSVersion}"),
            DeviceIdentifier.Generate());
    }

    // ------------------------------------------------------------------
    // Options.
    // ------------------------------------------------------------------

    [Fact]
    public void Options_PinnedKeyRequiresKeyIdAndCanonicalKey()
    {
        var keyOnly = Options(pinKey: false);
        keyOnly.SigningPublicKey = _publicKey;
        Assert.Throws<InvalidOperationException>(() => keyOnly.Validate());

        var idOnly = Options(pinKey: false);
        idOnly.SigningKeyId = KeyId;
        Assert.Throws<InvalidOperationException>(() => idOnly.Validate());

        var badKey = Options(pinKey: true);
        badKey.SigningPublicKey = Convert.ToBase64String(new byte[31]) + "A";
        Assert.Throws<InvalidOperationException>(() => badKey.Validate());

        var badId = Options(pinKey: true);
        badId.SigningKeyId = "../key";
        Assert.Throws<InvalidOperationException>(() => badId.Validate());

        var good = Options(pinKey: true);
        good.Validate();
        var clone = good.Clone();
        Assert.Same(good.LicenseStore, clone.LicenseStore);
        Assert.Equal(_publicKey, clone.SigningPublicKey);
        Assert.Equal(KeyId, clone.SigningKeyId);
    }

    [Fact]
    public async Task PinnedKey_IsUsedInsteadOfFetchingAndRejectsAMismatchedServerToken()
    {
        var server = new FakeServer(this) { SignOfflineTokensWith = SignedBy.Attacker };
        using var client = CreateClient(server, pinKey: true);
        var fetched = WaitFor(client, LicenseSeatEvents.OfflineLicenseFetched);

        await client.ActivateAsync(LicenseKey);
        await fetched;
        await Task.Delay(100);

        Assert.Empty(server.Gets);
        Assert.Null(GetCacheToken(client));
        Assert.False(File.Exists(Path.Combine(_directory, "licenseseat_offline_token.json")));
    }

    // ------------------------------------------------------------------
    // Helpers.
    // ------------------------------------------------------------------


    // Candidate gaps raised by the Sol review (quota-truncated); each verified here.

    [Fact]
    public async Task Denial_SuccessForAnotherLicenseDoesNotClearIt()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationBody = Denial("not_entitled") };
        using var client = CreateClient(server, pinKey: true);
        Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        server.ValidationBody = TestResponses.ValidValidation("OTHER-KEY", ProductSlug);
        Assert.True((await client.ValidateAsync("OTHER-KEY")).Valid);
        server.GoOffline();
        Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
    }

    [Fact]
    public async Task Denial_ForAnotherLicenseDoesNotEraseIt()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationBody = Denial("not_entitled") };
        using var client = CreateClient(server, pinKey: true);
        Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        server.ValidationBody = Denial("product_mismatch").Replace(LicenseKey, "OTHER-KEY", StringComparison.Ordinal);
        Assert.False((await client.ValidateAsync("OTHER-KEY")).Valid);
        server.GoOffline();
        Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
    }

    [Fact]
    public async Task Denial_DisablesEntitlementsListedInTheRejection()
    {
        Seed(SignToken());
        var body = Denial("not_entitled").Replace("\"active_entitlements\":[]", "\"active_entitlements\":[{\"key\":\"pro_feature\"}]", StringComparison.Ordinal);
        Assert.Contains("pro_feature", body, StringComparison.Ordinal);
        using var client = CreateClient(new FakeServer(this) { ValidationBody = body }, pinKey: true);
        Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        Assert.False(client.GetStatus().IsValid);
        Assert.False(client.HasEntitlement("pro_feature"));
    }

    [Fact]
    public async Task Denial_CorruptPersistedRecordFailsClosed()
    {
        Seed(SignToken());
        using (var client = CreateClient(new FakeServer(this) { ValidationBody = Denial("not_entitled") }, pinKey: true))
        {
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        }

        Store().Write("licenseseat_denial", "{broken");
        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.False((await relaunched.ValidateAsync(LicenseKey)).Valid);
    }

    [Fact]
    public async Task Denial_OnlineSuccessClearsAPersistedDenialThatWasNotHydrated()
    {
        Seed(SignToken());
        using (var client = CreateClient(new FakeServer(this) { ValidationBody = Denial("not_entitled") }, pinKey: true))
        {
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        }

        using (var client = CreateClient(new FakeServer(this), pinKey: true, store: new FlakyReadStore(Store(), "licenseseat_license", 1)))
        {
            Assert.Null(client.GetCurrentLicense());
            Assert.True((await client.ValidateAsync(LicenseKey)).Valid);
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.True((await relaunched.ValidateAsync(LicenseKey)).Valid);
    }

    [Fact]
    public async Task Denial_FailedPersistDoesNotAllowRelaunchRevival()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationBody = Denial("not_entitled"), OfflineTokensUnavailable = true };
        using (var client = CreateClient(server, pinKey: true, store: new DenialWriteFails(Store())))
        {
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
            Assert.NotNull(GetCacheToken(client)); // the grant is retained in memory

            using (var relaunchedWhileDenied = CreateClient(FakeServer.Unreachable(), pinKey: true))
            {
                Assert.False((await relaunchedWhileDenied.ValidateAsync(LicenseKey)).Valid);
            }

            // The denial clears online; the retained grant is persisted again
            // (no refresh is possible here, so it must be the original grant).
            server.ValidationBody = null;
            Assert.True((await client.ValidateAsync(LicenseKey)).Valid);
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await relaunched.ValidateAsync(LicenseKey);
        Assert.True(result.Valid, result.Code);
        Assert.True(result.Offline);
    }

    // Codex review of cb1d2c8, items 1–7.

    [Fact]
    public async Task Denial_IsRecordedWhenTheLicenseCouldNotBeHydratedThisLaunch()
    {
        Seed(SignToken());
        using (var client = CreateClient(new FakeServer(this) { ValidationBody = Denial("not_entitled") }, pinKey: true, store: new FlakyReadStore(Store(), "licenseseat_license", 1)))
        {
            Assert.Null(client.GetCurrentLicense());
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await relaunched.ValidateAsync(LicenseKey);
        Assert.False(result.Valid);
        Assert.Equal("not_entitled", result.Code);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 20)]
    [InlineData(false, 20)]
    public async Task Denial_DifferentKeysDuringHydrationFault_CannotReviveTheStoredGrant(bool cachedFirst, int failures)
    {
        Seed(SignToken());
        var server = new FakeServer(this);
        using (var client = CreateClient(server, pinKey: true, store: new FlakyReadStore(Store(), "licenseseat_license", failures)))
        {
            Assert.Null(client.GetCurrentLicense());
            foreach (var key in cachedFirst ? new[] { LicenseKey, "OTHER-KEY" } : new[] { "OTHER-KEY", LicenseKey })
            {
                server.ValidationBody = Denial("not_entitled").Replace(LicenseKey, key, StringComparison.Ordinal);
                Assert.False((await client.ValidateAsync(key)).Valid);
            }
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        var result = await relaunched.ValidateAsync(LicenseKey);
        Assert.False(result.Valid);
        if (failures == 1)
        {
            Assert.Equal("not_entitled", result.Code);
        }
    }

    [Fact]
    public async Task Denial_FailedPersistThenReconnect_DoesNotRecreateRetiredToken()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationStatus = 403, ValidationBody = ThrownDenial("not_entitled") };
        using (var client = CreateClient(server, pinKey: true, store: new DenialWriteFails(Store())))
        {
            await Assert.ThrowsAsync<ApiException>(() => client.ValidateAsync(LicenseKey));
            server.GoOffline();
            Assert.False((await client.ValidateAsync(LicenseKey)).Valid);
            server.GoOnline(ThrownDenial("not_entitled"));
            await Assert.ThrowsAsync<ApiException>(() => client.ValidateAsync(LicenseKey));
            Assert.DoesNotContain(server.Posts, url => url.EndsWith("/licenses/offline-token", StringComparison.Ordinal));
            Assert.NotNull(GetCacheToken(client));
        }

        using var relaunched = CreateClient(FakeServer.Unreachable(), pinKey: true);
        Assert.False((await relaunched.ValidateAsync(LicenseKey)).Valid);
    }

    [Fact]
    public async Task Denial_ArrivingDuringAnOfflineVerification_IsNotOverwritten()
    {
        Seed(SignToken());
        var server = new FakeServer(this);
        server.GoOffline();
        using var client = CreateClient(server, pinKey: true);
        client.OfflineVerificationTestHook = () =>
        {
            client.OfflineVerificationTestHook = null;
            server.GoOnline(Denial("not_entitled"));
            Assert.False(client.ValidateAsync(LicenseKey).GetAwaiter().GetResult().Valid);
            server.GoOffline();
        };

        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.False(client.GetStatus().IsValid);
        Assert.False(client.HasEntitlement("pro_feature"));
    }

    [Fact]
    public async Task Denial_ThrownByActivation_BlocksOfflineUse()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ActivationStatus = 422, ActivationBody = ThrownDenial("product_mismatch") };
        using var client = CreateClient(server, pinKey: true);

        await Assert.ThrowsAsync<ApiException>(() => client.ActivateAsync(LicenseKey));
        server.GoOffline();
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("product_mismatch", result.Code);
    }

    [Fact]
    public async Task Denial_WithoutALicensePayload_IsStillRecorded()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationBody = "{\"object\":\"validation_result\",\"valid\":false,\"code\":\"not_entitled\"}" };
        using var client = CreateClient(server, pinKey: true);

        var denied = await client.ValidateAsync(LicenseKey);
        Assert.False(denied.Valid);
        Assert.Equal("not_entitled", denied.Code);

        server.GoOffline();
        var result = await client.ValidateAsync(LicenseKey);
        Assert.False(result.Valid);
        Assert.Equal("not_entitled", result.Code);
    }

    [Fact]
    public async Task Denial_IsNotRetriedIntoANetworkFailure()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { ValidationStatus = 503, ValidationBody = ThrownDenial("not_entitled"), OfflineAfterValidations = 1 };
        var options = Options(pinKey: true);
        options.MaxRetries = 2;
        options.RetryDelay = TimeSpan.FromMilliseconds(1);
        using var client = new LicenseSeatClient(options, server, () => BeforeUpdate);

        var error = await Assert.ThrowsAsync<ApiException>(() => client.ValidateAsync(LicenseKey));
        Assert.Equal("not_entitled", error.Code);

        var result = await client.ValidateAsync(LicenseKey);
        Assert.False(result.Valid);
        Assert.Equal("not_entitled", result.Code);
    }

    [Fact]
    public void Denial_RecordWithoutALicenseKey_FailsClosed()
    {
        Seed(SignToken());
        Store().Write("licenseseat_denial", "{\"version\":1,\"code\":\"not_entitled\"}");

        var cache = new LicenseCache("licenseseat_", Store(), () => BeforeUpdate, Configured, null);

        Assert.Equal("denial_state_unreadable", cache.GetDenial(LicenseKey));
    }

    [Fact]
    public async Task Denial_ForAnotherLicense_LeavesTheCachedLicensesOfflineAuthority()
    {
        Seed(SignToken());
        var server = new FakeServer(this);
        server.GoOffline();
        using var client = CreateClient(server, pinKey: true);
        Assert.True((await client.ValidateAsync(LicenseKey)).Valid);

        server.GoOnline(Denial("not_entitled").Replace(LicenseKey, "OTHER-KEY", StringComparison.Ordinal));
        Assert.False((await client.ValidateAsync("OTHER-KEY")).Valid);

        Assert.Equal(LicenseStatusType.OfflineValid, client.GetStatus().StatusType);
        Assert.True(client.HasEntitlement("pro_feature"));
    }

    // Sol review of 5f7c1c7, items 1 and 4.

    [Theory]
    [InlineData("not_entitled")]
    [InlineData("device_not_activated")]
    [InlineData("license_revoked")]
    [InlineData("license_expired")]
    public async Task Denial_ThrownByHeartbeat_BlocksOfflineUse(string code)
    {
        Seed(SignToken());
        var server = new FakeServer(this) { HeartbeatStatus = 422, HeartbeatBody = ThrownDenial(code) };
        using var client = CreateClient(server, pinKey: true);

        await Assert.ThrowsAsync<ApiException>(() => client.HeartbeatAsync());
        server.GoOffline();
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal(code, result.Code);
    }

    [Fact]
    public async Task Denial_ThrownByTheOfflineTokenEndpoint_BlocksOfflineUse()
    {
        Seed(SignToken());
        var server = new FakeServer(this) { OfflineTokenStatus = 422, OfflineTokenBody = ThrownDenial("not_entitled") };
        using var client = CreateClient(server, pinKey: true);
        var fetchFailed = WaitFor(client, LicenseSeatEvents.OfflineLicenseFetchError);

        await client.ActivateAsync(LicenseKey);
        await fetchFailed;
        server.GoOffline();
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("not_entitled", result.Code);
    }

    [Fact]
    public async Task Denial_IsRecordedEvenWhenItsLicensePayloadFailsValidation()
    {
        Seed(SignToken());
        var body = Denial("product_mismatch").Replace($"\"slug\":\"{ProductSlug}\"", "\"slug\":\"another-product\"", StringComparison.Ordinal);
        Assert.Contains("another-product", body, StringComparison.Ordinal);
        var server = new FakeServer(this) { ValidationBody = body };
        using var client = CreateClient(server, pinKey: true);

        await Assert.ThrowsAsync<ApiException>(() => client.ValidateAsync(LicenseKey));
        server.GoOffline();
        var result = await client.ValidateAsync(LicenseKey);

        Assert.False(result.Valid);
        Assert.Equal("product_mismatch", result.Code);
    }

    private sealed class FailedTokenWriteStore(ILicenseStore inner, bool throwOnWrite) : ILicenseStore
    {
        public bool TokenWriteAttempted { get; private set; }

        public string? Read(string entryName) => inner.Read(entryName);

        public void Write(string entryName, string contents)
        {
            if (entryName != "licenseseat_offline_token")
            {
                inner.Write(entryName, contents);
                return;
            }

            TokenWriteAttempted = true;
            if (throwOnWrite)
            {
                throw new IOException("offline token write failed");
            }
        }

        public void Delete(string entryName) => inner.Delete(entryName);
    }

    private sealed class DenialWriteFails(ILicenseStore inner) : ILicenseStore
    {
        public string? Read(string entryName) => inner.Read(entryName);

        public void Write(string entryName, string contents)
        {
            if (entryName == "licenseseat_denial")
            {
                throw new IOException("denial write failed");
            }

            inner.Write(entryName, contents);
        }

        public void Delete(string entryName) => inner.Delete(entryName);
    }

    private enum SignedBy
    {
        Vendor,
        Attacker
    }

    private FileLicenseStore Store() => new FileLicenseStore(_directory);

    private LicenseSeatClientOptions Options(bool pinKey, int maxOfflineDays = 30, bool autoInitialize = false, string? configuredDeviceId = Configured, ILicenseStore? store = null)
    {
        return new LicenseSeatClientOptions
        {
            ApiKey = "test-api-key",
            ProductSlug = ProductSlug,
            ApiBaseUrl = "https://api.test.com/api/v1",
            AutoInitialize = autoInitialize,
            AutoValidateInterval = TimeSpan.Zero,
            HeartbeatInterval = TimeSpan.Zero,
            MaxRetries = 0,
            DeviceId = configuredDeviceId,
            OfflineFallbackMode = OfflineFallbackMode.NetworkOnly,
            MaxOfflineDays = maxOfflineDays,
            LicenseStore = store ?? Store(),
            SigningPublicKey = pinKey ? _publicKey : null,
            SigningKeyId = pinKey ? KeyId : null
        };
    }

    private LicenseSeatClient CreateClient(
        FakeServer server,
        bool pinKey,
        int maxOfflineDays = 30,
        bool autoInitialize = false,
        string? configuredDeviceId = Configured,
        DeviceInputs? environment = null,
        ILicenseStore? store = null)
    {
        var inputs = environment ?? BeforeUpdate;
        return new LicenseSeatClient(Options(pinKey, maxOfflineDays, autoInitialize, configuredDeviceId, store), server, () => inputs);
    }

    /// <summary>State a previous process left behind, for an app that configures DeviceId.</summary>
    private void Seed(OfflineTokenResponse token)
    {
        var cache = new LicenseCache("licenseseat_", Store(), () => BeforeUpdate, Configured, null);
        cache.SetLicense(new License { Key = LicenseKey, DeviceId = Configured, Status = "active" });
        cache.SetDeviceId(Configured);
        cache.SetOfflineToken(token);
        cache.SetLastSeenTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5);
    }

    /// <summary>State a previous process left behind, for an app using the default fingerprint.</summary>
    private void SeedDerived(DeviceInputs inputs)
    {
        var fingerprint = Derived(inputs);
        var cache = new LicenseCache("licenseseat_", Store(), () => inputs, null, null);
        cache.SetLicense(new License { Key = LicenseKey, DeviceId = fingerprint, Status = "active" });
        cache.SetDeviceId(fingerprint, inputs.OsVersion);
        cache.SetOfflineToken(SignToken(fingerprint: fingerprint));
        cache.SetLastSeenTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 5);
    }

    private static OfflineTokenResponse? GetCacheToken(LicenseSeatClient client)
    {
        var field = typeof(LicenseSeatClient).GetField("_cache", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return ((LicenseCache)field!.GetValue(client)!).GetOfflineToken();
    }

    private OfflineTokenResponse SignToken(
        SignedBy signedBy = SignedBy.Vendor,
        long? iat = null,
        long? exp = null,
        long? licenseExpiresAt = null,
        string fingerprint = Configured)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var issued = iat ?? now - 10;
        var token = new OfflineToken
        {
            SchemaVersion = 1,
            LicenseKey = LicenseKey,
            ProductSlug = ProductSlug,
            PlanKey = "pro",
            Mode = "hardware_locked",
            SeatLimit = 1,
            Fingerprint = fingerprint,
            Iat = issued,
            Nbf = issued,
            Exp = exp ?? now + 86400,
            LicenseExpiresAt = licenseExpiresAt,
            Kid = KeyId,
            Entitlements = new List<OfflineEntitlement> { new OfflineEntitlement { Key = "pro_feature" } },
            Metadata = new Dictionary<string, object>()
        };

        var canonical = JsonSerializer.Serialize(token, TokenJsonOptions);
        var signer = new Ed25519Signer();
        if (signedBy == SignedBy.Vendor)
        {
            signer.Init(true, _privateKey);
        }
        else
        {
            var generator = new Ed25519KeyPairGenerator();
            generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
            signer.Init(true, generator.GenerateKeyPair().Private);
        }

        var bytes = Encoding.UTF8.GetBytes(canonical);
        signer.BlockUpdate(bytes, 0, bytes.Length);

        return new OfflineTokenResponse
        {
            Object = "offline_token",
            Token = token,
            Signature = new OfflineTokenSignature
            {
                Algorithm = "Ed25519",
                KeyId = KeyId,
                Value = Convert.ToBase64String(signer.GenerateSignature())
            },
            Canonical = canonical
        };
    }

    private static Task<bool> WaitFor(LicenseSeatClient client, string eventName)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Events.On(eventName, _ => completion.TrySetResult(true));
        return completion.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class UndeletableStore(ILicenseStore inner) : ILicenseStore
    {
        public string? Read(string entryName) => inner.Read(entryName);

        public void Write(string entryName, string contents) => inner.Write(entryName, contents);

        public void Delete(string entryName) => throw new IOException("locked by antivirus");
    }

    private sealed class FlakyReadStore(ILicenseStore inner, string flakyEntry, int failures) : ILicenseStore
    {
        private int _remaining = failures;

        public string? Read(string entryName)
        {
            if (entryName == flakyEntry && Interlocked.Decrement(ref _remaining) >= 0)
            {
                throw new IOException("locked by a sync client");
            }

            return inner.Read(entryName);
        }

        public void Write(string entryName, string contents) => inner.Write(entryName, contents);

        public void Delete(string entryName) => inner.Delete(entryName);
    }

    private sealed class FakeServer : IHttpClientAdapter
    {
        private readonly PersistentOfflineTests? _owner;
        private volatile bool _unreachable;

        internal FakeServer(PersistentOfflineTests owner)
        {
            _owner = owner;
        }

        private FakeServer()
        {
            _unreachable = true;
        }

        internal static FakeServer Unreachable() => new FakeServer();

        internal void GoOffline() => _unreachable = true;

        internal void GoOnline(string validationBody)
        {
            ValidationBody = validationBody;
            _unreachable = false;
        }

        internal int ActivationStatus { get; set; } = 200;

        internal HttpResponse? DeactivationResponse { get; set; }

        internal int HeartbeatStatus { get; set; } = 200;

        internal string? HeartbeatBody { get; set; }

        internal int OfflineTokenStatus { get; set; } = 200;

        internal string? OfflineTokenBody { get; set; }

        internal string? ActivationBody { get; set; }

        // After this many validation responses, the network goes away.
        internal int OfflineAfterValidations { get; set; } = int.MaxValue;

        private int _validations;

        internal string? ValidationBody { get; set; }

        internal int ValidationStatus { get; set; } = 200;

        internal SignedBy SignOfflineTokensWith { get; set; } = SignedBy.Vendor;

        internal bool HoldOfflineTokens { get; set; }

        internal string? DelayResponse { get; set; }
        internal TaskCompletionSource<bool> ResponseHeld { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> ContinueResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal bool OfflineTokensUnavailable { get; set; }

        internal TaskCompletionSource<bool> OfflineTokenRequested { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource<bool> ReleaseOfflineTokens { get; } = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        internal string? LastFingerprint { get; private set; }

        internal bool ReleasedExpectedSeat { get; private set; }

        internal ConcurrentQueue<string> Posts { get; } = new ConcurrentQueue<string>();

        internal ConcurrentQueue<string> Gets { get; } = new ConcurrentQueue<string>();

        public Task<HttpResponse> GetAsync(string url, CancellationToken cancellationToken = default)
        {
            Gets.Enqueue(url);
            if (_unreachable)
            {
                return Task.FromResult(new HttpResponse(0, "offline"));
            }

            var body = JsonSerializer.Serialize(new
            {
                @object = "signing_key",
                key_id = KeyId,
                algorithm = "Ed25519",
                public_key = _owner!._publicKey,
                created_at = "2026-01-01T00:00:00Z",
                status = "active"
            });
            return Task.FromResult(new HttpResponse(200, body));
        }

        public async Task<HttpResponse> PostAsync(string url, string jsonBody, CancellationToken cancellationToken = default)
        {
            var response = await ReplyAsync(url, jsonBody).ConfigureAwait(false);
            if (DelayResponse != null && url.EndsWith("/licenses/" + DelayResponse, StringComparison.Ordinal)
                && ResponseHeld.TrySetResult(true))
            {
#if NETFRAMEWORK
                // Framework 4.8's test helper supports only the timeout overload.
                using var registration = cancellationToken.Register(() => ContinueResponse.TrySetCanceled());
                await ContinueResponse.Task.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
#else
                await ContinueResponse.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
#endif
            }
            return response;
        }

        private async Task<HttpResponse> ReplyAsync(string url, string jsonBody)
        {
            Posts.Enqueue(url);
            if (_unreachable)
            {
                return new HttpResponse(0, "offline");
            }

            string? fingerprint;
            using (var request = JsonDocument.Parse(jsonBody))
            {
                fingerprint = request.RootElement.TryGetProperty("fingerprint", out var value) ? value.GetString() : null;
                if (url.EndsWith("/licenses/deactivate", StringComparison.Ordinal))
                {
                    ReleasedExpectedSeat = request.RootElement.GetProperty("license_key").GetString() == LicenseKey &&
                        fingerprint == Configured;
                }
            }

            if (url.EndsWith("/licenses/activate", StringComparison.Ordinal))
            {
                if (ActivationBody != null)
                {
                    return new HttpResponse(ActivationStatus, ActivationBody);
                }

                LastFingerprint = fingerprint;
                return new HttpResponse(200, TestResponses.Activation(LicenseKey, fingerprint!, ProductSlug));
            }

            if (url.EndsWith("/licenses/validate", StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref _validations) > OfflineAfterValidations)
                {
                    return new HttpResponse(0, "offline");
                }

                return new HttpResponse(ValidationStatus, ValidationBody ?? TestResponses.ValidValidation(LicenseKey, ProductSlug));
            }

            if (url.EndsWith("/licenses/heartbeat", StringComparison.Ordinal))
            {
                return new HttpResponse(HeartbeatStatus, HeartbeatBody ?? TestResponses.Heartbeat(LicenseKey, ProductSlug));
            }

            if (url.EndsWith("/licenses/deactivate", StringComparison.Ordinal))
            {
                return DeactivationResponse ?? new HttpResponse(200, TestResponses.Deactivation());
            }

            if (url.EndsWith("/licenses/offline-token", StringComparison.Ordinal))
            {
                if (OfflineTokenBody != null)
                {
                    return new HttpResponse(OfflineTokenStatus, OfflineTokenBody);
                }

                if (OfflineTokensUnavailable)
                {
                    return new HttpResponse(503, "{\"error\":{\"code\":\"unavailable\",\"message\":\"unavailable\"}}");
                }

                if (HoldOfflineTokens)
                {
                    OfflineTokenRequested.TrySetResult(true);
                    await ReleaseOfflineTokens.Task.ConfigureAwait(false);
                }

                var token = _owner!.SignToken(SignOfflineTokensWith, fingerprint: fingerprint!);
                return new HttpResponse(200, JsonSerializer.Serialize(token, TokenJsonOptions));
            }

            return new HttpResponse(404, "{\"error\":{\"code\":\"not_found\",\"message\":\"not found\"}}");
        }
    }
}
