namespace Inferno.Shared.Contracts;

public sealed record TwoFactorSetupRequest(string Password);

public sealed record TwoFactorSetupDto(string Secret, string OtpAuthUri);

public sealed record EnableTwoFactorRequest(string Code);

public sealed record EnableTwoFactorResponse(IReadOnlyList<string> RecoveryCodes);

public sealed record DisableTwoFactorRequest(string Password, string Code);
