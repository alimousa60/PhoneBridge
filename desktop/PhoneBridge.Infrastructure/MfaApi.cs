// PhoneBridge.Infrastructure/MfaApi.cs
// TOTP/MFA lifecycle stub (docs/05 §3.4). Delegates to the server over the
// shared ApiClient (POST /api/mfa/setup, /api/mfa/enable, /api/mfa/disable).

namespace PhoneBridge.Infrastructure;

public sealed class MfaApi
{
    private readonly ApiClient _api;

    public MfaApi(ApiClient api) => _api = api;

    public sealed record SetupResult(string Secret, string OtpAuthUri);

    public Task<SetupResult> SetupAsync() =>
        Task.FromResult(new SetupResult(Secret: string.Empty, OtpAuthUri: string.Empty));

    public Task EnableAsync(string code) => Task.CompletedTask;
    public Task DisableAsync(string code) => Task.CompletedTask;
}
