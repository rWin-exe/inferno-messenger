using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Inferno.Server.Auth;
using Inferno.Server.Security;
using Inferno.Server.Services;
using Inferno.Shared;
using Inferno.Shared.Contracts;

namespace Inferno.Server.Endpoints;

public static class AttachmentEndpoints
{
    public static IEndpointRouteBuilder MapAttachmentEndpoints(this IEndpointRouteBuilder app)
    {
        var limits = app.ServiceProvider.GetRequiredService<InfernoLimits>();
        var group = app.MapGroup("/api/attachments")
            .RequireAuthorization()
            .RequireRateLimiting("public")
            .WithTags("Attachments");

        group.MapPost("", async (
                HttpContext context,
                AttachmentService attachments,
                CancellationToken cancellationToken) =>
            {
                var userId = context.User.UserId;
                if (userId is null)
                {
                    return Results.Unauthorized();
                }

                if (!context.Request.HasFormContentType)
                {
                    return MissingFile();
                }

                // Checked before the form is read. A bound IFormFile parameter
                // is read in full (and buffered to disk) before the handler
                // runs, so a member over the quota still got to send, and the
                // server to store, the whole file each time. A client that
                // sends "Expect: 100-continue" does not send it at all.
                await attachments.EnsureUploadAllowedAsync(userId.Value, context.Request.ContentLength, cancellationToken);

                try
                {
                    // The file is taken from the body as it arrives, not with
                    // ReadFormAsync: that would first copy all of it, and
                    // unencrypted, into a temporary file of its own.
                    if (await FindFileAsync(context.Request, cancellationToken) is not { } file)
                    {
                        return MissingFile();
                    }

                    var attachment = await attachments.UploadAsync(
                        userId.Value,
                        file.Section.Body,
                        file.FileName,
                        file.Section.ContentType,
                        cancellationToken);
                    return Results.Ok(attachment);
                }
                catch (InvalidDataException exception)
                {
                    // A malformed multipart body is the sender's fault.
                    throw new Microsoft.AspNetCore.Http.BadHttpRequestException(
                        "The multipart body could not be read.",
                        StatusCodes.Status400BadRequest,
                        exception);
                }
            })
            .DisableAntiforgery()
            .RequireRateLimiting("upload")
            // Multipart framing and headers come on top of the file itself.
            .WithMaxRequestBodySize(limits.MaxAttachmentBytes + RequestBodyLimits.DefaultMaxBytes)
            .Produces<AttachmentDto>();

        // Removes an own upload that no message uses (yet): a file taken out
        // of the composer, or left behind when the conversation changed. It
        // frees the space at once and the member's pending-upload budget.
        group.MapDelete("/{attachmentId:guid}", async (
            Guid attachmentId,
            HttpContext context,
            AttachmentService attachments,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            await attachments.DiscardPendingAsync(userId.Value, attachmentId, cancellationToken);
            return Results.NoContent();
        });

        group.MapGet("/{attachmentId:guid}", async (
            Guid attachmentId,
            HttpContext context,
            AttachmentService attachments,
            AttachmentDownloadSlots slots,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            // Released with the response, once the client has read it.
            context.Response.RegisterForDispose(await slots.AcquireAsync(userId.Value, cancellationToken));
            var download = await attachments.GetDownloadAsync(userId.Value, attachmentId, cancellationToken);
            // The stored file stays open, decrypted block by block, until the
            // client has read it. A reader slower than the minimum rate is cut
            // off, over HTTP/1.1 and HTTP/2 alike.
            context.Response.RegisterForDispose(download);
            RequireSteadyReading(context);
            return new SteadyDownloadResult(download);
        })
        .Produces(StatusCodes.Status200OK)
        .Produces(StatusCodes.Status400BadRequest);

        var admin = app.MapGroup("/api/admin/attachments")
            .RequireAuthorization(policy => policy.RequireRole(InfernoRoles.Admin))
            .RequireRateLimiting("public")
            .WithTags("Administration");

        admin.MapPost("/rotate-key", async (
            AttachmentKeyRotationService rotation,
            IHostApplicationLifetime lifetime) =>
        {
            // Not tied to the request: a client or proxy timeout on a large
            // store must not stop the re-encryption half-way. Only shutdown
            // does (it resumes on the next start).
            var result = await rotation.RotateNowAsync(lifetime.ApplicationStopping);
            return Results.Ok(new AttachmentKeyRotationDto(result.Reencrypted, result.Unreadable, result.Failed));
        });

        return app;
    }

    private static IResult MissingFile() => Results.BadRequest(new
    {
        code = "attachment_missing",
        detail = "Send the file as multipart/form-data in the field \"file\"."
    });

    /// <summary>
    /// Reads a multipart body up to the first file in the field "file" (the
    /// field name compared as <c>IFormFileCollection.GetFile</c> does), whose
    /// content is then next in the body; null if there is none.
    /// </summary>
    private static async Task<FileMultipartSection?> FindFileAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type) ||
            !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary);
        if (StringSegment.IsNullOrEmpty(boundary) || boundary.Length > FormOptions.DefaultMultipartBoundaryLengthLimit)
        {
            return null;
        }

        var reader = new MultipartReader(boundary.ToString(), request.Body);
        while (await reader.ReadNextSectionAsync(cancellationToken) is { } section)
        {
            if (section.AsFileSection() is { } file &&
                string.Equals(file.Name, "file", StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }

        return null;
    }

    /// <summary>
    /// A download holds an open file and its block buffers until the client
    /// has read it. Kestrel's default minimum of 240 B/s let a reader keep a
    /// 25 MB download open for a day. Kestrel has this per request only for
    /// HTTP/1.1; for HTTP/2 the same rate is enforced by
    /// <see cref="SteadyDownloadResult"/>.
    /// </summary>
    private static void RequireSteadyReading(HttpContext context)
    {
        if (context.Features.Get<IHttpMinResponseDataRateFeature>() is not { } rate)
        {
            return;
        }

        try
        {
            rate.MinDataRate = new MinDataRate(
                bytesPerSecond: SteadyDownloadResult.MinBytesPerSecond,
                gracePeriod: SteadyDownloadResult.Grace);
        }
        catch (NotSupportedException)
        {
        }
    }
}
