using Microsoft.AspNetCore.Mvc;
using Inferno.Server.Auth;
using Inferno.Server.Services;
using Inferno.Shared.Contracts;
using Inferno.Shared.Crypto;

namespace Inferno.Server.Endpoints;

public static class DeviceKeyEndpoints
{
    public static IEndpointRouteBuilder MapDeviceKeyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/e2ee")
            .RequireAuthorization()
            .RequireRateLimiting("public")
            .WithTags("E2EE");

        group.MapGet("/devices", async (
            HttpContext context,
            DeviceKeyService keys,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await keys.GetMineAsync(userId.Value, cancellationToken));
        });

        // Every start of the app registers its device again; the session
        // that does is bound to it, so the device list shows the two as one
        // and removing the device signs it out.
        group.MapPost("/devices", async (
            RegisterDeviceKeyRequest request,
            HttpContext context,
            DeviceKeyService keys,
            AccountDeviceService accountDevices,
            SecurityNotifier security,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            // The registration is also the binding: it has to come from the
            // device itself, not from any session that knows its public keys.
            if (!SessionBindingCrypto.Verify(request.SigningPublicKey, request.SessionProof, userId, request.DeviceId, sessionId))
            {
                throw new ChatException("session_proof_invalid", "The device did not sign this session.");
            }

            var (device, created) = await keys.RegisterWithOutcomeAsync(userId, request, cancellationToken);
            await accountDevices.BindSessionAsync(userId, sessionId, device.DeviceId, cancellationToken);
            if (created)
            {
                // Messages are wrapped for every active device of an account,
                // so a key the owner did not add is a way to read along.
                await security.NotifyAsync(
                    userId,
                    SecurityNoticeKinds.DeviceKeyAdded,
                    device.Name,
                    device.DeviceId,
                    sessionId);
            }

            return Results.Ok(device);
        });

        group.MapPut("/identity", async (
            ReplaceAccountIdentityRequest request,
            HttpContext context,
            DeviceKeyService keys,
            [FromServices] AuthService auth,
            SecurityNotifier security,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            // The identity is what the account's contacts trust. A session
            // alone (a stolen token, an unlocked device) must not be enough
            // to put another one in its place, nor a known password: with
            // two-factor authentication on, it takes a code as well.
            await auth.VerifyCurrentPasswordAndSecondFactorAsync(
                userId.Value,
                request.CurrentPassword,
                request.TwoFactorCode,
                cancellationToken);
            if (await keys.ReplaceIdentityAsync(userId.Value, request, cancellationToken))
            {
                // Every contact will be asked to confirm the new identity;
                // the owner's other sessions learn about it first.
                await security.NotifyAsync(
                    userId.Value,
                    SecurityNoticeKinds.AccountIdentityReplaced,
                    actorSessionId: context.User.SessionId);
            }

            return Results.NoContent();
        })
        .RequireRateLimiting("auth");

        group.MapPut("/devices/{deviceId:guid}/certificate", async (
            Guid deviceId,
            DeviceCertificateRequest request,
            HttpContext context,
            DeviceKeyService keys,
            AccountDeviceService accountDevices,
            CancellationToken cancellationToken) =>
        {
            if (context.User.UserId is not { } userId || context.User.SessionId is not { } sessionId)
            {
                return Results.Unauthorized();
            }

            await keys.CertifyAsync(userId, deviceId, request.Signature, cancellationToken);

            // Confirmed by another of the owner's devices: what the notices
            // asked about the new device is answered.
            await accountDevices.SettleConfirmedDeviceAsync(userId, sessionId, deviceId, CancellationToken.None);
            return Results.NoContent();
        });

        group.MapPut("/devices/{deviceId:guid}/receive-keys", async (
            Guid deviceId,
            RotateReceiveKeysRequest request,
            HttpContext context,
            DeviceKeyService keys,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            await keys.RotateReceiveKeysAsync(userId.Value, deviceId, request, cancellationToken);
            return Results.NoContent();
        });

        group.MapGet("/devices/{deviceId:guid}/shares", async (
            Guid deviceId,
            long? after,
            int? limit,
            HttpContext context,
            SenderKeyService senderKeys,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await senderKeys.ListForDeviceAsync(
                userId.Value, deviceId, after ?? 0, limit ?? SenderKeyService.MaxSharesPerPage, cancellationToken));
        });

        group.MapPost("/devices/{deviceId:guid}/shares/release", async (
            Guid deviceId,
            ReleaseSharesRequest request,
            HttpContext context,
            SenderKeyService senderKeys,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            await senderKeys.ReleaseForDeviceAsync(userId.Value, deviceId, request, cancellationToken);
            return Results.NoContent();
        });

        group.MapPost("/identity/transfers", async (
            IdentityTransferRequest request,
            HttpContext context,
            DeviceKeyService keys,
            IdentityTransferStore transfers,
            SecurityNotifier security,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(request.Envelope) ||
                request.Envelope.Length > Inferno.Shared.Crypto.AccountIdentityCrypto.MaxTransferEnvelopeLength ||
                request.Proof is { Length: > Inferno.Shared.Crypto.DevicePairingCrypto.MaxProofLength } ||
                request.FromDeviceId == request.TargetDeviceId ||
                !await keys.IsActiveDeviceAsync(userId.Value, request.FromDeviceId, cancellationToken) ||
                !await keys.IsActiveDeviceAsync(userId.Value, request.TargetDeviceId, cancellationToken))
            {
                throw new ChatException("identity_transfer_invalid", "The identity transfer is invalid.");
            }

            transfers.Put(userId.Value, request);
            await security.NotifyAsync(
                userId.Value,
                SecurityNoticeKinds.IdentityTransferAvailable,
                subjectId: request.TargetDeviceId);
            return Results.NoContent();
        });

        group.MapGet("/identity/transfers", (
            Guid deviceId,
            HttpContext context,
            IdentityTransferStore transfers) =>
        {
            var userId = context.User.UserId;
            return userId is null
                ? Results.Unauthorized()
                : Results.Ok(transfers.Take(userId.Value, deviceId));
        });

        group.MapPut("/sender-keys", async (
            PutSenderKeyRequest request,
            HttpContext context,
            SenderKeyService senderKeys,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            await senderKeys.PutAsync(userId.Value, request, cancellationToken);
            return Results.NoContent();
        });

        group.MapPost("/sender-keys/query", async (
            SenderKeyQueryRequest request,
            HttpContext context,
            SenderKeyService senderKeys,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            return userId is null
                ? Results.Unauthorized()
                : Results.Ok(await senderKeys.QueryAsync(userId.Value, request, cancellationToken));
        });

        group.MapPost("/pairing", async (
            DevicePairingMessageRequest request,
            HttpContext context,
            DeviceKeyService keys,
            DevicePairingRelay relay,
            SecurityNotifier security,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(request.Payload) ||
                request.Payload.Length > Inferno.Shared.Crypto.DevicePairingCrypto.MaxMessageLength ||
                request.FromDeviceId == request.TargetDeviceId ||
                !await keys.IsActiveDeviceAsync(userId.Value, request.FromDeviceId, cancellationToken) ||
                !await keys.IsActiveDeviceAsync(userId.Value, request.TargetDeviceId, cancellationToken))
            {
                throw new ChatException("device_pairing_invalid", "The pairing message is invalid.");
            }

            relay.Put(userId.Value, request);
            await security.NotifyAsync(
                userId.Value,
                SecurityNoticeKinds.DevicePairingMessage,
                subjectId: request.TargetDeviceId);
            return Results.NoContent();
        });

        group.MapGet("/pairing", (
            Guid deviceId,
            HttpContext context,
            DevicePairingRelay relay) =>
        {
            var userId = context.User.UserId;
            return userId is null
                ? Results.Unauthorized()
                : Results.Ok(relay.Take(userId.Value, deviceId));
        });

        group.MapGet("/channels/{channelId:guid}/member-list", async (
            Guid channelId,
            HttpContext context,
            RoomMemberListService lists,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            var membership = await lists.GetAsync(userId.Value, channelId, cancellationToken);
            return membership is null ? Results.NoContent() : Results.Ok(membership);
        });

        group.MapPut("/channels/{channelId:guid}/member-list", async (
            Guid channelId,
            SignedMemberListDto list,
            HttpContext context,
            RoomMemberListService lists,
            CancellationToken cancellationToken) =>
        {
            var userId = context.User.UserId;
            if (userId is null)
            {
                return Results.Unauthorized();
            }

            await lists.SetAsync(userId.Value, channelId, list, cancellationToken);
            return Results.NoContent();
        });

        group.MapGet("/channels/{channelId:guid}", async (
            Guid channelId,
            HttpContext context,
            DeviceKeyService keys,
            CancellationToken cancellationToken) =>
        {
            var actorId = context.User.UserId;
            if (actorId is null)
            {
                return Results.Unauthorized();
            }

            return Results.Ok(await keys.GetForChannelAsync(
                actorId.Value,
                channelId,
                cancellationToken));
        });

        group.MapGet("/users/{userId:guid}", async (
            Guid userId,
            HttpContext context,
            DeviceKeyService keys,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await keys.GetForUserAsync(userId, context.User.UserId, cancellationToken));
        });

        return app;
    }
}
