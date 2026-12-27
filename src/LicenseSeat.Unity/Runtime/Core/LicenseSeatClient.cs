#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace LicenseSeat
{

    /// <summary>
    /// Client for interacting with the LicenseSeat API.
    /// Provides license activation, validation, deactivation, and entitlement checking.
    /// </summary>
    /// <example>
    /// <code>
    /// // Create client with API key and product slug
    /// var client = new LicenseSeatClient(new LicenseSeatClientOptions("your-api-key", "your-product"));
    ///
    /// // Activate a license
    /// var license = await client.ActivateAsync("LICENSE-KEY");
    ///
    /// // Check entitlements
    /// if (client.HasEntitlement("pro-features"))
    /// {
    ///     // Enable pro features
    /// }
    /// </code>
    /// </example>
    public sealed class LicenseSeatClient : ILicenseSeatClient
    {
        private static readonly JsonSerializerOptions OfflineJsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = false,
            MaxDepth = SecurityValidation.MaxJsonDepth,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        /// <summary>
        /// The current SDK version.
        /// </summary>
        public const string SdkVersion = "0.7.1";

        private readonly LicenseSeatClientOptions _options;
        private readonly ApiClient _apiClient;
        private readonly LicenseCache _cache;
        private readonly EventBus _eventBus;
        private readonly object _lock = new object();
        private readonly CancellationTokenSource _lifetimeCancellation = new CancellationTokenSource();
        private readonly CancellationToken _lifetimeToken;

        private Timer? _validationTimer;
        private Timer? _heartbeatTimer;
        private Timer? _connectivityTimer;
        private Timer? _offlineRefreshTimer;
        private readonly Func<DeviceInputs?> _deviceEnvironment;
        // A replaced or cleared installation supersedes pending seat changes.
        // A denial invalidates older validation, heartbeat and token work,
        // but must not cancel an in-flight upgrade to a different license.
        private int _installationGeneration;
        private int _sessionGeneration;
        // Unix seconds until which the last successful offline verification
        // holds (min of token exp, license expiry and MaxOfflineDays); 0 when
        // the current validation is not offline.
        private long _offlineAuthorityUntil;
        private int? _offlineSyncGeneration;
        private int _autoValidationRunning;
        private int _heartbeatRunning;
        private volatile bool _isOnline = true;
        private bool _disposed;

        /// <summary>
        /// Gets the event bus for subscribing to SDK events.
        /// </summary>
        public EventBus Events => _eventBus;

        /// <summary>
        /// Gets a value indicating whether the client is currently online.
        /// </summary>
        public bool IsOnline => _isOnline;

        /// <summary>
        /// Gets the current configuration options.
        /// </summary>
        public LicenseSeatClientOptions Options => _options.Clone();

        /// <summary>
        /// Creates a new LicenseSeat client with the specified options.
        /// </summary>
        /// <param name="options">Client configuration options.</param>
        public LicenseSeatClient(LicenseSeatClientOptions options)
        {
            _options = options?.Clone() ?? throw new ArgumentNullException(nameof(options));
            _options.Validate();
            _lifetimeToken = _lifetimeCancellation.Token;

            _eventBus = new EventBus();
            _deviceEnvironment = DeviceIdentifier.CurrentInputs;
            _cache = new LicenseCache(_options.StoragePrefix, _options.LicenseStore, _deviceEnvironment, _options.DeviceId, Log);

            // Use custom HTTP adapter if provided, otherwise use default
            _apiClient = _options.HttpClientAdapter != null
                ? new ApiClient(_options, _options.HttpClientAdapter)
                : new ApiClient(_options);

            // Forward network status from API client
            _apiClient.OnNetworkStatusChange += HandleNetworkStatusChange;

            if (_options.AutoInitialize)
            {
                Initialize();
            }
        }

        /// <summary>
        /// Creates a new LicenseSeat client with the specified API key and product slug.
        /// </summary>
        /// <param name="apiKey">The API key for authentication.</param>
        /// <param name="productSlug">The product slug for API requests.</param>
        public LicenseSeatClient(string apiKey, string productSlug)
            : this(new LicenseSeatClientOptions(apiKey, productSlug))
        {
        }

        /// <summary>
        /// Creates a new LicenseSeat client with a custom HTTP client adapter (for testing).
        /// </summary>
        /// <param name="options">Client configuration options.</param>
        /// <param name="httpClient">Custom HTTP client adapter.</param>
        /// <param name="deviceEnvironment">Machine facts override (tests simulate OS updates and other machines).</param>
        internal LicenseSeatClient(LicenseSeatClientOptions options, IHttpClientAdapter httpClient, Func<DeviceInputs?>? deviceEnvironment = null)
        {
            _options = options?.Clone() ?? throw new ArgumentNullException(nameof(options));
            _options.Validate();
            _lifetimeToken = _lifetimeCancellation.Token;

            _eventBus = new EventBus();
            _deviceEnvironment = deviceEnvironment ?? DeviceIdentifier.CurrentInputs;
            _cache = new LicenseCache(_options.StoragePrefix, _options.LicenseStore, _deviceEnvironment, _options.DeviceId, Log);
            _apiClient = new ApiClient(_options, httpClient);

            _apiClient.OnNetworkStatusChange += HandleNetworkStatusChange;

            if (_options.AutoInitialize)
            {
                Initialize();
            }
        }

        /// <summary>
        /// Initializes the SDK by loading cached licenses and starting auto-validation.
        /// Called automatically unless <see cref="LicenseSeatClientOptions.AutoInitialize"/> is false.
        /// </summary>
        public void Initialize()
        {
            ThrowIfDisposed();
            Log("LicenseSeat SDK initialized");

            License? cachedLicense;
            int installation;
            lock (_lock)
            {
                cachedLicense = _cache.GetLicense();
                installation = _installationGeneration;
            }
            if (cachedLicense != null)
            {
                _eventBus.Emit(LicenseSeatEvents.LicenseLoaded, cachedLicense);

                // Start auto-validation and heartbeat if API key is configured
                if (!string.IsNullOrEmpty(_options.ApiKey) &&
                    StartSessionTimers(cachedLicense.Key, installation))
                {

                    // Validate in background
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await ValidateCoreAsync(cachedLicense.Key, null, installation, _lifetimeToken)
                                .ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
                        {
                            // Client shutdown cancels background work.
                        }
                        catch (Exception)
                        {
                            Log("Background validation failed.");

                        }
                    }, _lifetimeToken);
                }
            }
        }

        /// <summary>
        /// Activates a license for this device.
        /// </summary>
        /// <param name="licenseKey">The license key to activate.</param>
        /// <param name="options">Optional activation options.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The activated license.</returns>
        /// <exception cref="ApiException">When the API request fails.</exception>
        public async Task<License> ActivateAsync(
            string licenseKey,
            ActivationOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            using var operationCancellation = CreateOperationCancellation(cancellationToken);
            var operationToken = operationCancellation.Token;

            if (string.IsNullOrWhiteSpace(licenseKey))
            {
                throw new ArgumentException("License key cannot be empty", nameof(licenseKey));
            }

            ValidateLicenseKey(licenseKey, nameof(licenseKey));

            options ??= new ActivationOptions();
            var installation = Volatile.Read(ref _installationGeneration);
            var generation = Volatile.Read(ref _sessionGeneration);
            var deviceId = ResolveActivationFingerprint(options.DeviceId, out var derivedFromOsVersion);
            ValidateFingerprint(deviceId, nameof(options));

            if (options.DeviceName != null && !SecurityValidation.IsSafeText(options.DeviceName, 1, 255))
            {
                throw new ArgumentException("Device name must be valid text no longer than 255 bytes.", nameof(options));
            }

            var request = new ActivationRequest
            {
                LicenseKey = licenseKey,
                Fingerprint = deviceId,
                DeviceName = options.DeviceName,
                Metadata = options.Metadata
            };

            _eventBus.Emit(LicenseSeatEvents.ActivationStart, new { LicenseKey = licenseKey, DeviceId = deviceId });

            try
            {
                operationToken.ThrowIfCancellationRequested();
                if (installation != Volatile.Read(ref _installationGeneration))
                {
                    throw new LicenseException("The license session changed before activation.", "superseded");
                }

                var response = await _apiClient.PostAsync<ActivationRequest, ActivationResponse>(
                    $"/products/{EncodePathSegment(_options.ProductSlug!)}/licenses/activate",
                    request,
                    operationToken
                ).ConfigureAwait(false);

                operationToken.ThrowIfCancellationRequested();
                ValidateActivationResponse(response, licenseKey, deviceId);

                // Create license from response
                var result = ActivationResult.FromResponse(response, deviceId);
                var license = result.License!;

                license.LastValidated = DateTimeOffset.UtcNow;

                lock (_lock)
                {
                    if (installation != _installationGeneration ||
                        (generation != _sessionGeneration && AppliesToCurrentDevice(licenseKey, deviceId)))
                    {
                        throw new LicenseException(
                            "The session changed during activation. Check your seats before retrying.", "superseded");
                    }

                    installation = ++_installationGeneration;
                    WithdrawOfflineAuthority();
                    _cache.ClearDenial(licenseKey);
                    _cache.SetLicense(license);
                    _cache.SetDeviceId(deviceId, derivedFromOsVersion);
                    _cache.UpdateValidation(new ValidationResult
                    {
                        Valid = true,
                        Optimistic = true,
                        ActiveEntitlements = license.ActiveEntitlements
                    }, licenseKey, deviceId);
                }

                // Start auto-validation and heartbeat
                if (!StartSessionTimers(licenseKey, installation))
                {
                    throw new LicenseException("The license session changed during activation.", "superseded");
                }

                // Sync offline assets in background only when local policy
                // explicitly grants bounded offline authority.
                if (OfflinePolicyIsEnabled())
                {
                    _ = SyncOfflineAssetsAsync(licenseKey, _lifetimeToken);
                }

                _eventBus.Emit(LicenseSeatEvents.ActivationSuccess, license);
                return license;
            }
            catch (Exception ex)
            {
                RecordIfAuthoritativeDenial(licenseKey, deviceId, generation, ex);

                _eventBus.Emit(LicenseSeatEvents.ActivationError, new { LicenseKey = licenseKey, Error = ex });
                throw;
            }
        }

        /// <summary>
        /// Validates a license.
        /// </summary>
        /// <param name="licenseKey">The license key to validate.</param>
        /// <param name="options">Optional validation options.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The validation result.</returns>
        /// <exception cref="ApiException">When the API request fails and offline fallback is not available.</exception>
        public Task<ValidationResult> ValidateAsync(
            string licenseKey,
            ValidationOptions? options = null,
            CancellationToken cancellationToken = default)
            => ValidateCoreAsync(licenseKey, options, null, cancellationToken);

        private async Task<ValidationResult> ValidateCoreAsync(
            string licenseKey,
            ValidationOptions? options,
            int? installation,
            CancellationToken cancellationToken)
        {
            using var operationCancellation = CreateOperationCancellation(cancellationToken);
            var operationToken = operationCancellation.Token;

            if (string.IsNullOrWhiteSpace(licenseKey))
            {
                throw new ArgumentException("License key cannot be empty", nameof(licenseKey));
            }

            ValidateLicenseKey(licenseKey, nameof(licenseKey));

            options ??= new ValidationOptions();
            int generation;
            string? fingerprint;
            lock (_lock)
            {
                if (installation.HasValue && installation != _installationGeneration)
                {
                    return new ValidationResult { Valid = false, Code = "superseded" };
                }
                generation = _sessionGeneration;
                fingerprint = options.DeviceId ?? _cache.GetDeviceId() ?? _options.DeviceId;
            }
            _eventBus.Emit(LicenseSeatEvents.ValidationStart, new { LicenseKey = licenseKey });
            if (generation != Volatile.Read(ref _sessionGeneration))
            {
                return new ValidationResult { Valid = false, Code = "superseded" };
            }
            try
            {
                if (fingerprint != null)
                {
                    ValidateFingerprint(fingerprint, nameof(options));
                }

                var request = new ValidationRequest
                {
                    LicenseKey = licenseKey,
                    Fingerprint = fingerprint
                };

                var response = await _apiClient.PostAsync<ValidationRequest, ValidationResponse>(
                    $"/products/{EncodePathSegment(_options.ProductSlug!)}/licenses/validate",
                    request,
                    operationToken,
                    retryable: true
                ).ConfigureAwait(false);

                operationToken.ThrowIfCancellationRequested();
                try
                {
                    ValidateValidationResponse(response, licenseKey, fingerprint);
                }
                catch
                {
                    // A denial is authoritative even when another field in the
                    // response is malformed, but only for the requesting session.
                    lock (_lock)
                    {
                        if (generation == _sessionGeneration && response.Object == "validation_result" &&
                            !response.Valid && IsAuthoritativeDenial(response.Code) && AppliesToCurrentDevice(licenseKey, fingerprint))
                        {
                            RecordAuthoritativeDenial(licenseKey, response.Code!,
                                SecurityValidation.IsSafeText(response.Message, 1, 4096) ? response.Message : null);
                        }
                    }
                    throw;
                }

                var result = new ValidationResult
                {
                    Valid = response.Valid,
                    Code = response.Code,
                    Message = response.Message,
                    Warnings = response.Warnings
                };

                // Convert LicenseData to License
                if (response.License != null)
                {
                    result.License = License.FromLicenseData(response.License, request.Fingerprint);
                    result.ActiveEntitlements = result.License.ActiveEntitlements;
                }

                var refreshToken = false;
                var stopped = false;
                lock (_lock)
                {
                    // A request sent before a reset, replacement or denial
                    // cannot authorize that newer session or clear its denial.
                    if (generation != _sessionGeneration)
                    {
                        return new ValidationResult { Valid = false, Code = _cache.GetDenial(licenseKey) ?? "superseded" };
                    }

                    // A check for another key or device is a query only.
                    if (AppliesToCurrentDevice(licenseKey, fingerprint))
                    {
                        var isCachedLicense = _cache.GetLicense() != null;
                        _cache.UpdateValidation(result, licenseKey, fingerprint);
                        if (result.Valid)
                        {
                            var wasDenied = _cache.GetDenial(licenseKey) != null;
                            _cache.ClearDenial(licenseKey);
                            if (isCachedLicense)
                            {
                                if (wasDenied)
                                {
                                    StartOfflineRefresh(licenseKey);
                                }

                                // Only this license's own validation replaces its
                                // offline deadline and server-reported expiry.
                                Interlocked.Exchange(ref _offlineAuthorityUntil, 0);
                                _cache.SetServerLicenseExpiry(licenseKey, response.License?.ExpiresAt == null
                                    ? 0
                                    : RequireTimestamp(response.License.ExpiresAt, "license expiry timestamp").ToUnixTimeSeconds());
                                refreshToken = OfflineTokenNeedsRefresh(licenseKey);
                            }
                            _cache.SetLastSeenTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        }
                        else
                        {
                            if (IsAuthoritativeDenial(result.Code))
                            {
                                RecordAuthoritativeDenial(licenseKey, result.Code!, result.Message);
                            }
                            else
                            {
                                // Retire the rejected token even across a restart.
                                WithdrawOfflineAuthority();
                                if (isCachedLicense)
                                {
                                    // Retire through the online rejection, even if a cached
                                    // token is absent or its unsigned issue time was edited.
                                    // The denial also covers a server clock ahead of ours
                                    // until a matching online success lifts it.
                                    _cache.SetDenial(licenseKey, "no_offline_license");
                                    _cache.RetireTokensIssuedAtOrBefore(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                                }
                                _cache.ClearOfflineToken();
                            }
                            StopSessionTimers();
                            stopped = true;
                        }
                    }
                }

                _eventBus.Emit(result.Valid ? LicenseSeatEvents.ValidationSuccess : LicenseSeatEvents.ValidationFailed, result);
                if (stopped) _eventBus.Emit(LicenseSeatEvents.AutoValidationStopped, null);
                if (refreshToken) _ = SyncOfflineAssetsAsync(licenseKey, _lifetimeToken);
                return result;
            }
            catch (Exception ex)
            {
                // A subscriber may read status or start another operation immediately.
                RecordIfAuthoritativeDenial(licenseKey, fingerprint, generation, ex);
                _eventBus.Emit(LicenseSeatEvents.ValidationError, new { LicenseKey = licenseKey, Error = ex });
                if (ex is ApiException apiError && (apiError.StatusCode == 401 || apiError.StatusCode == 403))
                {
                    _eventBus.Emit(LicenseSeatEvents.ValidationAuthFailed, new
                    {
                        LicenseKey = licenseKey,
                        Error = ex,
                        Cached = _cache.GetLicense() != null
                    });
                }

                if (ShouldFallbackToOffline(ex))
                {
                    operationToken.ThrowIfCancellationRequested();
                    var offlineResult = await VerifyCachedOfflineAsync(licenseKey, options.DeviceId, generation).ConfigureAwait(false);
                    var stopped = false;
                    lock (_lock)
                    {
                        if (generation != _sessionGeneration)
                        {
                            return ValidationResult.OfflineResult(false, _cache.GetDenial(licenseKey) ?? "superseded");
                        }
                        if (AppliesToCurrentDevice(licenseKey, fingerprint))
                        {
                            _cache.UpdateValidation(offlineResult, licenseKey, fingerprint);
                            if (!offlineResult.Valid)
                            {
                                StopSessionTimers(keepNetworkRecheck: true);
                                stopped = true;
                            }
                        }
                    }

                    _eventBus.Emit(offlineResult.Valid ? LicenseSeatEvents.ValidationOfflineSuccess :
                        LicenseSeatEvents.ValidationOfflineFailed, offlineResult);
                    if (stopped) _eventBus.Emit(LicenseSeatEvents.AutoValidationStopped, null);
                    return offlineResult;
                }

                throw;
            }
        }

        /// <summary>
        /// Deactivates the current license.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <exception cref="LicenseException">When no active license is found.</exception>
        /// <exception cref="ApiException">When the API request fails.</exception>
        public async Task DeactivateAsync(CancellationToken cancellationToken = default)
        {
            using var operationCancellation = CreateOperationCancellation(cancellationToken);
            var operationToken = operationCancellation.Token;
            int installation;
            License? license;
            lock (_lock)
            {
                installation = _installationGeneration;
                license = _cache.GetLicense();
            }
            if (license == null)
            {
                throw LicenseException.NoActiveLicense();
            }

            // Subscribers receive a mutable notification. Capture the requested
            // seat first and abandon the request if a subscriber resets the SDK.
            var request = new DeactivationRequest
            {
                LicenseKey = license.Key,
                Fingerprint = license.DeviceId
            };
            _eventBus.Emit(LicenseSeatEvents.DeactivationStart, license);

            try
            {
                operationToken.ThrowIfCancellationRequested();
                if (installation != Volatile.Read(ref _installationGeneration))
                {
                    throw new LicenseException("The license session changed before deactivation.", "superseded");
                }

                ValidateLicenseKey(request.LicenseKey, "cached license key");
                ValidateFingerprint(request.Fingerprint, "cached device fingerprint");

                var response = await _apiClient.PostAsync<DeactivationRequest, DeactivationResponse>(
                    $"/products/{EncodePathSegment(_options.ProductSlug!)}/licenses/deactivate",
                    request,
                    operationToken
                ).ConfigureAwait(false);

                operationToken.ThrowIfCancellationRequested();
                ValidateDeactivationResponse(response);

                CompleteDeactivation(installation);
            }
            catch (ApiException ex) when (ShouldTreatDeactivationAsSuccess(ex))
            {
                operationToken.ThrowIfCancellationRequested();
                // The server confirmed the requested activation is already gone.
                CompleteDeactivation(installation);
            }
            catch (Exception ex)
            {
                _eventBus.Emit(LicenseSeatEvents.DeactivationError, new { Error = ex, License = license });
                throw;
            }
        }

        /// <summary>
        /// Gets the current license status.
        /// </summary>
        /// <returns>The current license status.</returns>
        public LicenseStatus GetStatus()
        {
            ThrowIfDisposed();
            var license = GetCurrentLicense();
            if (license == null)
            {
                return LicenseStatus.Inactive();
            }

            var validation = license.Validation;
            if (validation == null)
            {
                return LicenseStatus.Pending();
            }

            if (!validation.Valid)
            {
                if (validation.Offline)
                {
                    return LicenseStatus.OfflineInvalid(validation.Code ?? "License invalid (offline)");
                }
                return LicenseStatus.Invalid(validation.Message ?? "License invalid");
            }

            var details = new LicenseStatusDetails
            {
                Key = license.Key,
                DeviceId = license.DeviceId,
                ActivatedAt = license.ActivatedAt,
                LastValidated = license.LastValidated,
                Entitlements = validation.ActiveEntitlements?.FindAll(entry => entry.IsActive) ?? new List<Entitlement>()
            };

            if (validation.Offline)
            {
                return LicenseStatus.OfflineValid(details);
            }

            return LicenseStatus.Active(details);
        }

        /// <summary>
        /// Gets the current cached license.
        /// </summary>
        /// <returns>The cached license, or null if none.</returns>
        public License? GetCurrentLicense()
        {
            ThrowIfDisposed();
            var license = _cache.GetLicense();
            var validation = license?.Validation;
            if (license != null && validation != null && validation.Valid &&
                (OfflineAuthorityLapsed(validation) || (!validation.Offline && license.IsExpired)))
            {
                // Cache reads return a defensive copy. Preserve the identity
                // for renewal and deactivation, but never project expired access.
                validation.Valid = false;
                validation.Code = "expired";
                validation.Message = "License expired";
                validation.ActiveEntitlements = null;
                validation.License = null;
                license.ActiveEntitlements = null;
                license.Status = "expired";
            }
            return license;
        }

        /// <summary>
        /// Checks if a specific entitlement is active.
        /// </summary>
        /// <param name="entitlementKey">The entitlement key to check.</param>
        /// <returns>The entitlement status.</returns>
        public EntitlementStatus CheckEntitlement(string entitlementKey)
        {
            ThrowIfDisposed();
            var license = GetCurrentLicense();
            if (license == null || license.Validation == null || !license.Validation.Valid)
            {
                // An invalid validation grants no entitlements, whatever the
                // rejected response listed.
                return EntitlementStatus.NoLicense();
            }

            var entitlements = license.Validation.ActiveEntitlements ?? license.ActiveEntitlements;
            if (entitlements == null)
            {
                return EntitlementStatus.NotFound();
            }

            var entitlement = entitlements.Find(e => e.Key == entitlementKey);
            if (entitlement == null)
            {
                return EntitlementStatus.NotFound();
            }

            if (entitlement.IsExpired)
            {
                return EntitlementStatus.Expired(entitlement);
            }

            return EntitlementStatus.ActiveStatus(entitlement);
        }

        /// <summary>
        /// Checks if a specific entitlement is active (simple boolean version).
        /// </summary>
        /// <param name="entitlementKey">The entitlement key to check.</param>
        /// <returns>True if the entitlement is active, false otherwise.</returns>
        public bool HasEntitlement(string entitlementKey)
        {
            return CheckEntitlement(entitlementKey).Active;
        }

        /// <summary>
        /// Resets the SDK state and clears all cached data.
        /// </summary>
        public void Reset()
        {
            ThrowIfDisposed();
            lock (_lock)
            {
                _installationGeneration++;
                WithdrawOfflineAuthority();
                _cache.Clear();
                StopSessionTimers();
            }
            _eventBus.Emit(LicenseSeatEvents.AutoValidationStopped, null);
            _eventBus.Emit(LicenseSeatEvents.SdkReset, null);
        }

        /// <summary>
        /// Purges any cached license and related offline assets without making a server call.
        /// Useful when responding to logout events or license revocation notifications.
        /// </summary>
        public void PurgeCachedLicense() => Reset();

        /// <summary>
        /// Tests the configured API credential using a protected, side-effect-free endpoint.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>True if the API is healthy.</returns>
        public async Task<bool> TestAuthAsync(CancellationToken cancellationToken = default)
        {
            using var operationCancellation = CreateOperationCancellation(cancellationToken);
            var operationToken = operationCancellation.Token;

            if (string.IsNullOrWhiteSpace(_options.ApiKey))
            {
                throw ConfigurationException.ApiKeyRequired();
            }

            _eventBus.Emit(LicenseSeatEvents.AuthTestStart, null);

            try
            {
                var response = await _apiClient.GetAsync<AuthResponse>("/auth", operationToken).ConfigureAwait(false);
                operationToken.ThrowIfCancellationRequested();
                if (response.Object != "authentication" || !response.Authenticated || response.Scope != "licenses:validate")
                {
                    throw InvalidResponse("Authentication endpoint returned inconsistent data.");
                }

                RequireTimestamp(response.Timestamp, "authentication timestamp");
                _eventBus.Emit(LicenseSeatEvents.AuthTestSuccess, null);
                return true;
            }
            catch (Exception ex)
            {
                _eventBus.Emit(LicenseSeatEvents.AuthTestError, new { Error = ex });
                throw;
            }
        }

        /// <summary>
        /// Sends a heartbeat for the current active license.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        public Task HeartbeatAsync(CancellationToken cancellationToken = default)
            => HeartbeatCoreAsync(null, cancellationToken);

        private async Task HeartbeatCoreAsync(int? installation, CancellationToken cancellationToken)
        {
            using var operationCancellation = CreateOperationCancellation(cancellationToken);
            var operationToken = operationCancellation.Token;
            int generation;
            License? license;
            lock (_lock)
            {
                if (installation.HasValue && installation != _installationGeneration)
                {
                    return;
                }
                generation = _sessionGeneration;
                license = _cache.GetLicense();
            }
            if (license == null)
            {
                Log("No active license for heartbeat");
                return;
            }

            var deviceId = license.DeviceId;
            ValidateLicenseKey(license.Key, "cached license key");
            ValidateFingerprint(deviceId, "cached device fingerprint");
            var request = new HeartbeatRequest { LicenseKey = license.Key, Fingerprint = deviceId };

            try
            {
                var response = await _apiClient.PostAsync<HeartbeatRequest, HeartbeatResponse>(
                    $"/products/{EncodePathSegment(_options.ProductSlug!)}/licenses/heartbeat",
                    request,
                    operationToken
                ).ConfigureAwait(false);

                operationToken.ThrowIfCancellationRequested();
                ValidateHeartbeatResponse(response, license.Key);

                _eventBus.Emit(LicenseSeatEvents.HeartbeatSuccess);
                Log("Heartbeat sent successfully");
            }
            catch (Exception ex)
            {
                RecordIfAuthoritativeDenial(license.Key, deviceId, generation, ex);
                _eventBus.Emit(LicenseSeatEvents.HeartbeatError, new { Error = ex });
                throw;
            }
        }

        // ============================================================
        // Auto-Validation
        // ============================================================

        // Bind each callback to the installation it was scheduled for. If a
        // subscriber resets or replaces it, that callback cannot run for the next one.
        private bool StartSessionTimers(string licenseKey, int installation)
        {
            bool scheduled;
            lock (_lock)
            {
                if (_disposed || installation != _installationGeneration ||
                    _cache.GetLicense()?.Key != licenseKey)
                {
                    return false;
                }

                StopSessionTimers();
                var validate = _options.AutoValidateInterval > TimeSpan.Zero;
                var heartbeat = _options.HeartbeatInterval > TimeSpan.Zero;
                if (!_isOnline)
                {
                    // Keep disabled checks off. A successful response restores
                    // the regular timers through HandleNetworkStatusChange.
                    if (validate || heartbeat)
                    {
                        _connectivityTimer = new Timer(
                            _ => _ = validate
                                ? PerformAutoValidationAsync(licenseKey, installation)
                                : PerformHeartbeatAsync(installation),
                            null, _options.NetworkRecheckInterval, _options.NetworkRecheckInterval);
                    }
                    return true;
                }

                if (validate)
                {
                    _validationTimer = new Timer(
                        _ => _ = PerformAutoValidationAsync(licenseKey, installation),
                        null, _options.AutoValidateInterval, _options.AutoValidateInterval);
                }
                if (heartbeat)
                {
                    _heartbeatTimer = new Timer(
                        _ => _ = PerformHeartbeatAsync(installation),
                        null, _options.HeartbeatInterval, _options.HeartbeatInterval);
                }
                StartOfflineRefresh(licenseKey);
                scheduled = validate;
            }

            if (scheduled)
            {
                _eventBus.Emit(LicenseSeatEvents.AutoValidationCycle, new
                {
                    NextRunAt = DateTimeOffset.UtcNow.Add(_options.AutoValidateInterval)
                });
            }
            return installation == Volatile.Read(ref _installationGeneration) && !_disposed;
        }

        private async Task PerformAutoValidationAsync(string licenseKey, int installation)
        {
            if (_lifetimeToken.IsCancellationRequested || Interlocked.Exchange(ref _autoValidationRunning, 1) != 0)
            {
                return;
            }

            try
            {
                await ValidateCoreAsync(licenseKey, null, installation, _lifetimeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Log("Auto-validation failed.");
                _eventBus.Emit(LicenseSeatEvents.ValidationAutoFailed, new { LicenseKey = licenseKey, Error = ex });
            }

            finally
            {
                Volatile.Write(ref _autoValidationRunning, 0);
            }

            if (!_lifetimeToken.IsCancellationRequested && _isOnline &&
                installation == Volatile.Read(ref _installationGeneration))
            {
                _eventBus.Emit(LicenseSeatEvents.AutoValidationCycle, new
                {
                    NextRunAt = DateTimeOffset.UtcNow.Add(_options.AutoValidateInterval)
                });
            }
        }

        // ============================================================
        // Heartbeat Timer
        // ============================================================

        private void StopHeartbeat()
        {
            lock (_lock)
            {
                _heartbeatTimer?.Dispose();
                _heartbeatTimer = null;
            }
        }

        private async Task PerformHeartbeatAsync(int installation)
        {
            if (_lifetimeToken.IsCancellationRequested || Interlocked.Exchange(ref _heartbeatRunning, 1) != 0)
            {
                return;
            }

            try
            {
                await HeartbeatCoreAsync(installation, _lifetimeToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
            {
                // Client shutdown cancels background work.
            }
            catch (Exception)
            {
                Log("Heartbeat timer failed.");
            }
            finally
            {
                Volatile.Write(ref _heartbeatRunning, 0);
            }
        }

        // ============================================================
        // Offline Support
        // ============================================================

        private async Task SyncOfflineAssetsAsync(string licenseKey, CancellationToken cancellationToken)
        {
            if (!OfflinePolicyIsEnabled() || cancellationToken.IsCancellationRequested)
            {
                return;
            }

            int generation;
            string? fingerprint;
            lock (_lock)
            {
                generation = _sessionGeneration;
                var license = _cache.GetLicense();
                if (_offlineSyncGeneration == generation || license?.Key != licenseKey ||
                    _cache.GetDenial(licenseKey) != null)
                {
                    return;
                }
                fingerprint = license.DeviceId;
                _offlineSyncGeneration = generation;
            }

            try
            {
                await SyncOfflineAssetsOnceAsync(licenseKey, fingerprint, generation, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    if (_offlineSyncGeneration == generation) _offlineSyncGeneration = null;
                }
            }
        }

        private async Task SyncOfflineAssetsOnceAsync(
            string licenseKey, string? fingerprint, int generation, CancellationToken cancellationToken)
        {
            try
            {
                var offlineToken = await GetOfflineTokenAsync(licenseKey, fingerprint, generation, cancellationToken).ConfigureAwait(false);
                var keyId = offlineToken.Signature!.KeyId!;
                var publicKey = ResolveTrustedPublicKey(keyId);
                var fetchedKey = false;
                if (publicKey == null)
                {
                    publicKey = await GetSigningKeyAsync(keyId, cancellationToken).ConfigureAwait(false);
                    fetchedKey = true;
                }

                if (!Ed25519Verifier.VerifyCanonical(publicKey, offlineToken.Signature.Value!, offlineToken.Canonical!))
                {
                    throw CryptoException.SignatureInvalid();
                }

                cancellationToken.ThrowIfCancellationRequested();

                lock (_lock)
                {
                    // Reset, deactivation, a rejection or a newer activation
                    // since this sync started: its token must not be written back.
                    if (generation != _sessionGeneration || _cache.GetDenial(licenseKey) != null)
                    {
                        Log("Discarding an offline token fetched for a superseded session.");
                        return;
                    }

                    if (fetchedKey)
                    {
                        _cache.SetPublicKey(keyId, publicKey);
                    }

                    _cache.SetOfflineToken(offlineToken);
                    // The token was obtained online just now: that is a trusted
                    // time, and the persisted token is never restored without it.
                    _cache.SetLastSeenTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                }

                _eventBus.Emit(LicenseSeatEvents.OfflineLicenseReady, new
                {
                    KeyId = keyId,
                    ExpiresAt = offlineToken.Token?.Exp
                });
            }
            catch (OperationCanceledException) when (_lifetimeToken.IsCancellationRequested)
            {
                // Client shutdown cancels background synchronization.
            }
            catch (Exception)
            {
                Log("Failed to sync offline assets.");
            }
        }

        private async Task<OfflineTokenResponse> GetOfflineTokenAsync(
            string licenseKey, string? fingerprint, int generation, CancellationToken cancellationToken)
        {
            _eventBus.Emit(LicenseSeatEvents.OfflineLicenseFetching, new { LicenseKey = licenseKey });

            try
            {
                var request = new OfflineTokenRequest
                {
                    LicenseKey = licenseKey,
                    Fingerprint = fingerprint
                };

                ValidateLicenseKey(licenseKey, nameof(licenseKey));
                if (request.Fingerprint == null)
                {
                    throw InvalidResponse("Cannot request an offline token without an activated device fingerprint.");
                }

                ValidateFingerprint(request.Fingerprint, "cached device fingerprint");

                var response = await _apiClient.PostAsync<OfflineTokenRequest, OfflineTokenResponse>(
                    $"/products/{EncodePathSegment(_options.ProductSlug!)}/licenses/offline-token",
                    request,
                    cancellationToken
                ).ConfigureAwait(false);

                ValidateOfflineTokenEnvelope(response, licenseKey, request.Fingerprint);

                _eventBus.Emit(LicenseSeatEvents.OfflineLicenseFetched, new { LicenseKey = licenseKey, Data = response });
                return response;
            }
            catch (Exception ex)
            {
                RecordIfAuthoritativeDenial(licenseKey, fingerprint, generation, ex);
                _eventBus.Emit(LicenseSeatEvents.OfflineLicenseFetchError, new { LicenseKey = licenseKey, Error = ex });
                throw;
            }
        }

        private async Task<string> GetSigningKeyAsync(string keyId, CancellationToken cancellationToken)
        {
            if (!SecurityValidation.IsSafeIdentifier(keyId, 1, 255, allowColon: true))
            {
                throw new CryptoException("Signing key ID is invalid.", CryptoException.InvalidKeyCode);
            }

            var response = await _apiClient.GetAsync<SigningKeyResponse>(
                $"/signing_keys/{EncodePathSegment(keyId)}",
                cancellationToken
            ).ConfigureAwait(false);

            if (response.Object != "signing_key" ||
                response.Algorithm != "Ed25519" ||
                response.Status != "active" ||
                !Ed25519Verifier.ConstantTimeEquals(response.KeyId, keyId) ||
                string.IsNullOrEmpty(response.PublicKey))
            {
                throw new CryptoException("Signing key response is invalid or does not match the requested key.", CryptoException.NoPublicKeyCode);
            }

            ValidatePublicKey(response.PublicKey!);

            return response.PublicKey!;
        }

        /// <summary>Test hook: runs after the denial check, before the result is published.</summary>
        internal Action? OfflineVerificationTestHook { get; set; }

        private Task<ValidationResult> VerifyCachedOfflineAsync(string licenseKey, string? requestedFingerprint, int generation)
        {
            if (!OfflinePolicyIsEnabled())
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "offline_disabled"));
            }

            // The server's latest authoritative denial is the current decision;
            // the offline grant never overrides it.
            var denial = _cache.GetDenial(licenseKey);
            if (denial != null)
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, denial));
            }

            OfflineVerificationTestHook?.Invoke();

            var offlineToken = _cache.GetOfflineToken();
            if (offlineToken == null)
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "no_offline_license"));
            }

            var cachedLicense = _cache.GetLicense();
            if (cachedLicense == null)
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "no_license"));
            }

            // The token must authorize the license and device that were asked
            // about, not merely whatever the cache holds.
            if (!Ed25519Verifier.ConstantTimeEquals(cachedLicense.Key, licenseKey))
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "license_mismatch"));
            }

            var fingerprint = _cache.GetDeviceId();
            if (string.IsNullOrEmpty(fingerprint) ||
                (requestedFingerprint != null && !Ed25519Verifier.ConstantTimeEquals(requestedFingerprint, fingerprint)))
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "device_mismatch"));
            }

            try
            {
                ValidateOfflineTokenEnvelope(offlineToken, licenseKey, fingerprint!);
            }
            catch (CryptoException ex)
            {
                Log("Offline token structure validation failed.");
                return Task.FromResult(ValidationResult.OfflineResult(false, ex.ErrorCode ?? "token_invalid"));
            }
            catch (Exception ex) when (ex is NullReferenceException || ex is InvalidOperationException ||
                                       ex is ArgumentException || ex is JsonException)
            {
                // Malformed restored content must fail closed, never throw.
                Log("Offline token content is malformed.");
                return Task.FromResult(ValidationResult.OfflineResult(false, "token_invalid"));
            }

            var now = DateTimeOffset.UtcNow;
            var nowUnix = now.ToUnixTimeSeconds();
            var token = offlineToken.Token!;

            if (token.Exp <= nowUnix)
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "expired"));
            }

            var maxClockSkewSeconds = checked((long)_options.MaxClockSkew.TotalSeconds);
            if (token.Iat > nowUnix + maxClockSkewSeconds || token.Nbf > nowUnix + maxClockSkewSeconds)
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "not_yet_valid"));
            }

            var serverLicenseExpiresAt = _cache.GetServerLicenseExpiry(licenseKey);
            if ((token.LicenseExpiresAt.HasValue && token.LicenseExpiresAt.Value <= nowUnix) ||
                (serverLicenseExpiresAt > 0 && serverLicenseExpiresAt <= nowUnix))
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "license_expired"));
            }

            var maxOfflineSeconds = checked((long)_options.MaxOfflineDays * 24L * 60L * 60L);
            if (nowUnix - token.Iat >= maxOfflineSeconds)
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "grace_period_expired"));
            }

            var keyId = offlineToken.Signature!.KeyId!;
            var publicKey = ResolveTrustedPublicKey(keyId);
            if (string.IsNullOrEmpty(publicKey))
            {
                return Task.FromResult(ValidationResult.OfflineResult(false, "no_public_key"));
            }

            try
            {
                ValidatePublicKey(publicKey!);
                if (!Ed25519Verifier.VerifyCanonical(
                        publicKey!,
                        offlineToken.Signature.Value!,
                        offlineToken.Canonical!))
                {
                    return Task.FromResult(ValidationResult.OfflineResult(false, "signature_invalid"));
                }
            }
            catch (CryptoException ex)
            {
                Log("Cryptographic offline verification failed.");
                return Task.FromResult(ValidationResult.OfflineResult(false, ex.ErrorCode ?? "crypto_error"));
            }

            // Clock tamper detection, against the freshest persisted floor
            // (another instance or process may have advanced it).
            var lastSeenTimestamp = _cache.RefreshLastSeenTimestamp();
            if (lastSeenTimestamp > 0)
            {
                // If current time is significantly behind the last seen time, clock may have been tampered
                if (nowUnix + maxClockSkewSeconds < lastSeenTimestamp)
                {
                    Log($"Possible clock tampering detected: now={nowUnix}, lastSeen={lastSeenTimestamp}, maxSkew={maxClockSkewSeconds}");
                    return Task.FromResult(ValidationResult.OfflineResult(false, "clock_tamper"));
                }
            }

            // Update last seen timestamp for clock tamper detection
            _cache.SetLastSeenTimestamp(nowUnix);

            var authorityUntil = Math.Min(token.Exp, token.Iat + maxOfflineSeconds);
            if (token.LicenseExpiresAt.HasValue)
            {
                authorityUntil = Math.Min(authorityUntil, token.LicenseExpiresAt.Value);
            }

            if (serverLicenseExpiresAt > 0)
            {
                authorityUntil = Math.Min(authorityUntil, serverLicenseExpiresAt);
            }

            lock (_lock)
            {
                // A denial, rejection, reset or new activation since this
                // verification began wins: never publish over it.
                if (generation != _sessionGeneration)
                {
                    return Task.FromResult(ValidationResult.OfflineResult(false, _cache.GetDenial(licenseKey) ?? "superseded"));
                }

                // The verified token was cloned before the persisted floor was
                // refreshed. A different instance may already have retired it.
                if (_cache.IsRetired(token.Iat))
                {
                    Interlocked.Exchange(ref _offlineAuthorityUntil, 0);
                    return Task.FromResult(ValidationResult.OfflineResult(false, "no_offline_license"));
                }

                Interlocked.Exchange(ref _offlineAuthorityUntil, authorityUntil);
            }

            // Parse entitlements from offline token
            var entitlements = ParseEntitlementsFromOfflineToken(token, nowUnix);

            // All checks passed
            return Task.FromResult(ValidationResult.OfflineResult(true, entitlements: entitlements));
        }

        private static List<Entitlement>? ParseEntitlementsFromOfflineToken(OfflineToken token, long nowUnix)
        {
            if (token.Entitlements == null || token.Entitlements.Count == 0)
            {
                return null;
            }

            var entitlements = new System.Collections.Generic.List<Entitlement>();
            foreach (var oe in token.Entitlements)
            {
                if (oe.ExpiresAt.HasValue && oe.ExpiresAt.Value <= nowUnix)
                {
                    continue;
                }

                DateTimeOffset? expiresAt = null;
                if (oe.ExpiresAt.HasValue)
                {
                    expiresAt = DateTimeOffset.FromUnixTimeSeconds(oe.ExpiresAt.Value);
                }

                entitlements.Add(new Entitlement
                {
                    Key = oe.Key!,
                    ExpiresAt = expiresAt
                });
            }

            return entitlements.Count > 0 ? entitlements : null;
        }

        private void StopOfflineRefresh()
        {
            lock (_lock)
            {
                _offlineRefreshTimer?.Dispose();
                _offlineRefreshTimer = null;
            }
        }

        private void StartOfflineRefresh(string licenseKey)
        {
            lock (_lock)
            {
                _offlineRefreshTimer?.Dispose();
                _offlineRefreshTimer = null;

                if (_disposed || _lifetimeToken.IsCancellationRequested || !OfflinePolicyIsEnabled() ||
                    _cache.GetDenial(licenseKey) != null)
                {
                    return;
                }

                _offlineRefreshTimer = new Timer(
                    _ => _ = PerformOfflineRefreshAsync(licenseKey),
                    null,
                    _options.OfflineLicenseRefreshInterval,
                    _options.OfflineLicenseRefreshInterval
                );
            }
        }

        private async Task PerformOfflineRefreshAsync(string licenseKey)
        {
            await SyncOfflineAssetsAsync(licenseKey, _lifetimeToken).ConfigureAwait(false);
        }

        // ============================================================
        // Helpers
        // ============================================================

        private void ValidateActivationResponse(ActivationResponse response, string licenseKey, string fingerprint)
        {
            if (response.Object != "activation" || response.License == null)
            {
                throw InvalidResponse("Activation response is missing its required object or license.");
            }

            if (!Ed25519Verifier.ConstantTimeEquals(response.LicenseKey, licenseKey) ||
                !Ed25519Verifier.ConstantTimeEquals(response.Fingerprint ?? response.DeviceId, fingerprint))
            {
                throw InvalidResponse("Activation response does not match the requested license and device.");
            }

            RequireTimestamp(response.ActivatedAt, "activation timestamp");
            ValidateLicenseData(response.License, licenseKey, requireActive: true);
        }

        private void ValidateValidationResponse(ValidationResponse response, string licenseKey, string? fingerprint)
        {
            // A denial may arrive without a license payload; it is still the
            // server's decision and must be recorded, not discarded.
            var licenseOptional = !response.Valid && (IsAuthoritativeDenial(response.Code) ||
                (response.Code != null && InactiveCodes.Contains(response.Code)));
            if (response.Object != "validation_result" || (response.License == null && !licenseOptional))
            {
                throw InvalidResponse("Validation response is missing its required object or license.");
            }

            if (response.License != null)
            {
                ValidateLicenseData(response.License, licenseKey, requireActive: response.Valid);
                if (response.License.StartsAt == null && response.Activation != null)
                {
                    throw InvalidResponse("An unused license cannot have an activation.");
                }
            }

            if (!response.Valid && !SecurityValidation.IsSafeIdentifier(response.Code, 1, 128))
            {
                throw InvalidResponse("Invalid validation responses must include a bounded error code.");
            }

            if (response.Message != null && !SecurityValidation.IsSafeText(response.Message, 1, 4096))
            {
                throw InvalidResponse("Validation response contains an invalid message.");
            }

            if (response.Warnings != null)
            {
                if (response.Warnings.Count > 100)
                {
                    throw InvalidResponse("Validation response contains too many warnings.");
                }

                foreach (var warning in response.Warnings)
                {
                    if (!SecurityValidation.IsSafeIdentifier(warning.Code, 1, 128) ||
                        !SecurityValidation.IsSafeText(warning.Message, 1, 4096))
                    {
                        throw InvalidResponse("Validation response contains an invalid warning.");
                    }
                }
            }

            if (response.Activation != null)
            {
                if (fingerprint == null ||
                    !Ed25519Verifier.ConstantTimeEquals(
                        response.Activation.Fingerprint ?? response.Activation.DeviceId,
                        fingerprint) ||
                    !Ed25519Verifier.ConstantTimeEquals(response.Activation.LicenseKey, licenseKey))
                {
                    throw InvalidResponse("Validation activation does not match the requested license and device.");
                }

                RequireTimestamp(response.Activation.ActivatedAt, "validation activation timestamp");
            }
        }

        private void ValidateDeactivationResponse(DeactivationResponse response)
        {
            if (response.Object != "deactivation")
            {
                throw InvalidResponse("Deactivation response has an invalid object type.");
            }

            RequireTimestamp(response.DeactivatedAt, "deactivation timestamp");
        }

        private void ValidateHeartbeatResponse(HeartbeatResponse response, string licenseKey)
        {
            if (response.Object != "heartbeat" || response.License == null || response.ReceivedAt == default)
            {
                throw InvalidResponse("Heartbeat response is incomplete.");
            }

            if (response.ReceivedAt > DateTimeOffset.UtcNow.Add(_options.MaxClockSkew))
            {
                throw InvalidResponse("Heartbeat response timestamp is unreasonably far in the future.");
            }

            ValidateLicenseData(response.License, licenseKey, requireActive: true);
        }

        private void ValidateLicenseData(LicenseData data, string expectedLicenseKey, bool requireActive)
        {
            if (data.Object != "license" ||
                !Ed25519Verifier.ConstantTimeEquals(data.Key, expectedLicenseKey) ||
                !SecurityValidation.IsSafeIdentifier(data.Status, 1, 32) ||
                !SecurityValidation.IsSafeIdentifier(data.Mode, 1, 64) ||
                !SecurityValidation.IsSafeIdentifier(data.PlanKey, 1, 255) ||
                data.Product?.Object != "product" ||
                !string.Equals(data.Product.Slug, _options.ProductSlug, StringComparison.Ordinal))
            {
                throw InvalidResponse("License response contains missing or inconsistent identity claims.");
            }

            switch (data.Status)
            {
                case "active":
                case "revoked":
                case "canceled":
                case "expired":
                case "pending":
                case "not_started":
                case "suspended":
                    break;
                default:
                    throw InvalidResponse("License response contains an unsupported status.");
            }

            switch (data.Mode)
            {
                case "hardware_locked":
                case "floating":
                case "named_user":
                    break;
                default:
                    throw InvalidResponse("License response contains an unsupported mode.");
            }

            if (data.SeatLimit.HasValue && (data.SeatLimit.Value < 1 || data.SeatLimit.Value > 1_000_000))
            {
                throw InvalidResponse("License response contains an invalid seat limit.");
            }

            if (data.ActiveSeats < 0 ||
                (data.SeatLimit.HasValue && data.ActiveSeats > data.SeatLimit.Value))
            {
                throw InvalidResponse("License response contains an invalid active seat count.");
            }

            // A term can be revoked, suspended or canceled before the first
            // activation. Only a negative decision may omit both dates.
            if (data.Status == "not_started" ||
                (data.StartsAt == null && (data.Status == "revoked" || data.Status == "suspended" || data.Status == "canceled")))
            {
                if (requireActive || data.StartsAt != null || data.ExpiresAt != null ||
                    data.ActiveSeats != 0 || data.ActiveEntitlements?.Count > 0)
                {
                    throw InvalidResponse("An unused license cannot grant access or have an active term.");
                }

                return;
            }

            var startsAt = RequireTimestamp(data.StartsAt, "license start timestamp");
            DateTimeOffset? expiresAt = null;
            if (data.ExpiresAt != null)
            {
                expiresAt = RequireTimestamp(data.ExpiresAt, "license expiry timestamp");
                if (expiresAt <= startsAt)
                {
                    throw InvalidResponse("License response contains an inconsistent validity window.");
                }
            }

            if (requireActive)
            {
                var now = DateTimeOffset.UtcNow;
                if (data.Status != "active" || startsAt > now || (expiresAt.HasValue && expiresAt.Value <= now))
                {
                    throw InvalidResponse("Server marked a license valid without an active validity window.");
                }
            }

            ValidateEntitlements(data.ActiveEntitlements);
        }

        private static void ValidateEntitlements(List<EntitlementData>? entitlements)
        {
            if (entitlements == null)
            {
                return;
            }

            if (entitlements.Count > 500)
            {
                throw InvalidResponse("License response contains too many entitlements.");
            }

            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entitlement in entitlements)
            {
                if (!SecurityValidation.IsSafeIdentifier(entitlement.Key, 1, 100) ||
                    !keys.Add(entitlement.Key!))
                {
                    throw InvalidResponse("License response contains an invalid or duplicate entitlement.");
                }

                if (entitlement.ExpiresAt != null)
                {
                    RequireTimestamp(entitlement.ExpiresAt, "entitlement expiry timestamp");
                }
            }
        }

        private void ValidateOfflineTokenEnvelope(
            OfflineTokenResponse response,
            string expectedLicenseKey,
            string expectedFingerprint)
        {
            var token = response.Token;
            var signature = response.Signature;
            if (response.Object != "offline_token" ||
                token == null ||
                signature == null ||
                response.AdditionalData?.Count > 0 ||
                token.AdditionalData?.Count > 0 ||
                signature.AdditionalData?.Count > 0 ||
                !SecurityValidation.IsSafeText(response.Canonical, 2, SecurityValidation.MaxCanonicalJsonBytes))
            {
                throw new CryptoException("Offline token envelope is incomplete or contains unsupported fields.");
            }

            if (signature.Algorithm != "Ed25519" ||
                !SecurityValidation.IsSafeIdentifier(signature.KeyId, 1, 255, allowColon: true) ||
                !SecurityValidation.IsAsciiPrintable(signature.Value, 1, 128) ||
                !Ed25519Verifier.ConstantTimeEquals(signature.KeyId, token.Kid))
            {
                throw new CryptoException("Offline token signature block is invalid.", CryptoException.InvalidSignatureCode);
            }

            ValidateSignatureEncoding(signature.Value!);

            if (token.SchemaVersion != 1 ||
                !SecurityValidation.IsAsciiPrintable(token.LicenseKey, 1, 512) ||
                !SecurityValidation.IsSafeIdentifier(token.ProductSlug, 1, 255) ||
                !SecurityValidation.IsSafeIdentifier(token.PlanKey, 1, 255) ||
                !SecurityValidation.IsSafeIdentifier(token.Mode, 1, 255) ||
                !SecurityValidation.IsSafeIdentifier(token.Kid, 1, 255, allowColon: true) ||
                !SecurityValidation.IsSafeText(token.Fingerprint, 8, 255) ||
                !Ed25519Verifier.ConstantTimeEquals(token.LicenseKey, expectedLicenseKey) ||
                !string.Equals(token.ProductSlug, _options.ProductSlug, StringComparison.Ordinal) ||
                !Ed25519Verifier.ConstantTimeEquals(token.Fingerprint, expectedFingerprint))
            {
                throw new CryptoException("Offline token identity claims are invalid or do not match this client.");
            }

            if (token.Mode != "hardware_locked" && token.Mode != "floating" && token.Mode != "named_user")
            {
                throw new CryptoException("Offline token contains an unsupported license mode.");
            }

            const long maxLifetimeSeconds = 100L * 366L * 24L * 60L * 60L;
            // Reject a zero-width validity window even if clock skew is allowed.
            if (token.Iat <= 0 || token.Nbf <= 0 || token.Exp <= 0 ||
                token.Iat > token.Nbf || token.Nbf >= token.Exp ||
                token.Exp - token.Iat > maxLifetimeSeconds ||
                (token.LicenseExpiresAt.HasValue && token.LicenseExpiresAt.Value < token.Iat) ||
                (token.SeatLimit.HasValue && (token.SeatLimit.Value < 1 || token.SeatLimit.Value > 1_000_000)))
            {
                throw new CryptoException("Offline token contains invalid time or seat claims.");
            }

            if (token.Entitlements == null || token.Entitlements.Count > 500)
            {
                throw new CryptoException("Offline token contains invalid entitlements.");
            }

            var entitlementKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entitlement in token.Entitlements)
            {
                if (entitlement == null ||
                    entitlement.AdditionalData?.Count > 0 ||
                    !SecurityValidation.IsSafeIdentifier(entitlement.Key, 1, 100) ||
                    !entitlementKeys.Add(entitlement.Key!) ||
                    (entitlement.ExpiresAt.HasValue && entitlement.ExpiresAt.Value <= 0))
                {
                    throw new CryptoException("Offline token contains an invalid or duplicate entitlement.");
                }
            }

            try
            {
                using var canonicalDocument = SecurityValidation.ParseStrictJson(
                    response.Canonical!,
                    SecurityValidation.MaxCanonicalJsonBytes);
                if (canonicalDocument.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new CryptoException("Offline token canonical payload must be a JSON object.");
                }

                var tokenJson = JsonSerializer.Serialize(token, OfflineJsonOptions);
                using var tokenDocument = SecurityValidation.ParseStrictJson(
                    tokenJson,
                    SecurityValidation.MaxCanonicalJsonBytes);
                if (!SecurityValidation.JsonElementsEqual(canonicalDocument.RootElement, tokenDocument.RootElement))
                {
                    throw new CryptoException("Offline token payload does not match the signed canonical payload.");
                }
            }
            catch (CryptoException)
            {
                throw;
            }
            catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is NotSupportedException)
            {
                throw new CryptoException("Offline token canonical payload is invalid.", ex);
            }
        }

        private static void ValidateSignatureEncoding(string signature)
        {
            foreach (var character in signature)
            {
                var valid = (character >= 'A' && character <= 'Z') ||
                            (character >= 'a' && character <= 'z') ||
                            (character >= '0' && character <= '9') ||
                            character == '+' || character == '/' || character == '=' ||
                            character == '-' || character == '_';
                if (!valid)
                {
                    throw new CryptoException("Offline token signature is not valid Base64.", CryptoException.InvalidSignatureCode);
                }
            }

            try
            {
                var normalized = signature.Replace('-', '+').Replace('_', '/');
                switch (normalized.Length % 4)
                {
                    case 2:
                        normalized += "==";
                        break;
                    case 3:
                        normalized += "=";
                        break;
                    case 1:
                        throw new FormatException("Invalid Base64 length.");
                }

                if (Convert.FromBase64String(normalized).Length != 64)
                {
                    throw new CryptoException("Offline token signature must decode to 64 bytes.", CryptoException.InvalidSignatureCode);
                }
            }
            catch (CryptoException)
            {
                throw;
            }
            catch (FormatException ex)
            {
                throw new CryptoException("Offline token signature is not valid Base64.", CryptoException.InvalidSignatureCode, ex);
            }
        }

        private static void ValidatePublicKey(string publicKey)
        {
            if (!SecurityValidation.IsAsciiPrintable(publicKey, 1, 64))
            {
                throw new CryptoException("Public signing key is invalid.", CryptoException.InvalidKeyCode);
            }

            try
            {
                var bytes = Convert.FromBase64String(publicKey);
                if (bytes.Length != 32 || !string.Equals(Convert.ToBase64String(bytes), publicKey, StringComparison.Ordinal))
                {
                    throw new CryptoException("Public signing key must be canonical Base64 for exactly 32 bytes.", CryptoException.InvalidKeyCode);
                }
            }
            catch (CryptoException)
            {
                throw;
            }
            catch (FormatException ex)
            {
                throw new CryptoException("Public signing key is not valid Base64.", CryptoException.InvalidKeyCode, ex);
            }
        }

        private static DateTimeOffset RequireTimestamp(string? value, string fieldName)
        {
            if (!SecurityValidation.TryParseRfc3339(value, out var timestamp))
            {
                throw InvalidResponse($"API response contains an invalid {fieldName}.");
            }

            return timestamp;
        }

        private static void ValidateLicenseKey(string value, string parameterName)
        {
            if (!SecurityValidation.IsAsciiPrintable(value, 1, 512))
            {
                throw new ArgumentException("License key must contain 1 to 512 printable ASCII characters without spaces.", parameterName);
            }
        }

        private static void ValidateFingerprint(string value, string parameterName)
        {
            if (!SecurityValidation.IsSafeText(value, 8, 255))
            {
                throw new ArgumentException("Device fingerprint must be valid text between 8 and 255 bytes.", parameterName);
            }
        }

        private static string EncodePathSegment(string value)
        {
            return Uri.EscapeDataString(value);
        }

        private static ApiException InvalidResponse(string message)
        {
            return new ApiException(message, 200, "invalid_response");
        }

        private void CompleteDeactivation(int installation)
        {
            lock (_lock)
            {
                if (installation != _installationGeneration) return;
                _installationGeneration++;
                WithdrawOfflineAuthority();
                _cache.ClearLicense();
                _cache.ClearOfflineToken();
                StopSessionTimers();
            }
            _eventBus.Emit(LicenseSeatEvents.AutoValidationStopped, null);
            _eventBus.Emit(LicenseSeatEvents.DeactivationSuccess, null);
        }

        // Called with _lock held. Notify subscribers only after releasing it.
        private void StopSessionTimers(bool keepNetworkRecheck = false)
        {
            _validationTimer?.Dispose();
            _validationTimer = null;
            StopHeartbeat();
            StopOfflineRefresh();
            if (!keepNetworkRecheck)
            {
                _connectivityTimer?.Dispose();
                _connectivityTimer = null;
            }
        }

        private bool ShouldFallbackToOffline(Exception error)
        {
            if (!OfflinePolicyIsEnabled())
            {
                return false;
            }

            // Never replace an authoritative HTTP response (including 4xx/5xx) or
            // a local protocol/security rejection with cached authorization.
            return error is ApiException apiError && apiError.IsNetworkError;
        }

        private string ResolveActivationFingerprint(string? requested, out string? derivedFromOsVersion)
        {
            derivedFromOsVersion = null;
            if (requested != null)
            {
                return requested;
            }

            if (_options.DeviceId != null)
            {
                return _options.DeviceId;
            }

            // A device record that exists but cannot be read right now must not
            // be replaced by a freshly derived fingerprint: that would consume
            // another seat. Fail; a retry succeeds once the file is readable.
            if (_cache.DeviceRecordIsUnreadable())
            {
                throw new LicenseException(
                    "The stored device identity could not be read; retry activation shortly.",
                    "device_identity_unavailable");
            }

            // The fingerprint this machine already activated with is reused, so
            // an OS update (which changes the derived value) is not a new device.
            if (_cache.TryGetPersistedFingerprint(out var persisted, out var persistedOsVersion))
            {
                derivedFromOsVersion = persistedOsVersion;
                return persisted;
            }

            var inputs = SafeDeviceEnvironment();
            if (inputs == null)
            {
                return DeviceIdentifier.Generate();
            }

            derivedFromOsVersion = inputs.OsVersion;
            return DeviceIdentifier.FromInputs(inputs.MachineName, inputs.UserName, inputs.OsVersion);
        }

        private DeviceInputs? SafeDeviceEnvironment()
        {
            try
            {
                return _deviceEnvironment();
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void WithdrawOfflineAuthority()
        {
            lock (_lock)
            {
                _sessionGeneration++;
                Interlocked.Exchange(ref _offlineAuthorityUntil, 0);
            }
        }

        private bool AppliesToCurrentDevice(string licenseKey, string? fingerprint)
        {
            var cached = _cache.GetLicense();
            return cached == null || (cached.Key == licenseKey && cached.DeviceId == fingerprint);
        }

        /// <summary>Records <paramref name="error"/> as a denial when it carries an authoritative denial code.</summary>
        private void RecordIfAuthoritativeDenial(string licenseKey, string? fingerprint, int generation, Exception error)
        {
            if (error is ApiException apiError && apiError.StatusCode != 0 && apiError.Code != null &&
                (IsAuthoritativeDenial(apiError.Code) || InactiveCodes.Contains(apiError.Code)))
            {
                lock (_lock)
                {
                    if (generation == _sessionGeneration && AppliesToCurrentDevice(licenseKey, fingerprint))
                    {
                        RecordAuthoritativeDenial(licenseKey, apiError.Code, apiError.Message);
                    }
                }
            }
        }

        /// <summary>
        /// Records a server denial as the current decision for the cached
        /// license (or when none is cached). A denial for another key changes
        /// nothing here, including the cached license's offline authority.
        /// </summary>
        private void RecordAuthoritativeDenial(string licenseKey, string code, string? message)
        {
            var normalized = code.ToLowerInvariant();
            lock (_lock)
            {
                if (!_cache.SetDenial(licenseKey, normalized))
                {
                    return;
                }

                StopOfflineRefresh();
                // Under the same lock as the offline publish step, so an offline
                // verification already in flight cannot publish over the denial.
                _sessionGeneration++;
                Interlocked.Exchange(ref _offlineAuthorityUntil, 0);
            }

            var cachedLicense = _cache.GetLicense();
            if (cachedLicense != null && cachedLicense.Key == licenseKey)
            {
                _cache.UpdateValidation(new ValidationResult { Valid = false, Code = normalized, Message = message },
                    licenseKey, cachedLicense.DeviceId);
                if (InactiveCodes.Contains(normalized))
                {
                    // A remote release may arrive when the token is temporarily
                    // missing or another client already holds it in memory. Publish
                    // the retirement floor even if this cache has no readable copy.
                    _cache.RetireTokensIssuedAtOrBefore(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    _cache.ClearOfflineToken();
                }
            }
        }

        // A 422 heartbeat can be the first report of a refund, release or
        // transfer. Retire that device's grant just as a validation would.
        private static readonly HashSet<string> InactiveCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "device_not_activated", "activation_not_found", "seat_limit_exceeded", "license_not_found",
            "revoked", "license_revoked", "expired", "license_expired", "suspended", "license_suspended",
            "not_active", "license_not_active", "not_started", "license_not_started"
        };

        private static readonly HashSet<string> AuthoritativeDenialCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "version_not_entitled",
            "not_entitled",
            "product_mismatch",
            "floating_not_implemented",
            "named_user_not_implemented"
        };

        /// <summary>
        /// Codes with which the server authoritatively denies this license here
        /// and now (cross-SDK contract; matched case-insensitively).
        /// </summary>
        internal static bool IsAuthoritativeDenial(string? code)
        {
            return code != null && AuthoritativeDenialCodes.Contains(code);
        }

        private bool OfflineTokenNeedsRefresh(string licenseKey)
        {
            if (!OfflinePolicyIsEnabled())
            {
                return false;
            }

            var token = _cache.GetOfflineToken();
            if (token?.Token == null || token.Signature?.KeyId == null)
            {
                return true;
            }

            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var refreshSeconds = (long)_options.OfflineLicenseRefreshInterval.TotalSeconds;
            var maxOfflineSeconds = checked((long)_options.MaxOfflineDays * 24L * 60L * 60L);
            // The token stops authorizing at the earlier of its exp and the
            // local MaxOfflineDays grace; refresh well before either.
            var usableUntil = Math.Min(token.Token.Exp, token.Token.Iat + maxOfflineSeconds);
            var serverExpiry = _cache.GetServerLicenseExpiry(licenseKey);
            var tokenExpiry = token.Token.LicenseExpiresAt ?? 0;
            return ResolveTrustedPublicKey(token.Signature.KeyId) == null ||
                   nowUnix - token.Token.Iat >= refreshSeconds ||
                   usableUntil - nowUnix < refreshSeconds ||
                   serverExpiry != tokenExpiry;
        }

        private bool OfflineAuthorityLapsed(ValidationResult validation)
        {
            return validation.Offline && validation.Valid &&
                   DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= Interlocked.Read(ref _offlineAuthorityUntil);
        }

        /// <summary>
        /// The application-pinned key when its ID matches; otherwise a key
        /// fetched from the server during this process. Never a key from storage.
        /// </summary>
        private string? ResolveTrustedPublicKey(string keyId)
        {
            if (_options.SigningKeyId != null &&
                string.Equals(_options.SigningKeyId, keyId, StringComparison.Ordinal))
            {
                return _options.SigningPublicKey;
            }

            return _cache.GetPublicKey(keyId);
        }

        private bool OfflinePolicyIsEnabled()
        {
            return _options.OfflineFallbackMode != OfflineFallbackMode.Disabled &&
                _options.MaxOfflineDays > 0;
        }

        private static bool ShouldTreatDeactivationAsSuccess(ApiException error)
        {
            switch (error.StatusCode)
            {
                case 404:
                    // Older servers shared not_found with missing products and routes.
                    return error.Code == "activation_not_found" ||
                           (error.Code == "not_found" && error.Message == "Activation not found.");

                case 410:
                    return error.Code == "activation_not_found" || error.Code == "already_deactivated";

                case 422: // Unprocessable
                    var code = error.Code?.ToLowerInvariant();
                    return code == "revoked" ||
                           code == "already_deactivated" ||
                           code == "not_active" ||
                           code == "suspended" ||
                           code == "expired";

                default:
                    return false;
            }
        }

        private void HandleNetworkStatusChange(bool isOnline)
        {
            string? licenseKey;
            int installation;
            lock (_lock)
            {
                if (_disposed || _isOnline == isOnline)
                {
                    return;
                }
                _isOnline = isOnline;
                installation = _installationGeneration;
                licenseKey = _cache.GetLicense()?.Key;
                StopSessionTimers();
            }

            _eventBus.Emit(isOnline ? LicenseSeatEvents.NetworkOnline : LicenseSeatEvents.NetworkOffline, null);
            if (!isOnline)
            {
                _eventBus.Emit(LicenseSeatEvents.AutoValidationStopped, null);
            }

            if (!string.IsNullOrEmpty(licenseKey))
            {
                StartSessionTimers(licenseKey!, installation);
            }
        }

        private void Log(string message)
        {
            if (_options.Debug)
            {
#if UNITY_5_3_OR_NEWER
                UnityEngine.Debug.Log($"[LicenseSeat SDK] {message}");
#else
                System.Diagnostics.Debug.WriteLine($"[LicenseSeat SDK] {message}");
#endif
            }
        }

        private CancellationTokenSource CreateOperationCancellation(CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            return CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken);
        }

        private void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed))
            {
                throw new ObjectDisposedException(nameof(LicenseSeatClient));
            }
        }

        #region Synchronous Wrappers

        /// <inheritdoc/>
        public License Activate(string licenseKey, ActivationOptions? options = null)
        {
            return RunSync(() => ActivateAsync(licenseKey, options, CancellationToken.None));
        }

        /// <inheritdoc/>
        public ValidationResult Validate(string licenseKey, ValidationOptions? options = null)
        {
            return RunSync(() => ValidateAsync(licenseKey, options, CancellationToken.None));
        }

        /// <inheritdoc/>
        public void Deactivate()
        {
            RunSync(() => DeactivateAsync(CancellationToken.None));
        }

        /// <inheritdoc/>
        public void Heartbeat()
        {
            RunSync(() => HeartbeatAsync(CancellationToken.None));
        }

        /// <inheritdoc/>
        public bool TestAuth()
        {
            return RunSync(() => TestAuthAsync(CancellationToken.None));
        }

        /// <summary>
        /// Runs an async operation synchronously without risking deadlocks.
        /// Uses Task.Run to schedule on thread pool, avoiding SynchronizationContext issues.
        /// </summary>
        private static T RunSync<T>(Func<Task<T>> asyncFunc)
        {
            return Task.Run(asyncFunc).GetAwaiter().GetResult();
        }

        /// <summary>
        /// Runs an async operation synchronously without risking deadlocks.
        /// Uses Task.Run to schedule on thread pool, avoiding SynchronizationContext issues.
        /// </summary>
        private static void RunSync(Func<Task> asyncFunc)
        {
            Task.Run(asyncFunc).GetAwaiter().GetResult();
        }

        #endregion

        /// <inheritdoc/>
        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                {
                    return;
                }

                Volatile.Write(ref _disposed, true);
            }

            _lifetimeCancellation.Cancel();

            lock (_lock)
            {
                StopSessionTimers();
            }
            _eventBus.Emit(LicenseSeatEvents.AutoValidationStopped, null);
            _apiClient.Dispose();

            _eventBus.Emit(LicenseSeatEvents.SdkDestroyed, null);
            _eventBus.Clear();
            _lifetimeCancellation.Dispose();
        }
    }
}
