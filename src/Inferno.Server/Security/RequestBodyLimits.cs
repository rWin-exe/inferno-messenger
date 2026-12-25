using Microsoft.AspNetCore.Http.Features;

namespace Inferno.Server.Security;

/// <summary>
/// Per-endpoint request body limits. Kestrel's server-wide limit has to allow
/// the largest attachment upload, which would otherwise let every endpoint
/// (including anonymous login, registration and passkey JSON) accept bodies of
/// that size. This lowers the limit for every request to a small default and
/// raises it only where an endpoint opts in.
/// </summary>
public static class RequestBodyLimits
{
    /// <summary>Generous for any JSON request the API accepts.</summary>
    public const long DefaultMaxBytes = 1024 * 1024;

    public static TBuilder WithMaxRequestBodySize<TBuilder>(this TBuilder builder, long maxBytes)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new MaxRequestBodySizeMetadata(maxBytes));

    public static IApplicationBuilder UseEndpointRequestBodyLimits(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (feature is { IsReadOnly: false })
            {
                var metadata = context.GetEndpoint()?.Metadata.GetMetadata<MaxRequestBodySizeMetadata>();
                var limit = metadata?.MaxBytes ?? DefaultMaxBytes;
                // Never raise the limit above what Kestrel was configured with.
                if (feature.MaxRequestBodySize is not { } current || limit < current)
                {
                    feature.MaxRequestBodySize = limit;
                }
            }

            return next(context);
        });

    public sealed record MaxRequestBodySizeMetadata(long MaxBytes);
}
