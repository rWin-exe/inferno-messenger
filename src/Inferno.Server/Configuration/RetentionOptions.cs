namespace Inferno.Server.Configuration;

public sealed class RetentionOptions
{
    public int ChatDays { get; set; }
    public int WhisperDays { get; set; }
    public int SweepMinutes { get; set; } = 60;
}
