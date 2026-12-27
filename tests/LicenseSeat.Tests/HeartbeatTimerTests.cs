using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace LicenseSeat.Tests;

public class HeartbeatTimerTests
{
    private sealed class MockHttpClient : IHttpClientAdapter
    {
        private Func<string, string, HttpResponse>? _postHandler;
        private readonly TaskCompletionSource<bool> _heartbeatsReceived =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly int _expectedHeartbeats;
        private int _heartbeatCount;

        public MockHttpClient(int expectedHeartbeats = 1) => _expectedHeartbeats = expectedHeartbeats;

        public int HeartbeatCount => Volatile.Read(ref _heartbeatCount);

        // A busy worker pool can delay timer callbacks. Wait for the requests themselves.
        public Task<bool> WaitForHeartbeatsAsync() => _heartbeatsReceived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public void SetupPost(Func<string, string, HttpResponse> handler) => _postHandler = handler;

        public Task<HttpResponse> GetAsync(string url, CancellationToken cancellationToken = default)
            => Task.FromResult(new HttpResponse(200, "{}"));

        public Task<HttpResponse> PostAsync(string url, string jsonBody, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (url.Contains("/heartbeat") && Interlocked.Increment(ref _heartbeatCount) == _expectedHeartbeats)
            {
                _heartbeatsReceived.TrySetResult(true);
            }
            var response = _postHandler?.Invoke(url, jsonBody) ?? new HttpResponse(200, "{}");
            return Task.FromResult(response);
        }
    }

    private static readonly string ActivationJson = TestResponses.Activation();
    private static readonly string HeartbeatJson = TestResponses.Heartbeat();

    private static LicenseSeatClientOptions CreateOptions(TimeSpan heartbeatInterval) => new LicenseSeatClientOptions
    {
        ApiKey = "test-api-key",
        ProductSlug = "test-product",
        ApiBaseUrl = "https://api.test.com",
        AutoInitialize = false,
        AutoValidateInterval = TimeSpan.Zero, // Disable auto-validation
        HeartbeatInterval = heartbeatInterval,
        DeviceId = "device-123",
    };

    // ================================================================
    // HeartbeatInterval default
    // ================================================================

    [Fact]
    public void HeartbeatInterval_DefaultIsFiveMinutes()
    {
        var options = new LicenseSeatClientOptions();
        Assert.Equal(TimeSpan.FromMinutes(5), options.HeartbeatInterval);
    }

    [Fact]
    public void HeartbeatInterval_CanBeCustomized()
    {
        var options = new LicenseSeatClientOptions { HeartbeatInterval = TimeSpan.FromSeconds(30) };
        Assert.Equal(TimeSpan.FromSeconds(30), options.HeartbeatInterval);
    }

    [Fact]
    public void HeartbeatInterval_ClonedCorrectly()
    {
        var original = new LicenseSeatClientOptions { HeartbeatInterval = TimeSpan.FromMinutes(10) };
        var clone = original.Clone();
        Assert.Equal(TimeSpan.FromMinutes(10), clone.HeartbeatInterval);
    }

    // ================================================================
    // Heartbeat timer starts on activation
    // ================================================================

