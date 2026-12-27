using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LicenseSeat.Tests;

// The Linux first-install scenarios temporarily change process-wide folder settings.
[CollectionDefinition("File license store", DisableParallelization = true)]
public sealed class FileLicenseStoreTestGroup { }

[Collection("File license store")]
public sealed class FileLicenseStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "licenseseat-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void RoundTrip_CreatesDirectoryOverwritesAndDeletes()
    {
        var store = new FileLicenseStore(_directory);
        Assert.Null(store.Read("licenseseat_license"));
        Assert.False(Directory.Exists(_directory));

        store.Write("licenseseat_license", "{\"a\":1}");
        Assert.Equal("{\"a\":1}", store.Read("licenseseat_license"));
        Assert.True(File.Exists(Path.Combine(_directory, "licenseseat_license.json")));

        store.Write("licenseseat_license", "{\"a\":\"Olá 👋\"}");
        Assert.Equal("{\"a\":\"Olá 👋\"}", store.Read("licenseseat_license"));

        store.Delete("licenseseat_license");
        Assert.Null(store.Read("licenseseat_license"));
        store.Delete("licenseseat_license");

        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData(".hidden")]
    public void RejectsUnsafeEntryNames(string entryName)
    {
        var store = new FileLicenseStore(_directory);
        Assert.Throws<ArgumentException>(() => store.Read(entryName));
        Assert.Throws<ArgumentException>(() => store.Write(entryName, "{}"));
        Assert.Throws<ArgumentException>(() => store.Delete(entryName));
    }

    [Fact]
    public void RejectsRelativeOrEmptyDirectory()
    {
        Assert.Throws<ArgumentException>(() => new FileLicenseStore("relative/path"));
        Assert.Throws<ArgumentException>(() => new FileLicenseStore(" "));
        Assert.Throws<ArgumentException>(() => new FileLicenseStore(null!));
    }

    [Fact]
    public void RejectsOversizedAndInvalidUtf8Entries()
    {
        var store = new FileLicenseStore(_directory);
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(Path.Combine(_directory, "big.json"), new byte[FileLicenseStore.MaxEntryBytes + 1]);
        File.WriteAllBytes(Path.Combine(_directory, "bad.json"), new byte[] { 0x7b, 0xff, 0x7d });

        Assert.Throws<InvalidDataException>(() => store.Read("big"));
        Assert.Throws<DecoderFallbackException>(() => store.Read("bad"));
        Assert.Throws<ArgumentException>(() => store.Write("big", new string('x', FileLicenseStore.MaxEntryBytes + 1)));
        Assert.Throws<ArgumentNullException>(() => store.Write("big", null!));
    }

    [Fact]
    public async Task ConcurrentWriters_LeaveOneCompleteValue()
    {
        var store = new FileLicenseStore(_directory);
        var values = Enumerable.Range(0, 40).Select(i => JsonSerializer.Serialize(new { writer = i, padding = new string('p', 4096) })).ToArray();

        var reader = Task.Run(() =>
        {
            // Every read must observe a complete snapshot or an absent entry.
            for (var i = 0; i < 200; i++)
            {
                var value = store.Read("licenseseat_offline_token");
                Assert.True(value == null || values.Contains(value));
            }
        });

        await Task.WhenAll(values.Select(value => Task.Run(() => store.Write("licenseseat_offline_token", value))).Append(reader));

        Assert.Contains(store.Read("licenseseat_offline_token"), values);
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public async Task ConcurrentStores_CanReadReplaceAndDeleteTheSameEntry()
    {
        const string entry = "licenseseat_license";
        var first = new FileLicenseStore(_directory);
        var second = new FileLicenseStore(_directory + Path.DirectorySeparatorChar);
        var values = new[] { new string('a', 8192), new string('b', 16384) };
        first.Write(entry, values[0]);

        var operations = Enumerable.Range(0, 24).SelectMany(_ => new[]
        {
            Task.Run(() => first.Write(entry, values[0])),
            Task.Run(() => second.Write(entry, values[1])),
            Task.Run(() => second.Delete(entry)),
            Task.Run(() =>
            {
                var value = first.Read(entry);
                Assert.True(value == null || values.Contains(value));
            })
        });
        await Task.WhenAll(operations);

        first.Delete(entry);
        Assert.Null(second.Read(entry));
        second.Write(entry, values[1]);
        Assert.Equal(values[1], first.Read(entry));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));
    }

    [Fact]
    public void Windows_ExclusiveHandleAndReadOnlyFilePreserveTheOriginalOnFailure()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;

        var store = new FileLicenseStore(_directory);
        store.Write("entry", "original");
        var path = Path.Combine(_directory, "entry.json");
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => store.Read("entry"));
            AssertCannotModify();
        }

        var attributes = File.GetAttributes(path);
        try
        {
            File.SetAttributes(path, attributes | FileAttributes.ReadOnly);
            AssertCannotModify();
        }
        finally
        {
            File.SetAttributes(path, attributes);
        }

        Assert.Equal("original", store.Read("entry"));
        Assert.Empty(Directory.GetFiles(_directory, "*.tmp"));

        void AssertCannotModify()
        {
            Assert.True(Record.Exception(() => store.Write("entry", "replacement")) is IOException or UnauthorizedAccessException);
            Assert.True(Record.Exception(() => store.Delete("entry")) is IOException or UnauthorizedAccessException);
        }
    }

