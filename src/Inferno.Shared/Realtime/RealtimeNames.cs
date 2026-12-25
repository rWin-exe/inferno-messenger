namespace Inferno.Shared.Realtime;

public static class RealtimeNames
{
    public const string HubPath = "/hubs/chat";

    public static class HubMethods
    {
        public const string SendMessage = "SendMessage";
        public const string EditMessage = "EditMessage";
        public const string EditEncryptedMessage = "EditEncryptedMessage";
        public const string DeleteMessage = "DeleteMessage";
        public const string StartTyping = "StartTyping";
        public const string SetStatus = "SetStatus";
        public const string SendWhisper = "SendWhisper";
        public const string DeleteWhisper = "DeleteWhisper";
        public const string EditWhisper = "EditWhisper";
        public const string ToggleReaction = "ToggleReaction";
        public const string SetEncryptedReaction = "SetEncryptedReaction";
        public const string MarkReadUpTo = "MarkReadUpTo";
        public const string MarkReadMany = "MarkReadMany";
        public const string StartWhisperTyping = "StartWhisperTyping";
        public const string Ping = "Ping";
        public const string JoinVoice = "JoinVoice";
        public const string LeaveVoice = "LeaveVoice";
        public const string UpdateVoiceState = "UpdateVoiceState";
        public const string GetVoicePeers = "GetVoicePeers";
        public const string SendVoiceKeys = "SendVoiceKeys";
        public const string RequestVoiceKey = "RequestVoiceKey";
        public const string RenewAuthentication = "RenewAuthentication";
    }

    public static string UserGroup(Guid userId) => $"user:{userId}";

    public static class ClientEvents
    {
        public const string ReceiveMessage = "ReceiveMessage";
        public const string MessageEdited = "MessageEdited";
        public const string MessageDeleted = "MessageDeleted";
        public const string DisappearingTimerChanged = "DisappearingTimerChanged";
        public const string PresenceSnapshot = "PresenceSnapshot";
        public const string PresenceChanged = "PresenceChanged";
        public const string PresenceRemoved = "PresenceRemoved";
        public const string Typing = "Typing";
        public const string VoiceStateChanged = "VoiceStateChanged";
        public const string VoiceKeyReceived = "VoiceKeyReceived";
        public const string VoiceKeyRequested = "VoiceKeyRequested";
        public const string VoiceSessionReplaced = "VoiceSessionReplaced";
        public const string ChannelCreated = "ChannelCreated";
        public const string ChannelUpdated = "ChannelUpdated";
        public const string ChannelDeleted = "ChannelDeleted";
        public const string ChannelAccessChanged = "ChannelAccessChanged";
        public const string ScreenShareStarted = "ScreenShareStarted";
        public const string ScreenShareStopped = "ScreenShareStopped";
        public const string ReceiveWhisper = "ReceiveWhisper";
        public const string WhisperDeleted = "WhisperDeleted";
        public const string WhisperEdited = "WhisperEdited";
        public const string EncryptedReactionUpdated = "EncryptedReactionUpdated";
        public const string WhisperStarted = "WhisperStarted";
        public const string WhisperTyping = "WhisperTyping";
        public const string ReactionUpdated = "ReactionUpdated";
        public const string ReadStateChanged = "ReadStateChanged";
        public const string ModerationNotice = "ModerationNotice";
        public const string SecurityNotice = "SecurityNotice";

        /// <summary>A kept security notice was handled on one device of the account (its ID): the others drop it.</summary>
        public const string SecurityNoticeHandled = "SecurityNoticeHandled";

        /// <summary>A device of the account stored a new revision of a vault record (<c>VaultRecordChangedDto</c>): the others read it.</summary>
        public const string VaultRecordChanged = "VaultRecordChanged";
        public const string ForceLogout = "ForceLogout";

        /// <summary>
        /// A background job of the server started failing or works again
        /// (<c>ServerJobStatusDto</c>), not every failure; only to the
        /// administrators online at the time.
        /// </summary>
        public const string ServerStatusChanged = "ServerStatusChanged";
    }
}