    [Fact]
    public async Task HeartbeatTimer_StartsOnActivation()
    {
        var mockHttp = new MockHttpClient(expectedHeartbeats: 2);
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            if (url.Contains("/heartbeat")) return new HttpResponse(200, HeartbeatJson);
            return new HttpResponse(200, "{}");
        });

        var options = CreateOptions(TimeSpan.FromMilliseconds(200));

        using var client = new LicenseSeatClient(options, mockHttp);
        await client.ActivateAsync("TEST-KEY");

        await mockHttp.WaitForHeartbeatsAsync();

        Assert.True(mockHttp.HeartbeatCount >= 2,
            $"Expected >= 2 heartbeat calls from timer, got {mockHttp.HeartbeatCount}");
    }

    // ================================================================
    // Heartbeat timer does NOT start when interval <= 0
    // ================================================================

    [Fact]
    public async Task HeartbeatTimer_DoesNotStartWhenIntervalIsZero()
    {
        var mockHttp = new MockHttpClient();
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            return new HttpResponse(200, "{}");
        });

        var options = CreateOptions(TimeSpan.Zero);

        using var client = new LicenseSeatClient(options, mockHttp);
        await client.ActivateAsync("TEST-KEY");

        await Task.Delay(500);

        Assert.Equal(0, mockHttp.HeartbeatCount);
    }

    [Fact]
    public async Task HeartbeatTimer_DoesNotStartWhenIntervalIsNegative()
    {
        var mockHttp = new MockHttpClient();
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            return new HttpResponse(200, "{}");
        });

        var options = CreateOptions(TimeSpan.FromSeconds(-1));

        using var client = new LicenseSeatClient(options, mockHttp);
        await client.ActivateAsync("TEST-KEY");

        await Task.Delay(500);

        Assert.Equal(0, mockHttp.HeartbeatCount);
    }

    // ================================================================
    // Heartbeat timer stops on deactivation
    // ================================================================

    [Fact]
    public async Task HeartbeatTimer_StopsOnDeactivation()
    {
        var mockHttp = new MockHttpClient();
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            if (url.Contains("/deactivate")) return new HttpResponse(200, """{"object":"deactivation","activation_id":"123","deactivated_at":"2024-01-01T00:00:00Z"}""");
            if (url.Contains("/heartbeat")) return new HttpResponse(200, HeartbeatJson);
            return new HttpResponse(200, "{}");
        });

        var options = CreateOptions(TimeSpan.FromMilliseconds(200));

        using var client = new LicenseSeatClient(options, mockHttp);
        await client.ActivateAsync("TEST-KEY");

        await mockHttp.WaitForHeartbeatsAsync();
        Assert.True(mockHttp.HeartbeatCount >= 1, "Should have at least 1 heartbeat before deactivation");

        // Deactivate -- timer should stop
        await client.DeactivateAsync();

        // Allow any in-flight heartbeat to complete, then snapshot
        await Task.Delay(100);
        var countAfterDeactivation = mockHttp.HeartbeatCount;

        // Wait and verify no more heartbeats fire
        await Task.Delay(500);
        Assert.Equal(countAfterDeactivation, mockHttp.HeartbeatCount);
    }

    // ================================================================
    // Heartbeat timer stops on Reset
    // ================================================================

    [Fact]
    public async Task HeartbeatTimer_StopsOnReset()
    {
        var mockHttp = new MockHttpClient();
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            if (url.Contains("/heartbeat")) return new HttpResponse(200, HeartbeatJson);
            return new HttpResponse(200, "{}");
        });

        var options = CreateOptions(TimeSpan.FromMilliseconds(200));

        using var client = new LicenseSeatClient(options, mockHttp);
        await client.ActivateAsync("TEST-KEY");

        await mockHttp.WaitForHeartbeatsAsync();
        Assert.True(mockHttp.HeartbeatCount >= 1);

        client.Reset();

        // Allow any in-flight heartbeat to complete, then snapshot
        await Task.Delay(100);
        var countAfterReset = mockHttp.HeartbeatCount;

        await Task.Delay(500);
        Assert.Equal(countAfterReset, mockHttp.HeartbeatCount);
    }

    // ================================================================
    // Heartbeat timer stops on Dispose
    // ================================================================

    [Fact]
    public async Task HeartbeatTimer_StopsOnDispose()
    {
        var mockHttp = new MockHttpClient();
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            if (url.Contains("/heartbeat")) return new HttpResponse(200, HeartbeatJson);
            return new HttpResponse(200, "{}");
        });

        var options = CreateOptions(TimeSpan.FromMilliseconds(200));

        var client = new LicenseSeatClient(options, mockHttp);
        try
        {
            await client.ActivateAsync("TEST-KEY");
            await mockHttp.WaitForHeartbeatsAsync();
            Assert.True(mockHttp.HeartbeatCount >= 1);
        }
        finally
        {
            client.Dispose();
        }

        // Allow any in-flight heartbeat to complete, then snapshot
        await Task.Delay(100);
        var countAfterDispose = mockHttp.HeartbeatCount;

        await Task.Delay(500);
        Assert.Equal(countAfterDispose, mockHttp.HeartbeatCount);
    }

    // ================================================================
    // Heartbeat timer stops on PurgeCachedLicense
    // ================================================================

    [Fact]
    public async Task HeartbeatTimer_StopsOnPurgeCachedLicense()
    {
        var mockHttp = new MockHttpClient();
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            if (url.Contains("/heartbeat")) return new HttpResponse(200, HeartbeatJson);
            return new HttpResponse(200, "{}");
        });

        var options = CreateOptions(TimeSpan.FromMilliseconds(200));

        using var client = new LicenseSeatClient(options, mockHttp);
        await client.ActivateAsync("TEST-KEY");

        await mockHttp.WaitForHeartbeatsAsync();
        Assert.True(mockHttp.HeartbeatCount >= 1);

        client.PurgeCachedLicense();

        // Allow any in-flight heartbeat to complete, then snapshot
        await Task.Delay(100);
        var countAfterPurge = mockHttp.HeartbeatCount;

        await Task.Delay(500);
        Assert.Equal(countAfterPurge, mockHttp.HeartbeatCount);
    }

    // ================================================================
    // Heartbeat timer fires independently from auto-validation
    // ================================================================

    [Fact]
    public async Task HeartbeatTimer_FiresIndependentlyFromAutoValidation()
    {
        var validationCount = 0;
        var mockHttp = new MockHttpClient(expectedHeartbeats: 2);
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            if (url.Contains("/validate"))
            {
                Interlocked.Increment(ref validationCount);
                return new HttpResponse(200, TestResponses.ValidValidation());
            }
            if (url.Contains("/heartbeat")) return new HttpResponse(200, HeartbeatJson);
            return new HttpResponse(200, "{}");
        });

        // Schedule auto-validation beyond the heartbeat wait timeout.
        var options = new LicenseSeatClientOptions
        {
            ApiKey = "test-api-key",
            ProductSlug = "test-product",
            ApiBaseUrl = "https://api.test.com",
            AutoInitialize = false,
            AutoValidateInterval = TimeSpan.FromMinutes(1),
            HeartbeatInterval = TimeSpan.FromMilliseconds(200),
            DeviceId = "device-123",
        };

        using var client = new LicenseSeatClient(options, mockHttp);
        await client.ActivateAsync("TEST-KEY");

        await mockHttp.WaitForHeartbeatsAsync();

        // Heartbeat should have fired multiple times
        Assert.True(mockHttp.HeartbeatCount >= 2,
            $"Expected >= 2 heartbeats, got {mockHttp.HeartbeatCount}");

        Assert.Equal(0, Volatile.Read(ref validationCount));
    }

    // ================================================================
    // Telemetry is injected into heartbeat requests
    // ================================================================

    [Fact]
    public async Task HeartbeatRequest_IncludesTelemetry()
    {
        string? capturedBody = null;
        var mockHttp = new MockHttpClient();
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            if (url.Contains("/heartbeat"))
            {
                capturedBody = body;
                return new HttpResponse(200, HeartbeatJson);
            }
            return new HttpResponse(200, "{}");
        });

        var options = new LicenseSeatClientOptions
        {
            ApiKey = "test-api-key",
            ProductSlug = "test-product",
            ApiBaseUrl = "https://api.test.com",
            AutoInitialize = false,
            AutoValidateInterval = TimeSpan.Zero,
            HeartbeatInterval = TimeSpan.Zero, // Don't use timer
            TelemetryEnabled = true,
            DeviceId = "device-123",
        };

        using var client = new LicenseSeatClient(options, mockHttp);
        await client.ActivateAsync("TEST-KEY");
        await client.HeartbeatAsync();

        Assert.NotNull(capturedBody);

        var json = JsonDocument.Parse(capturedBody!);
        var root = json.RootElement;

        Assert.True(root.TryGetProperty("telemetry", out var telemetry), "Heartbeat request should include telemetry");
        Assert.True(telemetry.TryGetProperty("sdk_version", out _), "telemetry should have sdk_version");
        Assert.True(telemetry.TryGetProperty("platform", out var platform), "telemetry should have platform");
        Assert.Equal("native", platform.GetString());
        Assert.True(telemetry.TryGetProperty("architecture", out _), "telemetry should have architecture");
        Assert.True(telemetry.TryGetProperty("cpu_cores", out _), "telemetry should have cpu_cores");
        Assert.True(telemetry.TryGetProperty("device_type", out _), "telemetry should have device_type");
        Assert.True(telemetry.TryGetProperty("language", out _), "telemetry should have language");
        Assert.True(telemetry.TryGetProperty("runtime_version", out _), "telemetry should have runtime_version");
    }

    [Fact]
    public async Task HeartbeatRequest_ExcludesTelemetryWhenDisabled()
    {
        string? capturedBody = null;
        var mockHttp = new MockHttpClient();
        mockHttp.SetupPost((url, body) =>
        {
            if (url.Contains("/activate")) return new HttpResponse(200, ActivationJson);
            if (url.Contains("/heartbeat"))
            {
                capturedBody = body;
                return new HttpResponse(200, HeartbeatJson);
            }
            return new HttpResponse(200, "{}");
        });

        var options = new LicenseSeatClientOptions
        {
            ApiKey = "test-api-key",
            ProductSlug = "test-product",
            ApiBaseUrl = "https://api.test.com",
            AutoInitialize = false,
            AutoValidateInterval = TimeSpan.Zero,
            HeartbeatInterval = TimeSpan.Zero,
            TelemetryEnabled = false,
            DeviceId = "device-123",
        };

        using var client = new LicenseSeatClient(options, mockHttp);
        await client.ActivateAsync("TEST-KEY");
        await client.HeartbeatAsync();

        Assert.NotNull(capturedBody);

        var json = JsonDocument.Parse(capturedBody!);
        var root = json.RootElement;

        Assert.False(root.TryGetProperty("telemetry", out _), "Heartbeat should NOT include telemetry when disabled");
    }
}
