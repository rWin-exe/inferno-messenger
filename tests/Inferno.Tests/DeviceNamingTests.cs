using Inferno.Client.Services;
using Xunit;

namespace Inferno.Tests;

/// <summary>
/// The device name is what the owner reads in "a new device waits for your
/// confirmation": it has to tell their devices apart.
/// </summary>
public sealed class DeviceNamingTests
{
    [Theory]
    [InlineData("anna-laptop", "Linux", null, "anna-laptop · Linux")]
    [InlineData("ANNA-PC", "Windows", null, "ANNA-PC · Windows")]
    [InlineData("Annas-MacBook", "macOS", null, "Annas-MacBook · macOS")]
    // A phone's host name says nothing; its model does.
    [InlineData("localhost", "Android", "Google Pixel 8", "Google Pixel 8 · Android")]
    [InlineData("localhost", "iOS", "iPhone", "iPhone · iOS")]
    [InlineData("localhost", "Android", null, "Inferno · Android")]
    [InlineData("", "Linux", "  ", "Inferno · Linux")]
    public void The_Name_Says_Which_Device_And_Which_System(string machine, string platform, string? model, string expected)
    {
        Assert.Equal(expected, DeviceNaming.Build(machine, platform, model));
    }

    [Fact]
    public void A_Long_Name_Keeps_The_System()
    {
        var name = DeviceNaming.Build(new string('x', 80), "Android", null);

        Assert.Equal(DeviceNaming.MaxLength, name.Length);
        Assert.EndsWith(" · Android", name, StringComparison.Ordinal);
    }

}
