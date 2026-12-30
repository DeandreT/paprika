using Xunit;

namespace paprika.Tests;

public sealed class ImageValidationConcurrencyTests
{
    private static byte[] Receipt()
    {
        using var resource =
            typeof(ImageValidationConcurrencyTests).Assembly.GetManifestResourceStream(
                "local-paperwork/receipt.png"
            )!;
        using var copy = new MemoryStream();
        resource.CopyTo(copy);
        return copy.ToArray();
    }

    private static void AssertUnchangedAndReleased(string path, byte[] receipt)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(receipt.Length, file.Length);
        var actual = new byte[receipt.Length];
        file.ReadExactly(actual);
        Assert.Equal(receipt, actual);
    }

    [Fact]
    public void ValidationPreservesPngBeyondLegacyWindowsPathLimit()
    {
        var receipt = Receipt();
        var root = Directory.CreateTempSubdirectory("paprika-image-validation-");
        try
        {
            var directory = root.FullName;
            while (Path.Combine(directory, "receipt.png").Length <= 260)
                directory = Path.Combine(directory, "synthetic-paperwork");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "receipt.png");
            Assert.True(path.Length > 260);
            File.WriteAllBytes(path, receipt);
            Assert.Equal(1, Pdfs.Validate(path, ".png"));
            AssertUnchangedAndReleased(path, receipt);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ConcurrentValidationPreservesIndependentPngFilesAndReleasesHandles()
    {
        var receipt = Receipt();
        var root = Directory.CreateTempSubdirectory("paprika-image-validation-");
        try
        {
            var first = Path.Combine(root.FullName, "first.png");
            var second = Path.Combine(root.FullName, "second.png");
            File.WriteAllBytes(first, receipt);
            File.WriteAllBytes(second, receipt);

            // Dedicated workers rendezvous before either invokes the decoder, even on a cold start.
            using var start = new Barrier(2);
            Task ValidateConcurrently(string path) =>
                Task.Factory.StartNew(
                    () =>
                    {
                        Assert.True(
                            start.SignalAndWait(TimeSpan.FromSeconds(10)),
                            "Both image validation workers must reach the starting barrier."
                        );
                        for (int pass = 0; pass < 16; pass++)
                            Assert.Equal(1, Pdfs.Validate(path, ".png"));
                    },
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                );

            await Task.WhenAll(ValidateConcurrently(first), ValidateConcurrently(second));

            // Check the same files sequentially after both workers have finished.
            foreach (var path in new[] { first, second })
            {
                Assert.Equal(1, Pdfs.Validate(path, ".png"));
                AssertUnchangedAndReleased(path, receipt);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
