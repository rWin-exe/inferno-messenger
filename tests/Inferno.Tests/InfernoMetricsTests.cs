using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Inferno.Server.Configuration;
using Inferno.Server.Services;
using Inferno.Shared;
using Xunit;

namespace Inferno.Tests;

public sealed class InfernoMetricsTests
{
    [Fact]
    public void The_meter_reports_what_the_server_counts()
    {
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var presence = new PresenceService();
        var sessions = new VoiceSessionManager(NullLogger<VoiceSessionManager>.Instance);
        var relay = new VoiceRelayStats();
        using var metrics = new InfernoMetrics(
            services.GetRequiredService<IMeterFactory>(),
            presence,
            sessions,
            relay);

        sessions.Create(Guid.NewGuid(), Guid.NewGuid(), "connection", 8);
        relay.Received(100);
        relay.Received(50);
        relay.Relayed(60);
        relay.Dropped();

        var values = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == InfernoMetrics.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((instrument, value, _, _) => values[instrument.Name] = value);
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => values[instrument.Name] = value);
        listener.Start();
        listener.RecordObservableInstruments();

        Assert.Equal(0, values["inferno.users.online"]);
        Assert.Equal(1, values["inferno.voice.sessions"]);
        Assert.Equal(2, values["inferno.voice.relay.packets.received"]);
        Assert.Equal(150, values["inferno.voice.relay.bytes.received"]);
        Assert.Equal(1, values["inferno.voice.relay.packets.relayed"]);
        Assert.Equal(60, values["inferno.voice.relay.bytes.relayed"]);
        Assert.Equal(1, values["inferno.voice.relay.packets.dropped"]);
    }

    [Theory]
    [InlineData("--version")]
    [InlineData("--VERSION")]
    public void The_version_is_printed_without_starting_anything(string argument)
    {
        using var output = new StringWriter();

        Assert.Equal(0, ServerCommandLine.TryHandle([argument], output));
        Assert.Equal($"Inferno.Server {InfernoInfo.Version}", output.ToString().Trim());
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("-?")]
    public void Help_names_every_operator_command(string argument)
    {
        using var output = new StringWriter();

        Assert.Equal(0, ServerCommandLine.TryHandle([argument], output));
        var text = output.ToString();
        Assert.Contains("--healthcheck", text);
        Assert.Contains("--reset-password", text);
        Assert.Contains("--reset-2fa", text);
        Assert.Contains(Inferno.Server.Security.AttachmentKeyCommands.ExportOption, text);
        Assert.Contains(Inferno.Server.Security.AttachmentKeyCommands.ImportOption, text);
    }

    [Fact]
    public void Settings_on_the_command_line_start_the_server()
    {
        using var output = new StringWriter();

        Assert.Null(ServerCommandLine.TryHandle(["--Inferno:Http:Port=5080", "--environment=Production"], output));
        Assert.Null(ServerCommandLine.TryHandle([], output));
        Assert.Empty(output.ToString());
    }
}
