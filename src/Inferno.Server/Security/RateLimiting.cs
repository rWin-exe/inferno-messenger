using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Inferno.Server.Configuration;

namespace Inferno.Server.Security;

public static class RateLimiting
{
    public static IServiceCollection AddInfernoRateLimiting(
        this IServiceCollection services,
        RateLimitOptions limits)
    {
        var proxies = new TrustedProxies(limits.TrustedProxies);
        services.AddSingleton(proxies);
        string PartitionKey(HttpContext context) => proxies.ClientKey(context);

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.OnRejected = async (context, cancellationToken) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter = ((int)retryAfter.TotalSeconds).ToString();
                }

                context.HttpContext.Response.ContentType = "application/problem+json";
                var problem = new ProblemDetails
                {
                    Status = StatusCodes.Status429TooManyRequests,
                    Title = "Too many requests",
                    Detail = "Please wait a moment and try again.",
                    Instance = context.HttpContext.Request.Path
                };
                problem.Extensions["code"] = "rate_limited";
                await context.HttpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
            };

            options.AddPolicy("auth", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    PartitionKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limits.AuthPermit,
                        Window = TimeSpan.FromSeconds(limits.AuthWindowSeconds),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy("upload", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    PartitionKey(httpContext),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limits.UploadPermit,
                        Window = TimeSpan.FromSeconds(limits.UploadWindowSeconds),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy("screen", httpContext =>
                RateLimitPartition.GetTokenBucketLimiter(
                    PartitionKey(httpContext),
                    _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = limits.ScreenTokenLimit,
                        TokensPerPeriod = limits.ScreenTokensPerPeriod,
                        ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy("realtime", httpContext =>
                RateLimitPartition.GetTokenBucketLimiter(
                    PartitionKey(httpContext),
                    _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = limits.RealtimeTokenLimit,
                        TokensPerPeriod = limits.RealtimeTokensPerPeriod,
                        ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));

            options.AddPolicy("public", httpContext =>
                RateLimitPartition.GetTokenBucketLimiter(
                    PartitionKey(httpContext),
                    _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = limits.PublicTokenLimit,
                        TokensPerPeriod = limits.PublicTokensPerPeriod,
                        ReplenishmentPeriod = TimeSpan.FromMinutes(1),
                        QueueLimit = 0,
                        AutoReplenishment = true
                    }));
        });

        return services;
    }

    /// <summary>
    /// The rate-limit partition of a request. The HTTP listener is
    /// loopback-only by default and is expected to sit behind a trusted local
    /// reverse proxy; forwarded headers are only believed from loopback or
    /// from <see cref="RateLimitOptions.TrustedProxies"/>, so a caller that
    /// reaches the server directly cannot spoof its partition.
    /// </summary>
    internal static string ClientKey(HttpContext context, TrustedProxies? proxies = null) =>
        (proxies ?? TrustedProxies.LoopbackOnly).ClientKey(context);
}
