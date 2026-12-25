namespace Inferno.Server.Services;

public sealed class ServerRuntime(TimeProvider timeProvider)
{
    public DateTimeOffset StartedAt { get; } = timeProvider.GetUtcNow();
}
