using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

public sealed class E2eeUploadNameTests
{
    [Fact]
    public void Every_Encrypted_Upload_Has_The_Same_Name() =>
        Assert.Equal("attachment.bin", E2eeService.NeutralUploadName);
}