#if NET9_0_OR_GREATER
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ForApplication_FreshLinuxProfileCreatesDirectoriesOnFirstWrite(bool useXdg, bool hasLocal)
    {
        if (!OperatingSystem.IsLinux()) return;

        var home = Path.Combine(_directory, "home");
        Directory.CreateDirectory(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var data = useXdg ? Path.Combine(home, "custom", "data") : Path.Combine(home, ".local", "share");
        if (hasLocal) Directory.CreateDirectory(Path.Combine(home, ".local"));
        var store = ForProfile(home, useXdg ? data : null);
        Assert.Equal(Path.Combine(data, "SampleApp", "LicenseSeat"), store.Directory);
        Assert.Empty(Directory.EnumerateFileSystemEntries(hasLocal ? Path.Combine(home, ".local") : home));

        store.Write("sample", "{}");
        Assert.Equal("{}", ForProfile(home, useXdg ? data : null).Read("sample"));
    }

    [Fact]
    public void ForApplication_MissingLinuxDataDoesNotCreateOrRedirectAnUnsafeHome()
    {
        if (!OperatingSystem.IsLinux()) return;

        var home = Path.Combine(_directory, "home");
        var outside = Path.Combine(_directory, "outside");
        Assert.Throws<InvalidOperationException>(() => ForProfile(home, null));
        Assert.False(Directory.Exists(home));

        Directory.CreateDirectory(home, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.CreateDirectory(outside);
        Assert.Throws<InvalidOperationException>(() => ForProfile(home, Path.Combine(outside, "missing")));
        Directory.CreateSymbolicLink(Path.Combine(home, ".local"), outside);
        Assert.Throws<InvalidOperationException>(() => ForProfile(home, null));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));

        var missing = Path.Combine(home, "missing");
        const UnixFileMode privateHome = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        try
        {
            File.SetUnixFileMode(home, privateHome | UnixFileMode.OtherWrite);
            Assert.Throws<InvalidOperationException>(() => ForProfile(home, missing));
            File.SetUnixFileMode(home, privateHome & ~UnixFileMode.UserWrite);
            Assert.Throws<InvalidOperationException>(() => ForProfile(home, missing));
            Assert.False(Directory.Exists(missing));
        }
        finally
        {
            File.SetUnixFileMode(home, privateHome);
        }
    }

    private static FileLicenseStore ForProfile(string home, string? xdg)
    {
        var oldHome = Environment.GetEnvironmentVariable("HOME");
        var oldData = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        try
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", xdg);
            return FileLicenseStore.ForApplication("SampleApp");
        }
        finally
        {
            Environment.SetEnvironmentVariable("HOME", oldHome);
            Environment.SetEnvironmentVariable("XDG_DATA_HOME", oldData);
        }
    }
#endif

    [Fact]
    public void ForApplication_UsesLocalNonRoamingApplicationData()
    {
        var store = FileLicenseStore.ForApplication("MatchEcho");

        Assert.Equal(
            Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
                "MatchEcho",
                "LicenseSeat")),
            store.Directory);
        Assert.Throws<ArgumentException>(() => FileLicenseStore.ForApplication("../escape"));
        Assert.Throws<ArgumentException>(() => FileLicenseStore.ForApplication(""));
    }
}
