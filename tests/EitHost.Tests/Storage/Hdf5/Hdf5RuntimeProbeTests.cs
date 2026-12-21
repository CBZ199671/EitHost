using EitHost.Core.Storage.Hdf5;

namespace EitHost.Tests.Storage.Hdf5;

public sealed class Hdf5RuntimeProbeTests
{
    [Theory]
    [InlineData("EitHost.Tests")]
    [InlineData("EIT 试验 (µV) Δ")]
    public void Verify_V591_CreatesWritesClosesAndDeletesNativeHdf5File(string folder)
    {
        var directory = Path.Combine(
            Path.GetTempPath(),
            folder + "-" + Guid.NewGuid().ToString("N"));
        try
        {
            Hdf5RuntimeProbe.Verify(directory);

            Assert.Empty(Directory.EnumerateFiles(
                directory,
                ".eithost-hdf5-probe-*.h5",
                SearchOption.TopDirectoryOnly));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public void DeleteProbeWithRetry_V636_RetriesTransientWindowsLease()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();

        Hdf5RuntimeProbe.DeleteProbeWithRetry(
            "probe.h5",
            _ =>
            {
                attempts++;
                if (attempts < 3)
                {
                    throw new IOException(
                        "simulated sharing violation",
                        unchecked((int)0x80070020));
                }
            },
            delays.Add);

        Assert.Equal(3, attempts);
        Assert.Equal(
            [TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(50)],
            delays);
    }

    [Fact]
    public void DeleteProbeWithRetry_V636_DoesNotRetryPermanentIoFailure()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();

        var error = Assert.Throws<IOException>(() => Hdf5RuntimeProbe.DeleteProbeWithRetry(
            "probe.h5",
            _ =>
            {
                attempts++;
                throw new IOException(
                    "simulated access denied",
                    unchecked((int)0x80070005));
            },
            delays.Add));

        Assert.Equal("simulated access denied", error.Message);
        Assert.Equal(1, attempts);
        Assert.Empty(delays);
    }
}
