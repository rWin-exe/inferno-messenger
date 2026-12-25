using Inferno.Server.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class InfernoInstanceLockTests
{
    [Fact]
    public void SecondLock_OnSameDirectory_IsRejected()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"inferno-lock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using var first = InfernoInstanceLock.Acquire(directory);
            var exception = Assert.Throws<IOException>(() => InfernoInstanceLock.Acquire(directory));
            Assert.Contains("single-node", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Lock_CanBeReacquired_AfterDispose()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"inferno-lock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using (var first = InfernoInstanceLock.Acquire(directory))
            {
            }

            using var second = InfernoInstanceLock.Acquire(directory);
            Assert.True(File.Exists(Path.Combine(directory, "inferno.lock")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
